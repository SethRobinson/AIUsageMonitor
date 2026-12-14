using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AIUsageMonitor.Models;
using AIUsageMonitor.Services;
using AIUsageMonitor.ViewModels;
using AIUsageMonitor.Views;

// A README animation rendered entirely from fake accounts. No tray startup, screen
// capture or mouse input. All coordinates refer to the bitmap, including the pointer.
internal sealed class Program
{
    const int Width = 1296, Height = 776, Margin = 20;
    const int Wide = Width - 2 * Margin, Tall = Height - 2 * Margin;
    const int Fps = 25;
    const string Frames = "artifacts/hero";
    readonly UsageOverlayWindow window = new()
    {
        DataContext = DemoAccounts(),
        Left = -32000, Top = -32000, ShowActivated = false, Topmost = false,
        ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual
    };
    readonly List<string> sequence = [];
    readonly BitmapSource background = Background();
    BitmapSource? overlay;
    BitmapSource? openingOverlay;
    int width = Wide, height = Tall;
    Point pointer = new(786, 691);

    [STAThread]
    static void Main()
    {
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var demo = new Program();
        Directory.CreateDirectory(Frames);
        try
        {
            demo.window.Show();
            demo.Animate();
        }
        finally { demo.window.Close(); }
        File.WriteAllLines($"{Frames}/frames.txt", demo.sequence);
        EncodeGif();
    }

    static UsageOverlayViewModel DemoAccounts()
    {
        var fake = new UsageDataService().Load();
        var now = DateTimeOffset.Now;

        // Keep each model quota inside its account. The real overlay splits the
        // grouped windows into cards and carries the account label and active state.
        ProviderUsage Claude(string label, int session, int week, int fable, int resetHours)
        {
            var account = new ProviderAccount { ProviderName = KnownProviders.Anthropic, Label = label };
            return new ProviderUsage
            {
                Name = account.DisplayKey, AccountLabel = account.CardLabel, LastCheckedAt = now,
                Windows =
                [
                    Quota("5h", session, now.AddHours(resetHours)),
                    Quota("7d", week, now.AddDays(resetHours)),
                    Quota("Fable", fable, now.AddHours(14), "Fable")
                ]
            };
        }

        static UsageWindow Quota(string title, int remaining, DateTimeOffset reset, string group = "") =>
            new() { Title = title, DisplayGroupName = group, Used = 100 - remaining, Remaining = remaining, ResetAt = reset };

        var corp = Claude("Corp", 57, 32, 0, 2);
        var seth = Claude("Seth", 99, 88, 100, 4);
        var api = fake.Providers.Single(p => p.Name == KnownProviders.AnthropicApiCredits);
        api.LastCheckedAt = now;
        var openAi = fake.Providers.Single(p => p.Name == "OpenAI - Seth");
        openAi.LastCheckedAt = now;
        for (int i = 0; i < openAi.Windows.Count; i++)
        {
            var row = openAi.Windows[i];
            if (row.ResetAt is { } reset)
                openAi.Windows[i] = Quota(row.Title, (int)row.EffectiveRemaining, now + (reset - fake.GeneratedAt));
        }

        var model = new UsageOverlayViewModel();
        model.ApplySnapshot(new UsageSnapshot { GeneratedAt = now, Providers = [corp, seth, api, openAi] });
        model.SetActiveClaudeCliKey(corp.Name);
        foreach (var account in new[] { corp, seth })
        {
            var cards = model.Providers.Where(card => card.SourceProviderName == account.Name).ToList();
            if (cards.Count != 2 || cards[1].ConstrainedShortName != $"Fable - {account.AccountLabel}" ||
                cards.Any(card => card.ShowActiveCliBorder != (account == corp)))
                throw new InvalidOperationException($"Missing or incorrectly highlighted Fable card for {account.Name}.");
        }
        return model;
    }

    enum Grip { Arrow, Bottom, Corner, Right }

    void Animate()
    {
        var start = pointer;
        Frame(30);
        Glide(Handle(Grip.Bottom), 13, 13);
        Drag(Grip.Bottom, Wide, 230, 25, 19); // compact
        Drag(Grip.Bottom, Wide, 66, 14, 28);  // single strip
        SavePng(overlay!, $"{Frames}/strip.png");
        Glide(Handle(Grip.Corner), 20, 50);
        Frame(12);
        Drag(Grip.Corner, 352, Tall, 40, 17); // tall stack
        Glide(Handle(Grip.Right), 18, 44);
        Frame(12);
        Drag(Grip.Right, Wide, Tall, 32, 4);
        Glide(start, 19, 40);
    }

    static double Ease(double t) => t * t * (3 - 2 * t);

    void Glide(Point end, int steps, double bend)
    {
        var start = pointer;
        var delta = end - start;
        var normal = new Vector(-delta.Y, delta.X);
        normal.Normalize();
        for (int i = 1; i <= steps; i++)
        {
            double t = Ease((double)i / steps);
            pointer = start + t * delta + (bend * Math.Sin(t * Math.PI)) * normal;
            Frame();
        }
    }

    // The chrome inset changes between full and compact layouts. Keep the cursor
    // on the visible edge, including the first frame after a breakpoint.
    Point Handle(Grip grip)
    {
        var chrome = (FrameworkElement)window.FindName("ChromeBorder");
        var corner = chrome.TranslatePoint(new Point(chrome.ActualWidth, chrome.ActualHeight), window);
        double right = Margin + corner.X, bottom = Margin + corner.Y;
        return grip switch
        {
            Grip.Bottom => new Point(610, bottom - 3),
            Grip.Corner => new Point(right - 7, bottom - 7),
            Grip.Right => new Point(right - 3, 414),
            _ => pointer
        };
    }

    void Drag(Grip grip, int targetWidth, int targetHeight, int steps, int pause)
    {
        int startWidth = width, startHeight = height;
        Frame(3, grip);
        for (int i = 0; i <= steps; i++)
        {
            double t = Ease((double)i / steps);
            width = (int)Math.Round(startWidth + (targetWidth - startWidth) * t);
            height = (int)Math.Round(startHeight + (targetHeight - startHeight) * t);
            Frame(1, grip, i / 8.0);
        }
        Frame(pause, grip);
        Console.WriteLine($"{width} x {height}  {window.DisplayMode} / {window.CardDetailLevel}  {window.CardColumns} columns");
    }

    void Frame(int ticks = 1, Grip grip = Grip.Arrow, double press = -1)
    {
        if (overlay?.PixelWidth != width || overlay.PixelHeight != height)
        {
            window.Width = width;
            window.Height = height;
            // Same two layout passes as LayoutSweepService. Each size goes through the
            // real layout engine with the previous frame's responsive layout state.
            for (int pass = 0; pass < 2; pass++)
            {
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
            }
            // Avoid subpixel differences in WPF text when returning to the opening size.
            overlay = width == Wide && height == Tall
                ? (openingOverlay ??= Render(window, width, height))
                : Render(window, width, height);
        }

        pointer = Handle(grip);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(background, new Rect(0, 0, Width, Height));
            dc.DrawImage(overlay, new Rect(Margin, Margin, width, height));
            Pointer(dc, grip, press);
        }
        string name = $"frame-{sequence.Count / 2:D3}.png";
        SavePng(Render(visual, Width, Height), Path.Combine(Frames, name));
        sequence.Add($"file '{name}'");
        sequence.Add($"duration {(double)ticks / Fps:F2}");
    }

    static void SavePng(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    static BitmapSource Render(Visual visual, int w, int h)
    {
        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    static BitmapSource Background()
    {
        var scene = new DrawingVisual();
        using (var dc = scene.RenderOpen())
        {
            var gradient = new LinearGradientBrush(Color.FromRgb(17, 32, 56), Color.FromRgb(33, 56, 91), 32);
            dc.DrawRectangle(gradient, null, new Rect(0, 0, Width, Height));
            for (var i = 0; i < 36; i++)
            {
                int y = i * 14;
                var path = Geometry.Parse($"M -10,{415+y} C {Width/3},{900-y/3} {2*Width/3},{80+2*y} {Width+20},{225+y}");
                var pen = new Pen(new SolidColorBrush(Color.FromArgb((byte)(24+i), 98, 188, 220)), 1.2);
                dc.DrawGeometry(null, pen, path);
            }
        }
        return Render(scene, Width, Height);
    }

    static readonly Geometry Arrow = Geometry.Parse("M0,0 L1,26 7,20 12,31 17,29 12,18 22,18 Z");
    static readonly Geometry Resize = Geometry.Parse("M-17,0 L-7,-8 -7,-3 7,-3 7,-8 17,0 7,8 7,3 -7,3 -7,8 Z");

    void Pointer(DrawingContext dc, Grip grip, double press)
    {
        dc.PushTransform(new TranslateTransform(Math.Round(pointer.X), Math.Round(pointer.Y)));
        if (press >= 0)
        {
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(62, 84, 223, 255)), null, new Point(), 22, 22);
            if (press < 1)
            {
                var pulse = new SolidColorBrush(Color.FromArgb((byte)(225 * (1 - press)), 122, 235, 255));
                dc.DrawEllipse(null, new Pen(pulse, 2.5), new Point(), 16 + press * 28, 16 + press * 28);
            }
        }
        dc.PushTransform(new RotateTransform(grip switch { Grip.Bottom => 90, Grip.Corner => 45, _ => 0 }));
        var edge = new Pen(Brushes.Black, 2) { LineJoin = PenLineJoin.Round };
        dc.DrawGeometry(Brushes.White, edge, grip == Grip.Arrow ? Arrow : Resize);
        dc.Pop();
        dc.Pop();
    }

    static void EncodeGif()
    {
        // Two passes give the entire loop one stable palette without keeping the
        // decoded animation in memory. The manifest encodes holds as frame delays.
        RunFfmpeg("-vf", "palettegen", "-frames:v", "1", $"{Frames}/palette.png");
        RunFfmpeg("-i", $"{Frames}/palette.png", "-lavfi", "paletteuse=dither=none:diff_mode=rectangle",
            "-fps_mode", "vfr", "-loop", "0", "-final_delay", "4", $"{Frames}/resize.gif");
        File.Copy($"{Frames}/resize.gif", "docs/resize.gif", overwrite: true);
        File.Copy($"{Frames}/strip.png", "docs/screenshot-mini-strip.png", overwrite: true);
    }

    static void RunFfmpeg(params string[] args)
    {
        var command = new ProcessStartInfo("ffmpeg")
        {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-hide_banner", "-loglevel", "error", "-y", "-f", "concat", "-i", $"{Frames}/frames.txt" }
        };
        foreach (var arg in args) command.ArgumentList.Add(arg);
        using var ffmpeg = Process.Start(command)!;
        ffmpeg.WaitForExit();
        if (ffmpeg.ExitCode != 0) throw new InvalidOperationException("GIF encoding failed.");
    }
}
