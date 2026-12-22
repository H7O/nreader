using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;

namespace NReader;

/// <summary>What the program was asked to do on its command line.</summary>
internal sealed class Options
{
    /// <summary>Start with only the tray icon. This is how Windows starts it at sign-in.</summary>
    public bool Background { get; private set; }

    /// <summary>Ask the copy that is already running to save and close.</summary>
    public bool Exit { get; private set; }

    /// <summary>Show made-up notifications and leave the real ones alone. Nothing is read or saved.</summary>
    public bool Demo { get; private set; }

    /// <summary>With --demo: write a picture of the window to this file, then quit.</summary>
    public string? Screenshot { get; private set; }

    /// <summary>"light" or "dark", to ignore the Windows setting.</summary>
    public string? Theme { get; private set; }

    public static Options Parse(string[] args)
    {
        var options = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--background": options.Background = true; break;
                case "--exit": options.Exit = true; break;
                case "--demo": options.Demo = true; break;
                case "--screenshot" when i + 1 < args.Length:
                    // Made absolute now, because the program moves to its own folder once it starts.
                    options.Screenshot = Path.GetFullPath(args[++i]);
                    options.Demo = true;
                    break;
                case "--theme" when i + 1 < args.Length:
                    string theme = args[++i].ToLowerInvariant();
                    if (theme is "light" or "dark") options.Theme = theme;
                    break;
            }
        }
        return options;
    }
}

public partial class App : Application
{
    // "Local\" means per signed-in user session, so two users on the same PC do not collide.
    private const string InstanceName = @"Local\NReader.Instance";
    private const string ShowSignalName = @"Local\NReader.Show";
    private const string ExitSignalName = @"Local\NReader.Exit";

    private Mutex? _instance;
    private bool _ownsInstance;
    private EventWaitHandle? _showSignal;
    private EventWaitHandle? _exitSignal;

    private Settings? _settings;
    private HistoryStore? _store;
    private AppDirectory? _apps;
    private TrayIcon? _tray;
    private NotificationWatcher? _watcher;
    private FlyoutWindow? _flyout;
    private DispatcherTimer? _trimTimer;

    public Settings Settings => _settings!;
    public HistoryStore Store => _store!;
    public AppDirectory Apps => _apps!;
    public bool IsExiting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error("Fatal error", args.ExceptionObject as Exception);

        var options = Options.Parse(e.Args);
        try
        {
            Start(options);
        }
        catch (Exception ex)
        {
            // A program that got only halfway would sit there with no icon and no window, and still
            // make every later start hand over to it. Say what happened and stop instead.
            Log.Error("Could not start", ex);
            if (options.Screenshot == null)
            {
                MessageBox.Show($"NReader could not start.\n\n{ex.Message}\n\nThe details are in {AppPaths.LogFile}",
                    "NReader", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            Shutdown(1);
            return;
        }

        // Once it is up, a problem with one click or one notification is logged and the program carries on.
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("Unexpected error", args.Exception);
            args.Handled = true;
        };
    }

    private void Start(Options options)
    {
        // Wherever it was started from, do not keep that folder in use for as long as the program runs.
        try { Directory.SetCurrentDirectory(AppContext.BaseDirectory); } catch { }

        // The demo never touches the tray copy or its data, so it can run alongside it.
        if (!options.Demo && !BecomeTheOnlyInstance(options))
        {
            Shutdown();
            return;
        }

        Theme.Initialize(options.Theme);

        if (options.Demo)
        {
            _settings = new Settings { InMemoryOnly = true };
            _store = HistoryStore.InMemory(_settings, DevTools.SampleEntries());
        }
        else
        {
            _settings = Settings.Load();
            _store = HistoryStore.Open(_settings, AppPaths.HistoryFile);
        }

        _apps = new AppDirectory(Dispatcher);
        _flyout = new FlyoutWindow(this);
        _flyout.SetNotSaving(!_store.CanSave);

        if (options.Screenshot != null)
        {
            DevTools.Capture(this, _flyout, options.Screenshot, ExitApp);
            return;
        }

        _tray = new TrayIcon();
        _tray.LeftDown += () => _flyout.NoteTrayPress();
        _tray.LeftClick += () => _flyout.Toggle();
        _tray.RightClick += ShowTrayMenu;
        _store.Changed += _ => RefreshTray();
        _flyout.IsVisibleChanged += (_, _) => RefreshTray();
        Theme.Changed += RefreshTray;
        RefreshTray();

        if (!options.Demo)
        {
            _watcher = new NotificationWatcher();
            _watcher.Polled += (fresh, live) => Dispatcher.InvokeAsync(() => _store.Apply(fresh, live));
            _watcher.StateChanged += state => Dispatcher.InvokeAsync(() => _flyout.SetWatcherState(state));
            _watcher.Start();
            Log.Info($"Started, {_store.Entries.Count} saved notifications");
        }

        if (options.Background) TrimMemorySoon();
        else _flyout.ShowFlyout();
    }

    /// <summary>
    /// A few seconds after the list is put away, gives back the memory it needed. The program
    /// spends nearly all its time with only the tray icon showing, so it should be small then.
    /// </summary>
    internal void TrimMemorySoon()
    {
        if (_trimTimer == null)
        {
            _trimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _trimTimer.Tick += (_, _) =>
            {
                _trimTimer.Stop();
                if (_flyout is { IsVisible: true }) return;
                GC.Collect();
                using var me = Process.GetCurrentProcess();
                Native.EmptyWorkingSet(me.Handle);
            };
        }
        _trimTimer.Stop();
        _trimTimer.Start();
    }

    /// <summary>
    /// Returns true if this is the copy that should keep running. If another copy already owns
    /// the tray icon, the request is passed on to it and this one quits.
    /// </summary>
    private bool BecomeTheOnlyInstance(Options options)
    {
        bool first;
        try
        {
            _instance = new Mutex(initiallyOwned: true, InstanceName, out first);
        }
        catch (UnauthorizedAccessException)
        {
            // The running copy was started as administrator and this one was not.
            return false;
        }

        if (!first)
        {
            if (options.Exit)
            {
                // Find the other copy before asking it to stop, then wait until its process is really
                // gone. Whoever asked (the install script) wants to replace its files next.
                using var me = Process.GetCurrentProcess();
                var others = Process.GetProcessesByName(me.ProcessName)
                    .Where(p => p.Id != me.Id && p.SessionId == me.SessionId)
                    .ToList();
                Signal(ExitSignalName);
                foreach (var other in others)
                {
                    try { other.WaitForExit(10_000); } catch { }
                    other.Dispose();
                }
            }
            else if (!options.Background)
            {
                // Starting the program again is how you open the list from the Start menu.
                Native.AllowSetForegroundWindow(Native.ASFW_ANY);
                Signal(ShowSignalName);
            }
            return false;
        }

        _ownsInstance = true;
        if (options.Exit) return false;   // nothing is running, so there is nothing to stop

        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
        _exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ExitSignalName);
        ThreadPool.RegisterWaitForSingleObject(_showSignal, (_, _) => Dispatcher.InvokeAsync(() => _flyout?.ShowFlyout()), null, Timeout.Infinite, false);
        ThreadPool.RegisterWaitForSingleObject(_exitSignal, (_, _) => Dispatcher.InvokeAsync(ExitApp), null, Timeout.Infinite, false);
        return true;
    }

    private static void Signal(string name)
    {
        try
        {
            using var signal = EventWaitHandle.OpenExisting(name);
            signal.Set();
        }
        catch
        {
            // The other copy is still starting up or is already on its way out.
        }
    }

    private void RefreshTray()
    {
        // While the list is open you are looking at the new ones, so the dot goes away.
        _tray?.Update(_flyout is { IsVisible: true } ? 0 : Store.NewCount);
    }

    // ---- menus ----

    internal static MenuItem NewMenuItem(string header, Action onClick)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => onClick();
        return item;
    }

    /// <summary>The menu behind the "..." button and behind a right-click on the tray icon.</summary>
    internal ContextMenu BuildMenu(bool forTray)
    {
        var menu = new ContextMenu();

        if (forTray)
        {
            menu.Items.Add(NewMenuItem("Open", () => _flyout?.ShowFlyout()));
            menu.Items.Add(new Separator());
        }

        var clear = NewMenuItem("Clear all…", ConfirmClearAll);
        clear.IsEnabled = Store.Entries.Count > 0;
        menu.Items.Add(clear);

        if (Settings.MutedApps.Count > 0)
        {
            var muted = new MenuItem { Header = "Apps not being saved" };
            foreach (var (appId, name) in Settings.MutedApps.OrderBy(pair => pair.Value, StringComparer.CurrentCultureIgnoreCase))
                muted.Items.Add(NewMenuItem($"Save {name} again", () => UnmuteApp(appId)));
            menu.Items.Add(muted);
        }

        menu.Items.Add(new Separator());

        var autostart = new MenuItem { Header = "Start with Windows", IsCheckable = true, IsChecked = Autostart.IsEnabled };
        autostart.Click += (_, _) => Autostart.Set(autostart.IsChecked);
        menu.Items.Add(autostart);

        menu.Items.Add(NewMenuItem("Windows notification settings", () => OpenUri("ms-settings:notifications")));
        menu.Items.Add(new Separator());
        menu.Items.Add(NewMenuItem("Exit", ExitApp));
        return menu;
    }

    /// <summary>"Clear all" throws away up to a month of messages, so it asks first.</summary>
    private void ConfirmClearAll()
    {
        int count = Store.Entries.Count;
        if (_flyout == null || count == 0) return;

        // Asked over the open list, so it is plain what is about to go.
        _flyout.ShowFlyout();
        string question = count == 1 ? "Delete the 1 saved notification?" : $"Delete all {count} saved notifications?";
        if (_flyout.Confirm(question + "\n\nThis cannot be undone.")) Store.Clear();
    }

    private void ShowTrayMenu()
    {
        _flyout?.HideFlyout();

        var menu = BuildMenu(forTray: true);
        menu.Placement = PlacementMode.MousePoint;
        menu.Opened += (_, _) =>
        {
            // A menu that belongs to no window only closes on an outside click if it is the foreground window.
            if (PresentationSource.FromVisual(menu) is HwndSource source) Native.SetForegroundWindow(source.Handle);
        };
        menu.IsOpen = true;
    }

    // ---- actions shared by the list and the menus ----

    internal void MuteApp(string appId, string name)
    {
        Settings.MutedApps[appId] = name;
        Settings.Save();
    }

    private void UnmuteApp(string appId)
    {
        Settings.MutedApps.Remove(appId);
        Settings.Save();
    }

    /// <summary>Opens the app a notification came from. It cannot jump to the exact chat, only to the app.</summary>
    internal void LaunchApp(string appId)
    {
        if (string.IsNullOrEmpty(appId)) return;
        try
        {
            Process.Start(new ProcessStartInfo(ShellApps.PathFor(appId)) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error($"Could not open {appId}", ex);
        }
    }

    internal void OpenUri(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error($"Could not open {uri}", ex);
        }
    }

    internal void ExitApp()
    {
        if (IsExiting) return;
        IsExiting = true;
        Shutdown();
    }

    // ---- shutting down ----

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _store?.Flush();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _watcher?.Stop();
        _store?.Flush();
        _tray?.Dispose();

        if (_ownsInstance)
        {
            try { _instance?.ReleaseMutex(); } catch { }
        }
        _instance?.Dispose();
        _showSignal?.Dispose();
        _exitSignal?.Dispose();

        if (_watcher != null) Log.Info("Stopped");
        base.OnExit(e);
    }
}
