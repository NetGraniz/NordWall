using Microsoft.Web.WebView2.Core;

namespace Nordwall;

/// <summary>
/// Manages one WebView2 per display in Separate mode, or one shared WebView2
/// covering the whole virtual desktop in Span mode. A single span renderer
/// keeps the animation synchronized and avoids duplicate video decoding.
/// </summary>
internal sealed class WallpaperController : IDisposable
{
    private const string SpanKey = "__span__";
    private const int PollIntervalMs = 1600;
    private const int MaximumRecoveryDelayMs = 15000;

    private readonly string _wallpapersDirectory;
    private readonly string _assetsDirectory;
    private readonly SettingsStore _settings;
    private readonly Action<string> _reportError;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly Dictionary<string, WallpaperForm> _views =
        new(StringComparer.OrdinalIgnoreCase);
    private KeyValuePair<string, WallpaperForm>[] _viewSnapshot = [];

    private CoreWebView2Environment? _environment;
    private string _displaySignature = string.Empty;
    private bool _checking;
    private bool _running;
    private bool _disposed;
    private bool _manualPause;
    private ShellRestartWatcher? _shellWatcher;
    private DesktopLayer.ShellIdentity _configuredShell;
    private int _shellRevision;
    private int _configuredShellRevision;
    private bool _recoveryPending;
    private int _recoveryFailures;
    private long _nextRecoveryAttempt;

    public bool IsReady => _running && !_disposed;
    public bool IsManuallyPaused => _manualPause;

    public WallpaperController(string wallpapersDirectory, string assetsDirectory,
        SettingsStore settings, Action<string> reportError)
    {
        _wallpapersDirectory = wallpapersDirectory;
        _assetsDirectory = assetsDirectory;
        _settings = settings;
        _reportError = reportError;
        _pollTimer = new System.Windows.Forms.Timer { Interval = PollIntervalMs };
        _pollTimer.Tick += PollTimerTick;
    }

    public async Task StartAsync()
    {
        await _operationGate.WaitAsync();
        try
        {
            if (_disposed)
                return;

            string profile = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Nordwall", "WebView2");
            Directory.CreateDirectory(profile);
            _environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            if (_disposed)
                return;
            // The watcher only marks a revision. The existing timer performs
            // recovery under the same gate as settings and playback operations.
            try
            {
                _shellWatcher = new ShellRestartWatcher(() => _shellRevision++);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                // Polling the shell identity and window handles is the fallback.
                System.Diagnostics.Debug.WriteLine(ex);
            }
            await ConfigureWindowsAsync();
            if (_disposed)
                return;
            _running = true;
            _pollTimer.Start();
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task ApplySettingsAsync(DisplayPreferences newSettings)
    {
        await _operationGate.WaitAsync();
        try
        {
            if (_disposed)
                return;
            _settings.Save(newSettings);
            if (_running)
            {
                if (NeedsRecovery(DesktopLayer.GetShellIdentity()))
                    await RecoverDesktopAsync();
                else
                    await ConfigureWindowsAsync();
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    public async Task ToggleManualPauseAsync()
    {
        await _operationGate.WaitAsync();
        try
        {
            if (_disposed)
                return;
            _manualPause = !_manualPause;
            if (NeedsRecovery(DesktopLayer.GetShellIdentity()))
                await RecoverDesktopAsync();
            else
                await RefreshPauseAsync(Screen.AllScreens);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async void PollTimerTick(object? sender, EventArgs args)
    {
        if (_disposed || _checking)
            return;

        _checking = true;
        bool entered = false;
        try
        {
            await _operationGate.WaitAsync();
            entered = true;
            if (_disposed)
                return;

            Screen[] screens = Screen.AllScreens;
            if (NeedsRecovery(DesktopLayer.GetShellIdentity()))
                await RecoverDesktopAsync();
            else if (CalculateSignature(screens) != _displaySignature)
                await ConfigureWindowsAsync();
            else
                await RefreshPauseAsync(screens);
        }
        catch (Exception ex)
        {
            if (!_disposed && NeedsRecovery(DesktopLayer.GetShellIdentity()))
                RequestRecovery();
            else if (!_disposed)
                _reportError("Display monitoring: " + ex.Message);
        }
        finally
        {
            if (entered)
                _operationGate.Release();
            _checking = false;
        }
    }

    private bool NeedsRecovery(DesktopLayer.ShellIdentity shell)
    {
        if (_recoveryPending || !shell.IsAvailable || shell != _configuredShell ||
            _shellRevision != _configuredShellRevision)
            return true;

        foreach (var entry in _viewSnapshot)
        {
            if (!entry.Value.IsRendererAlive)
                return true;
        }
        return false;
    }

    private void RequestRecovery()
    {
        if (_recoveryPending)
            return;
        _recoveryPending = true;
        _recoveryFailures = 0;
        _nextRecoveryAttempt = 0;
    }

    private async Task RecoverDesktopAsync()
    {
        RequestRecovery();
        if (_disposed || Environment.TickCount64 < _nextRecoveryAttempt)
            return;

        // Release invalid renderers before allocating new ones. While Explorer
        // is absent, wait for the next existing timer tick rather than spin.
        ReleaseViews();
        if (!DesktopLayer.GetShellIdentity().IsAvailable)
        {
            _nextRecoveryAttempt = Environment.TickCount64 + PollIntervalMs;
            return;
        }

        await ConfigureWindowsAsync(recovering: true);
    }

    private void ScheduleRecoveryRetry(Exception ex)
    {
        RequestRecovery();
        int previousFailures = _recoveryFailures;
        _recoveryFailures = Math.Min(_recoveryFailures + 1, 5);
        int delay = Math.Min(MaximumRecoveryDelayMs,
            PollIntervalMs * (1 << (_recoveryFailures - 1)));
        _nextRecoveryAttempt = Environment.TickCount64 + delay;
        System.Diagnostics.Debug.WriteLine("Desktop recovery: " + ex);
        // Don't flood the tray while Explorer starts. A persistent failure is
        // reported once, but retries continue in case the shell becomes ready.
        if (previousFailures < 5 && _recoveryFailures == 5)
            _reportError("Unable to restore desktop wallpapers: " + ex.Message);
    }

    private async Task ConfigureWindowsAsync(bool recovering = false)
    {
        if (_disposed)
            return;

        DesktopLayer.ShellIdentity shell = DesktopLayer.GetShellIdentity();
        int shellRevision = _shellRevision;
        if (!shell.IsAvailable)
        {
            RequestRecovery();
            return;
        }

        var prepared = new Dictionary<string, WallpaperForm>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Screen[] screens = Screen.AllScreens;
            if (screens.Length == 0)
                throw new InvalidOperationException("Windows did not report any displays.");

            var targets = new List<(string Key, Rectangle Bounds)>();
            if (_settings.Current.Mode == WallpaperMode.Span)
                targets.Add((SpanKey, screens.Select(s => s.Bounds).Aggregate(Rectangle.Union)));
            else
                targets.AddRange(screens.Select(s => (s.DeviceName, s.Bounds)));

            if (_environment is null)
                throw new InvalidOperationException("The WebView2 environment is not ready.");

            foreach ((string key, Rectangle bounds) in targets)
            {
                WallpaperFile? wallpaper = PickWallpaper(key);
                if (wallpaper is null)
                    continue; // Keep the normal Windows wallpaper on this display.

                var view = new WallpaperForm(_wallpapersDirectory, _assetsDirectory,
                    bounds, _reportError);
                prepared.Add(key, view);

                if (!view.AttachToDesktop(out string failureReason))
                    throw new InvalidOperationException(
                        $"Could not attach {key} to the desktop: {failureReason}");

                view.Show();
                await view.InitializeBrowserAsync(_environment);
                if (_disposed)
                    throw new ObjectDisposedException(nameof(WallpaperController));
                if (!view.IsRendererAlive || shell != DesktopLayer.GetShellIdentity() ||
                    shellRevision != _shellRevision)
                    throw new InvalidOperationException("Desktop shell changed during wallpaper initialization.");

                view.Display(wallpaper);
            }

            ReleaseViews();
            foreach ((string key, WallpaperForm view) in prepared)
                _views[key] = view;
            _viewSnapshot = _views.ToArray();
            prepared.Clear();

            await RefreshPauseAsync(screens);
            if (_disposed)
                return;
            if (shell != DesktopLayer.GetShellIdentity() || shellRevision != _shellRevision ||
                _viewSnapshot.Any(entry => !entry.Value.IsRendererAlive))
                throw new InvalidOperationException("Desktop shell changed during wallpaper configuration.");

            _displaySignature = CalculateSignature(screens);
            _configuredShell = shell;
            _configuredShellRevision = shellRevision;
            _recoveryPending = false;
            _recoveryFailures = 0;
            _nextRecoveryAttempt = 0;
        }
        catch (Exception ex)
        {
            bool lostAttachment = prepared.Values.Any(form => form.HasLostDesktopAttachment) ||
                _viewSnapshot.Any(entry => !entry.Value.IsRendererAlive);
            foreach (WallpaperForm form in prepared.Values)
                DisposeView(form);

            if (_disposed)
                return;
            if (recovering || shell != DesktopLayer.GetShellIdentity() ||
                shellRevision != _shellRevision || (_running && lostAttachment))
            {
                ScheduleRecoveryRetry(ex);
                return;
            }

            if (!_running)
                throw;

            _reportError("Unable to update display layout: " + ex.Message);
        }
    }

    private WallpaperFile? PickWallpaper(string key)
    {
        IReadOnlyList<WallpaperFile> files = WallpaperCatalog.GetAll(_wallpapersDirectory);
        if (files.Count == 0)
            return null;

        DisplayPreferences prefs = _settings.Current;
        string? name;
        if (key == SpanKey)
        {
            name = prefs.SpanWallpaper ?? prefs.LastWallpaper;
        }
        else
        {
            name = prefs.PerMonitorWallpapers.TryGetValue(key, out string? selected)
                ? selected : prefs.LastWallpaper;
        }

        // An unset or explicitly empty choice means "No wallpaper". Only the
        // old v0.3 LastWallpaper value is migrated automatically.
        if (string.IsNullOrEmpty(name))
            return null;

        return files.FirstOrDefault(file => file.Name.Equals(name,
            StringComparison.OrdinalIgnoreCase));
    }

    private async Task RefreshPauseAsync(Screen[] screens)
    {
        if (_disposed || _viewSnapshot.Length == 0)
            return;

        HashSet<string> fullscreen = _settings.Current.AutoPauseFullscreen
            ? FullscreenDetector.FindCoveredDisplays(screens)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach ((string key, WallpaperForm view) in _viewSnapshot)
        {
            if (_disposed)
                return;
            bool autoPause = key == SpanKey
                ? fullscreen.Count > 0
                : fullscreen.Contains(key);
            await view.SetPlaybackPausedAsync(_manualPause || autoPause);
        }
    }

    private static string CalculateSignature(Screen[] screens) => string.Join("|",
        screens.OrderBy(s => s.DeviceName, StringComparer.OrdinalIgnoreCase)
            .Select(s => $"{s.DeviceName}:{s.Bounds.X},{s.Bounds.Y}," +
                         $"{s.Bounds.Width},{s.Bounds.Height}:{s.Primary}"));

    private static void DisposeView(WallpaperForm view)
    {
        // Explorer can destroy the native child before WinForms receives its
        // teardown notifications. Dispose the managed control even in that case.
        bool stale = !view.HasDesktopAttachment;
        try
        {
            view.Dispose();
        }
        catch (Exception ex) when ((stale || !view.HasDesktopAttachment) &&
            (ex is InvalidOperationException or System.Runtime.InteropServices.COMException))
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    private void ReleaseViews()
    {
        var old = _viewSnapshot;
        _views.Clear();
        _viewSnapshot = [];
        foreach (var entry in old)
            DisposeView(entry.Value);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _pollTimer.Stop();
        _pollTimer.Dispose();
        _shellWatcher?.Dispose();
        ReleaseViews();
    }
}
