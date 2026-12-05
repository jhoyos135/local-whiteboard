using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using LocalWhiteboard.Storage;
using Microsoft.Win32;

namespace LocalWhiteboard;

public partial class App : Application
{
    private FileStream? instanceLock;

    static App()
    {
        AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.EnablePointerSupport", true);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ApplyPalette(SystemParameters.HighContrast);
        SystemParameters.StaticPropertyChanged += SystemSettingsChanged;
        SystemEvents.UserPreferenceChanged += SystemPreferenceChanged;

        var root = e.Args is ["--data-root", var isolatedRoot] && Path.IsPathFullyQualified(isolatedRoot)
            ? Path.GetFullPath(isolatedRoot) : NotebookLibrary.DefaultRoot;
        try
        {
            Directory.CreateDirectory(root);
            instanceLock = new FileStream(Path.Combine(root, "app.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show("Local Whiteboard could not open its data folder. Close any existing Local Whiteboard window and check that the folder is writable.\n\n" + root,
                "Local Whiteboard", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        var window = new MainWindow(new NotebookLibrary(root), root);
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= SystemSettingsChanged;
        SystemEvents.UserPreferenceChanged -= SystemPreferenceChanged;
        instanceLock?.Dispose();
        base.OnExit(e);
    }

    private void SystemSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
            RefreshPalette();
    }

    private void SystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.Accessibility or UserPreferenceCategory.Color
            or UserPreferenceCategory.VisualStyle or UserPreferenceCategory.General)
            RefreshPalette();
    }

    private void RefreshPalette() => _ = Dispatcher.InvokeAsync(() => ApplyPalette(SystemParameters.HighContrast));

    private void ApplyPalette(bool contrast)
    {
        SetColor("Surface", "#FFFFFF", SystemColors.WindowColor);
        SetColor("Shell", "#F4F5F0", SystemColors.WindowColor);
        SetColor("Desk", "#E5E8E0", SystemColors.AppWorkspaceColor);
        SetColor("Ink", "#1D302A", SystemColors.WindowTextColor);
        SetColor("Muted", "#50645B", SystemColors.WindowTextColor);
        SetColor("Accent", "#17634F", SystemColors.WindowTextColor);
        SetColor("AccentFill", "#17634F", SystemColors.HighlightColor);
        SetColor("OnAccent", "#FFFFFF", SystemColors.HighlightTextColor);
        SetColor("BorderTone", "#AAB9B0", SystemColors.WindowTextColor);
        SetColor("ErrorInk", "#982334", SystemColors.WindowTextColor);

        void SetColor(string key, string normal, Color alternative)
        {
            var color = contrast ? alternative : (Color)ColorConverter.ConvertFromString(normal);
            if (Resources[key] is SolidColorBrush current && current.Color == color)
                return;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            Resources[key] = brush;
        }
    }
}
