using GitHubStore.App.Services.Preferences;
using GitHubStore.Platform.Win32.Shell;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace GitHubStore.App;

public sealed class MainWindow : Window
{
    private readonly PreferencesService _preferences;
    private readonly MainPage _shell;
    private readonly AccessibilitySettings _accessibilitySettings = new();
    private readonly GitHubStore.Core.Abstractions.ILauncherHotkeyRegistry? _hotkeys;

    public MainWindow(MainPage shell, WindowController windows, PreferencesService preferences,
        GitHubStore.Core.Abstractions.ILauncherHotkeyRegistry? hotkeys = null)
    {
        _shell = shell;
        _preferences = preferences;
        _hotkeys = hotkeys;
        Title = "GitHubStore · 开源应用目录";
        Content = shell;
        if (MicaControllerSupported())
        {
            SystemBackdrop = new MicaBackdrop();
            // 仅在支持 Mica 时让壳层背景透明，使顶部标题栏与左侧菜单栏共享同一片 Mica 材质。
            _shell.Background = new SolidColorBrush(Colors.Transparent);
        }
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            ExtendsContentIntoTitleBar = true;
            _shell.TitleBarElement.Visibility = Visibility.Visible;
            SetTitleBar(_shell.TitleBarElement);
        }
        // 自包含发布不注册包标识，标题栏与任务栏图标需显式指定，否则回退到默认图标。
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "githubstore.ico");
        if (File.Exists(iconPath)) AppWindow.SetIcon(iconPath);
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        // Launcher shortcuts are registered on this window so WM_HOTKEY reaches the view model.
        try { _hotkeys?.Attach(handle); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex); }
        var scale = windows.GetDpi(handle) / 96d;
        AppWindow.Resize(new SizeInt32((int)(1360 * scale), (int)(860 * scale)));
        _shell.Loaded += OnShellLoaded;
        _shell.ActualThemeChanged += OnActualThemeChanged;
        ApplyTheme(preferences.Current.Theme);
        ApplyTitleBarTheme();
        preferences.Changed += OnPreferencesChanged;
        Closed += OnClosed;
    }

    private void OnPreferencesChanged(object? sender, EventArgs args)
    {
        // Changed 可能来自工作线程；RequestedTheme 只能在 UI 线程设置。
        var dispatcher = DispatcherQueue;
        if (dispatcher is null) return;
        if (dispatcher.HasThreadAccess) ApplyTheme(_preferences.Current.Theme);
        else dispatcher.TryEnqueue(() => ApplyTheme(_preferences.Current.Theme));
    }

    private void OnShellLoaded(object sender, RoutedEventArgs args)
    {
        _shell.Loaded -= OnShellLoaded;
        ApplyTitleBarTheme();
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args) => ApplyTitleBarTheme();

    private void ApplyTheme(ThemeMode mode) => _shell.RequestedTheme = mode switch
    {
        ThemeMode.Light => ElementTheme.Light,
        ThemeMode.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };

    private void ApplyTitleBarTheme()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;

        var titleBar = AppWindow.TitleBar;
        if (_accessibilitySettings.HighContrast)
        {
            titleBar.ResetToDefault();
            return;
        }

        var isDark = _shell.ActualTheme == ElementTheme.Dark;
        var foreground = isDark ? Colors.White : Colors.Black;
        var inactiveForeground = isDark
            ? Color.FromArgb(255, 160, 160, 160)
            : Color.FromArgb(255, 110, 110, 110);

        if (ExtendsContentIntoTitleBar)
        {
            // 标题栏按钮使用透明背景，直接透出与左侧菜单栏完全一致的 Mica / 主题底色。
            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            titleBar.ButtonForegroundColor = foreground;
            titleBar.ButtonInactiveForegroundColor = inactiveForeground;
            titleBar.ButtonHoverBackgroundColor = isDark
                ? Color.FromArgb(22, 255, 255, 255)
                : Color.FromArgb(14, 0, 0, 0);
            titleBar.ButtonHoverForegroundColor = foreground;
            titleBar.ButtonPressedBackgroundColor = isDark
                ? Color.FromArgb(36, 255, 255, 255)
                : Color.FromArgb(24, 0, 0, 0);
            titleBar.ButtonPressedForegroundColor = foreground;
            return;
        }

        var background = _shell.Background is SolidColorBrush { Color.A: 255 } solid
            ? solid.Color
            : (isDark ? Color.FromArgb(255, 32, 32, 32) : Color.FromArgb(255, 243, 243, 243));
        var hoverBackground = Blend(background, foreground, 0.08);
        var pressedBackground = Blend(background, foreground, 0.14);

        titleBar.BackgroundColor = background;
        titleBar.ForegroundColor = foreground;
        titleBar.InactiveBackgroundColor = background;
        titleBar.InactiveForegroundColor = inactiveForeground;
        titleBar.ButtonBackgroundColor = background;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonInactiveBackgroundColor = background;
        titleBar.ButtonInactiveForegroundColor = inactiveForeground;
        titleBar.ButtonHoverBackgroundColor = hoverBackground;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedBackgroundColor = pressedBackground;
        titleBar.ButtonPressedForegroundColor = foreground;
    }

    private static Color Blend(Color background, Color foreground, double foregroundOpacity)
    {
        static byte BlendChannel(byte backgroundChannel, byte foregroundChannel, double opacity) =>
            (byte)Math.Round(backgroundChannel + ((foregroundChannel - backgroundChannel) * opacity));

        return Color.FromArgb(
            255,
            BlendChannel(background.R, foreground.R, foregroundOpacity),
            BlendChannel(background.G, foreground.G, foregroundOpacity),
            BlendChannel(background.B, foreground.B, foregroundOpacity));
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _preferences.Changed -= OnPreferencesChanged;
        _shell.Loaded -= OnShellLoaded;
        _shell.ActualThemeChanged -= OnActualThemeChanged;
        _hotkeys?.Dispose();
        _shell.Dispose();
    }

    private static bool MicaControllerSupported() =>
        Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported();
}
