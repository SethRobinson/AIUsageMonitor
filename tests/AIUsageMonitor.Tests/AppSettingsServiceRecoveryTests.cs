using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using AIUsageMonitor.Models;
using AIUsageMonitor.Services;

namespace AIUsageMonitor.Tests;

// Issue #2: a power loss left monitor.settings.json zero-filled and every later start failed.
[TestClass]
public sealed class AppSettingsServiceRecoveryTests
{
    private string _root = null!;
    private AppLogService _log = null!;
    private AppSettingsService _settings = null!;

    [TestInitialize]
    public void Initialize()
    {
        _root = Path.Combine(Path.GetTempPath(), "AIUsageMonitor.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _log = new AppLogService(_root);
        _settings = new AppSettingsService(_root, _log);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, true);

    public static IEnumerable<object[]> MalformedFiles =>
    [
        ["zero-filled (power loss)", new byte[3302]],
        ["empty", Array.Empty<byte>()],
        ["whitespace only", Encoding.UTF8.GetBytes("  \r\n\t ")],
        ["BOM only", new byte[] { 0xEF, 0xBB, 0xBF }],
        ["truncated object", Encoding.UTF8.GetBytes("""{ "UiScalePercent": 120, "ProviderAccounts": [ { "Id": "x" """)],
        ["plain text", Encoding.UTF8.GetBytes("this is not json")],
        ["literal null", Encoding.UTF8.GetBytes("null")],
        ["array instead of object", Encoding.UTF8.GetBytes("[1, 2, 3]")],
        ["string instead of object", Encoding.UTF8.GetBytes("\"settings\"")],
        ["wrong property type", Encoding.UTF8.GetBytes("""{ "UiScalePercent": "large" }""")],
        ["number overflow", Encoding.UTF8.GetBytes("""{ "UiScalePercent": 99999999999999999999 }""")],
        ["accounts is a string", Encoding.UTF8.GetBytes("""{ "ProviderAccounts": "none" }""")],
        ["invalid UTF-8 bytes", new byte[] { 0xFF, 0xFE, 0x00, 0xC3, 0x28, 0x7B, 0x22 }],
        ["valid JSON then NUL tail", WithNulTail()],
        ["NUL head then valid JSON", WithNulHead()],
        ["unterminated string", Encoding.UTF8.GetBytes("""{ "OverlayTheme": "dark""")],
        ["duplicate closing brace", Encoding.UTF8.GetBytes("""{ "UiScalePercent": 120 }}""")],
    ];

    private static byte[] WithNulTail() => [.. Encoding.UTF8.GetBytes("""{ "UiScalePercent": 120 }"""), .. new byte[64]];

    private static byte[] WithNulHead() => [.. new byte[64], .. Encoding.UTF8.GetBytes("""{ "UiScalePercent": 120 }""")];

    public static string MalformedName(System.Reflection.MethodInfo _, object?[]? data) => $"Malformed: {data?[0]}";

    [TestMethod]
    [DynamicData(nameof(MalformedFiles), DynamicDataDisplayName = nameof(MalformedName))]
    public void MalformedFileFallsBackToDefaultsWithoutThrowing(string name, byte[] contents)
    {
        File.WriteAllBytes(_settings.SettingsPath, contents);

        var settings = _settings.Load();

        Assert.IsNotNull(settings, name);
        Assert.AreEqual(AppSettings.DefaultUiScalePercent, settings.UiScalePercent, name);
        AssertMainFileIsValid();
        var quarantined = CorruptFiles();
        Assert.HasCount(1, quarantined, name);
        CollectionAssert.AreEqual(contents, File.ReadAllBytes(quarantined[0]), $"{name}: the bad file must be kept for inspection");
        StringAssert.Contains(File.ReadAllText(_log.LogPath), "starting with default settings", name);
    }

    [TestMethod]
    [DynamicData(nameof(MalformedFiles), DynamicDataDisplayName = nameof(MalformedName))]
    public void MalformedFileDoesNotBreakUpdateOrSave(string name, byte[] contents)
    {
        File.WriteAllBytes(_settings.SettingsPath, contents);
        _settings.Update(settings => settings.UiScalePercent = 130);
        Assert.AreEqual(130, _settings.Load().UiScalePercent, name);

        File.WriteAllBytes(_settings.SettingsPath, contents);
        _settings.SavePreservingAccounts(new AppSettings { UiScalePercent = 140 });
        Assert.AreEqual(140, _settings.Load().UiScalePercent, name);
        AssertMainFileIsValid();
    }

    [TestMethod]
    public void NullAccountEntryIsDroppedRatherThanQuarantiningTheFile()
    {
        File.WriteAllText(_settings.SettingsPath, """{ "UiScalePercent": 120, "ProviderAccounts": [ null ] }""");

        var settings = _settings.Load();

        Assert.AreEqual(120, settings.UiScalePercent);
        Assert.IsTrue(settings.ProviderAccounts.All(account => account is not null));
        Assert.IsEmpty(CorruptFiles());
    }

    [TestMethod]
    public void CorruptFileRecoversFromNewestLeftoverTempFile()
    {
        File.WriteAllBytes(_settings.SettingsPath, new byte[3302]);
        var older = _settings.SettingsPath + ".older.tmp";
        var newer = _settings.SettingsPath + ".newer.tmp";
        var garbage = _settings.SettingsPath + ".garbage.tmp";
        File.WriteAllText(older, """{ "UiScalePercent": 110 }""");
        File.WriteAllText(newer, """{ "UiScalePercent": 115 }""");
        File.WriteAllText(garbage, "{ broken");
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(newer, DateTime.UtcNow.AddHours(-1));
        File.SetLastWriteTimeUtc(garbage, DateTime.UtcNow);

        Assert.AreEqual(115, _settings.Load().UiScalePercent);
        Assert.AreEqual(115, new AppSettingsService(_root).Load().UiScalePercent, "the recovered settings must be written back");
        AssertMainFileIsValid();
        StringAssert.Contains(File.ReadAllText(_log.LogPath), "Recovered settings from");
    }

    [TestMethod]
    public void RecoveredFileIsNotQuarantinedAgain()
    {
        File.WriteAllText(_settings.SettingsPath, "garbage");

        _settings.Load();
        _settings.Load();
        new AppSettingsService(_root, _log).Load();

        Assert.HasCount(1, CorruptFiles());
    }

    [TestMethod]
    public void RepeatedCorruptionKeepsEachQuarantinedFile()
    {
        File.WriteAllText(_settings.SettingsPath, "first");
        _settings.Load();
        File.WriteAllText(_settings.SettingsPath, "second");
        _settings.Load();

        var contents = CorruptFiles().Select(File.ReadAllText).Order().ToList();
        CollectionAssert.AreEqual(new[] { "first", "second" }, contents);
    }

    [TestMethod]
    public void SaveLeavesOnlyTheSettingsFile()
    {
        _settings.Save(new AppSettings { UiScalePercent = 135 });

        Assert.AreEqual(135, _settings.Load().UiScalePercent);
        CollectionAssert.AreEquivalent(
            new[] { Path.GetFileName(_settings.SettingsPath) },
            Directory.GetFiles(_root, "monitor.settings.json*").Select(Path.GetFileName).ToArray());
    }

    [TestMethod]
    public void SaveRemovesBackupLeftByVersion121()
    {
        var legacyBackupPath = _settings.SettingsPath + ".bak";
        File.WriteAllText(legacyBackupPath, """{ "UiScalePercent": 125 }""");

        _settings.Save(new AppSettings { UiScalePercent = 135 });

        Assert.IsFalse(File.Exists(legacyBackupPath));
    }

    [TestMethod]
    public void DeletedSettingsFileStillResetsToDefaults()
    {
        _settings.Save(new AppSettings { UiScalePercent = 135 });
        File.Delete(_settings.SettingsPath);

        Assert.AreEqual(AppSettings.DefaultUiScalePercent, _settings.Load().UiScalePercent);
        Assert.IsEmpty(CorruptFiles());
    }

    [STATestMethod]
    public void FirstRunWithoutWriteAccessExplainsExtractionAndOmitsUnwrittenLog()
    {
        var folder = new DirectoryInfo(_root);
        var original = folder.GetAccessControl();
        var denied = folder.GetAccessControl();
        using var user = WindowsIdentity.GetCurrent();
        denied.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.CreateFiles, AccessControlType.Deny));
        try
        {
            folder.SetAccessControl(denied);
            var error = Assert.ThrowsExactly<SettingsWriteAccessException>(() => _settings.Load());
            var dialog = App.CreateStartupErrorWindow(error, _log);
            try
            {
                Assert.AreEqual(Visibility.Visible, dialog.Instructions.Visibility);
                StringAssert.Contains(dialog.ExtractHeading.Text, "write access");
                var text = new TextRange(dialog.ExtractText.ContentStart, dialog.ExtractText.ContentEnd);
                StringAssert.Contains(text.Text, "Extract All");
                Assert.AreEqual("SethsAIUsageMonitor.exe", dialog.Executable.Text);
                StringAssert.Contains(dialog.Explanation.Text, "same folder");
                StringAssert.Contains(dialog.Explanation.Text, "Windows Registry");
                Assert.AreEqual(Visibility.Collapsed, dialog.Details.Visibility);
                dialog.DetailsToggle.IsChecked = true;
                Assert.AreEqual(Visibility.Visible, dialog.Details.Visibility);
                Assert.AreEqual(_settings.SettingsPath, dialog.SettingsPath.Text);
                Assert.AreEqual(Visibility.Collapsed, dialog.LogInfo.Visibility);
                Assert.IsFalse(File.Exists(_log.LogPath));
                dialog.DetailsToggle.IsChecked = false;
                Assert.AreEqual(Visibility.Collapsed, dialog.Details.Visibility);
            }
            finally
            {
                dialog.Close();
            }
        }
        finally
        {
            folder.SetAccessControl(original);
        }
    }

    [STATestMethod]
    public void UnrelatedStartupAccessErrorKeepsItsMessageAndPointsToWrittenLog()
    {
        var error = new UnauthorizedAccessException("Cannot access the tray icon.");
        var dialog = App.CreateStartupErrorWindow(error, _log);
        try
        {
            Assert.AreEqual(error.Message, dialog.Explanation.Text);
            Assert.AreEqual(Visibility.Collapsed, dialog.Instructions.Visibility);
            Assert.AreEqual(Visibility.Collapsed, dialog.SettingsInfo.Visibility);
            Assert.AreEqual(Visibility.Visible, dialog.LogInfo.Visibility);
            Assert.AreEqual(_log.LogPath, dialog.LogPath.Text);
            StringAssert.Contains(File.ReadAllText(_log.LogPath), error.Message);
        }
        finally
        {
            dialog.Close();
        }
    }

    [TestMethod]
    public void LockedLogFileIsNotReportedAsWritten()
    {
        using var locked = new FileStream(_log.LogPath, FileMode.Create, FileAccess.Write, FileShare.None);
        Assert.IsFalse(_log.Error("Startup", "Could not start."));
        Assert.AreEqual(1, _log.RecentErrorCount);
    }

    [TestMethod]
    public void LockedSettingsFileIsNotQuarantined()
    {
        _settings.Save(new AppSettings { UiScalePercent = 135 });

        using (new FileStream(_settings.SettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsExactly<IOException>(() => _settings.Load());
        }

        Assert.IsEmpty(CorruptFiles());
        Assert.AreEqual(135, _settings.Load().UiScalePercent);
    }

    private string[] CorruptFiles() => Directory.GetFiles(_root, Path.GetFileName(_settings.SettingsPath) + ".corrupt-*");

    private void AssertMainFileIsValid()
    {
        var json = File.ReadAllText(_settings.SettingsPath);
        Assert.IsNotNull(System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json));
    }
}
