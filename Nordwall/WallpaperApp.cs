using System.Diagnostics;

namespace Nordwall;

internal sealed class WallpaperApp : ApplicationContext
{
    private const string NoWallpaperLabel = "(No wallpaper)";

    private readonly string _directory;
    private readonly SettingsStore _settings;
    private readonly WallpaperController _controller;
    private readonly ContextMenuStrip _menu;
    private readonly NotifyIcon _tray;
    private readonly Icon _appIcon;
    private bool _isExiting;

    public WallpaperApp()
    {
        _directory = WallpaperCatalog.LocateDirectory();
        _settings = new SettingsStore();
        _menu = new ContextMenuStrip();
        _menu.Opening += (_, _) => RebuildMenu();

        _appIcon = LoadAppIcon();
        _tray = new NotifyIcon
        {
            Icon = _appIcon,
            Text = "Nordwall - starting",
            ContextMenuStrip = _menu,
            Visible = true
        };

        _controller = new WallpaperController(_directory, BundledContent.AssetsDirectory,
            _settings, ShowError);
        Application.Idle += HandleFirstIdle;
    }

    private void HandleFirstIdle(object? sender, EventArgs args)
    {
        Application.Idle -= HandleFirstIdle;
        _ = StartAsync();
    }

    private async Task StartAsync()
    {
        try
        {
            BundledContent.Prepare(_directory);
            await _controller.StartAsync();
            UpdateTrayText();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Startup error: {ex.Message}\n\n" +
                "Make sure Microsoft Edge WebView2 Runtime is installed, then restart Nordwall.",
                "Nordwall", MessageBoxButtons.OK, MessageBoxIcon.Error);
            ExitApp();
        }
    }

    private async void TogglePause()
    {
        if (!_controller.IsReady)
            return;

        try
        {
            await _controller.ToggleManualPauseAsync();
            UpdateTrayText();
        }
        catch (Exception ex)
        {
            ShowError("Cannot change playback state: " + ex.Message);
        }
    }

    private void RebuildMenu()
    {
        ClearMenu();

        var pause = new ToolStripMenuItem(_controller.IsManuallyPaused ? "Resume" : "Pause")
        {
            Enabled = _controller.IsReady
        };
        pause.Click += (_, _) => TogglePause();
        _menu.Items.Add(pause);
        _menu.Items.Add(new ToolStripSeparator());

        AddModeMenu();
        AddWallpaperMenus();
        _menu.Items.Add(new ToolStripSeparator());

        var autoPause = new ToolStripMenuItem("Pause for fullscreen applications")
        {
            Checked = _settings.Current.AutoPauseFullscreen
        };
        autoPause.Click += (_, _) => UpdatePreferences(
            preferences => preferences.AutoPauseFullscreen = !preferences.AutoPauseFullscreen);
        _menu.Items.Add(autoPause);

        bool startsWithWindows = StartupManager.IsEnabled();
        var startup = new ToolStripMenuItem("Launch at sign-in")
        {
            Checked = startsWithWindows
        };
        startup.Click += (_, _) => ChangeStartup(!startsWithWindows);
        _menu.Items.Add(startup);

        var folder = new ToolStripMenuItem("Open wallpapers folder");
        folder.Click += (_, _) => OpenWallpapersDirectory();
        _menu.Items.Add(folder);
        _menu.Items.Add(new ToolStripSeparator());

        var exit = new ToolStripMenuItem("Exit Nordwall");
        exit.Click += (_, _) => ExitApp();
        _menu.Items.Add(exit);
    }

    private void AddModeMenu()
    {
        var mode = new ToolStripMenuItem("Wallpaper mode");
        var separate = new ToolStripMenuItem("Separate wallpapers")
        {
            Checked = _settings.Current.Mode == WallpaperMode.Separate
        };
        separate.Click += (_, _) => UpdatePreferences(
            preferences => preferences.Mode = WallpaperMode.Separate);

        var span = new ToolStripMenuItem("Span across displays")
        {
            Checked = _settings.Current.Mode == WallpaperMode.Span
        };
        span.Click += (_, _) => UpdatePreferences(
            preferences => preferences.Mode = WallpaperMode.Span);
        mode.DropDownItems.Add(separate);
        mode.DropDownItems.Add(span);
        _menu.Items.Add(mode);
    }

    private void AddWallpaperMenus()
    {
        IReadOnlyList<WallpaperFile> wallpapers;
        try
        {
            wallpapers = WallpaperCatalog.GetAll(_directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _menu.Items.Add(new ToolStripMenuItem("Wallpapers unavailable") { Enabled = false });
            ShowError("Cannot list wallpapers: " + ex.Message);
            return;
        }

        if (_settings.Current.Mode == WallpaperMode.Span)
        {
            var span = new ToolStripMenuItem("Wallpaper across all displays");
            string? selected = _settings.Current.SpanWallpaper ?? _settings.Current.LastWallpaper;
            PopulateWallpaperChoices(span, wallpapers, selected,
                choice => UpdatePreferences(preferences => preferences.SpanWallpaper = choice));
            _menu.Items.Add(span);
            return;
        }

        foreach (Screen screen in Screen.AllScreens
                     .OrderByDescending(screen => screen.Primary)
                     .ThenBy(screen => screen.DeviceName, StringComparer.OrdinalIgnoreCase))
        {
            string deviceName = screen.DeviceName;
            var display = new ToolStripMenuItem(DescribeDisplay(screen));
            string? selected = _settings.Current.PerMonitorWallpapers.TryGetValue(
                deviceName, out string? choice) ? choice : _settings.Current.LastWallpaper;
            PopulateWallpaperChoices(display, wallpapers, selected,
                wallpaper => UpdatePreferences(preferences =>
                    preferences.PerMonitorWallpapers[deviceName] = wallpaper));
            _menu.Items.Add(display);
        }
    }

    private static void PopulateWallpaperChoices(ToolStripMenuItem parent,
        IReadOnlyList<WallpaperFile> wallpapers, string? selected, Action<string> choose)
    {
        bool selectedExists = !string.IsNullOrEmpty(selected)
            && wallpapers.Any(file => file.Name.Equals(selected, StringComparison.OrdinalIgnoreCase));
        var none = new ToolStripMenuItem(NoWallpaperLabel)
        {
            Checked = !selectedExists
        };
        none.Click += (_, _) => choose(string.Empty);
        parent.DropDownItems.Add(none);

        if (wallpapers.Count == 0)
        {
            parent.DropDownItems.Add(new ToolStripSeparator());
            parent.DropDownItems.Add(new ToolStripMenuItem("No wallpaper files found")
            {
                Enabled = false
            });
            return;
        }

        parent.DropDownItems.Add(new ToolStripSeparator());
        foreach (WallpaperFile wallpaper in wallpapers)
        {
            string wallpaperName = wallpaper.Name;
            var item = new ToolStripMenuItem(wallpaperName)
            {
                Checked = selectedExists && wallpaperName.Equals(
                    selected, StringComparison.OrdinalIgnoreCase)
            };
            item.Click += (_, _) => choose(wallpaperName);
            parent.DropDownItems.Add(item);
        }
    }

    private async void UpdatePreferences(Action<DisplayPreferences> update)
    {
        DisplayPreferences next = _settings.Current.Clone();
        update(next);
        try
        {
            await _controller.ApplySettingsAsync(next);
        }
        catch (Exception ex)
        {
            ShowError("Cannot apply wallpaper settings: " + ex.Message);
        }
    }

    private void ChangeStartup(bool enabled)
    {
        try
        {
            StartupManager.SetEnabled(enabled);
        }
        catch (Exception ex)
        {
            ShowError("Cannot change startup settings: " + ex.Message);
        }
    }

    private static string DescribeDisplay(Screen screen)
    {
        string name = screen.DeviceName.Replace(@"\\.\", string.Empty,
            StringComparison.OrdinalIgnoreCase);
        string primary = screen.Primary ? " (Primary)" : string.Empty;
        return $"{name} — {screen.Bounds.Width}×{screen.Bounds.Height}{primary}";
    }

    private void ClearMenu()
    {
        while (_menu.Items.Count != 0)
        {
            ToolStripItem item = _menu.Items[0];
            _menu.Items.RemoveAt(0);
            item.Dispose();
        }
    }

    private void OpenWallpapersDirectory()
    {
        try
        {
            Process.Start(new ProcessStartInfo(_directory) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException
                                   or System.ComponentModel.Win32Exception)
        {
            ShowError("Cannot open the wallpapers folder: " + ex.Message);
        }
    }

    private void UpdateTrayText()
    {
        _tray.Text = _controller.IsManuallyPaused
            ? "Nordwall - paused"
            : "Nordwall - animated wallpapers";
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            Icon? embedded = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (embedded != null)
                return embedded;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException
                                   or System.ComponentModel.Win32Exception)
        {
        }

        try
        {
            using Stream? iconData = typeof(WallpaperApp).Assembly.GetManifestResourceStream(
                "Nordwall.Bundled.Icon");
            if (iconData != null)
                return new Icon(iconData);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
        }

        return (Icon)SystemIcons.Application.Clone();
    }

    private void ShowError(string text)
    {
        if (!_isExiting)
            _tray.ShowBalloonTip(4000, "Nordwall", text, ToolTipIcon.Warning);
    }

    private void ExitApp()
    {
        if (_isExiting)
            return;

        _isExiting = true;
        Application.Idle -= HandleFirstIdle;
        _controller.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _appIcon.Dispose();
        _menu.Dispose();
        ExitThread();
    }
}
