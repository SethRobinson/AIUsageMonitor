using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using AIUsageMonitor.Services;

namespace AIUsageMonitor.Views;

public partial class StartupErrorWindow : Window
{
    internal StartupErrorWindow(Exception error, string? logPath)
    {
        InitializeComponent();
        Title = AppName.Text = AppMetadata.DisplayName;
        MaxWidth = SystemParameters.WorkArea.Width;
        MaxHeight = SystemParameters.WorkArea.Height;

        if (error is SettingsWriteAccessException denied)
        {
            Executable.Text = $"{AppMetadata.StartupEntryName}.exe";
            SettingsPath.Text = denied.SettingsPath;
        }
        else
        {
            Heading.Text = "Oops, I couldn’t start.";
            Explanation.Text = error.Message;
            Folder.Visibility = Instructions.Visibility = SettingsInfo.Visibility = Visibility.Collapsed;
        }

        if (logPath is null)
        {
            LogInfo.Visibility = Visibility.Collapsed;
            if (error is not SettingsWriteAccessException) DetailsToggle.Visibility = Visibility.Collapsed;
        }
        else
        {
            LogPath.Text = logPath;
        }
    }

    private void FrameSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && Instructions.Visibility == Visibility.Visible)
            Folder.Visibility = e.NewSize.Width < 540 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DragTitle(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void ToggleDetails(object sender, RoutedEventArgs e)
    {
        var expanded = DetailsToggle.IsChecked == true;
        Details.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        Chevron.Angle = expanded ? 180 : 0;
        if (expanded)
        {
            // Grow only into the space below the dialog. Keep both buttons on screen.
            if (IsVisible)
            {
                var screen = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle);
                var bottom = PointFromScreen(new System.Windows.Point(0, screen.WorkingArea.Bottom)).Y;
                MaxHeight = Math.Max(ActualHeight, bottom);
            }

            BodyScroll.ScrollToBottom();
        }
        else
        {
            BodyScroll.ScrollToTop();
        }
    }

    private void CloseOnClick(object sender, RoutedEventArgs e) => Close();
}
