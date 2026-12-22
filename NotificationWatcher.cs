using System.IO;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace NReader;

public enum WatcherState
{
    Starting,
    Running,
    /// <summary>Windows refused access to notifications (a privacy setting).</summary>
    Denied,
    /// <summary>Asking Windows failed for some other reason. The watcher keeps retrying.</summary>
    Failed,
}

/// <summary>
/// Notices when Windows receives a notification and reports the ones it has not seen before.
///
/// Windows has an event for "a notification arrived", but it only works for apps installed as a
/// package. For a plain desktop program subscribing fails with "Element not found". The only way
/// left is to ask Windows for its whole list and compare, and one such question costs about
/// 11 ms of processor time, which is too much to spend every second forever.
///
/// So this watches something cheap first. Windows keeps its notifications in a small database
/// file, and that file changes the instant a notification arrives or leaves. Looking at the
/// file's size and timestamp costs next to nothing, so that is done twice a second, and the
/// full question is only asked when the file has changed.
/// </summary>
public sealed class NotificationWatcher
{
    /// <summary>How often the database file is looked at.</summary>
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(500);

    /// <summary>After a change, ask once more a moment later in case the first answer came too early.</summary>
    private static readonly TimeSpan FollowUp = TimeSpan.FromMilliseconds(1500);

    /// <summary>Ask anyway this often, in case a change to the file was missed.</summary>
    private static readonly TimeSpan SafetyNet = TimeSpan.FromSeconds(30);

    /// <summary>How often to ask when the database file cannot be found at all.</summary>
    private static readonly TimeSpan BlindInterval = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan RetryAfterError = TimeSpan.FromSeconds(5);

    /// <summary>How long Windows gets to answer before the question is given up and asked again.</summary>
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The same for the access request, which can be waiting on the user.</summary>
    private static readonly TimeSpan AccessTimeout = TimeSpan.FromMinutes(5);

    private static readonly string DatabasePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        @"Microsoft\Windows\Notifications\wpndatabase.db");

    private readonly CancellationTokenSource _stop = new();
    private WatcherState _state = WatcherState.Starting;

    /// <summary>
    /// Raised on a background thread when something changed: the notifications that are new,
    /// and the keys of everything Windows is holding at the moment.
    /// </summary>
    public event Action<IReadOnlyList<NotificationEntry>, HashSet<string>>? Polled;

    /// <summary>Raised on a background thread.</summary>
    public event Action<WatcherState>? StateChanged;

    public void Start() => Task.Run(async () =>
    {
        // Nothing should be able to end the watching for good while the program keeps running.
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await LoopAsync(_stop.Token);
            }
            catch (Exception ex)
            {
                Log.Error("The notification watcher stopped and is being restarted", ex);
                SetState(WatcherState.Failed);
                try { await Task.Delay(RetryAfterError, _stop.Token); } catch (OperationCanceledException) { }
            }
        }
    });

    public void Stop() => _stop.Cancel();

    private async Task LoopAsync(CancellationToken stop)
    {
        UserNotificationListener? listener = null;

        // What Windows held at the last check: (its id, its creation time) -> our key for it.
        // Anything found here was already reported, so its text does not need reading again.
        var live = new Dictionary<(uint, long), string>();
        bool first = true;
        string? lastError = null;

        (long, long, long, long)? lastStamp = null;
        long lastAsked = long.MinValue / 2;
        long followUpAt = 0;

        while (!stop.IsCancellationRequested)
        {
            var wait = Tick;
            long now = Environment.TickCount64;

            var stamp = DatabaseStamp();
            bool ask;
            if (stamp == null)
            {
                ask = now - lastAsked >= BlindInterval.TotalMilliseconds;
            }
            else if (stamp != lastStamp)
            {
                lastStamp = stamp;
                followUpAt = now + (long)FollowUp.TotalMilliseconds;
                ask = true;
            }
            else if (followUpAt != 0 && now >= followUpAt)
            {
                followUpAt = 0;
                ask = true;
            }
            else
            {
                ask = now - lastAsked >= SafetyNet.TotalMilliseconds;
            }

            if (ask)
            {
                lastAsked = now;
                try
                {
                    listener ??= UserNotificationListener.Current;

                    var access = listener.GetAccessStatus();
                    if (access != UserNotificationListenerAccessStatus.Allowed)
                        access = await listener.RequestAccessAsync().AsTask().WaitAsync(AccessTimeout, stop);

                    if (access != UserNotificationListenerAccessStatus.Allowed)
                    {
                        SetState(WatcherState.Denied);
                        lastStamp = null;   // ask again on the next round, whatever the file says
                        wait = RetryAfterError;
                    }
                    else
                    {
                        var current = await listener.GetNotificationsAsync(NotificationKinds.Toast).AsTask().WaitAsync(AnswerTimeout, stop);

                        var next = new Dictionary<(uint, long), string>(current.Count);
                        List<NotificationEntry>? fresh = null;
                        foreach (var notification in current)
                        {
                            (uint, long) id;
                            DateTimeOffset created;
                            try
                            {
                                created = notification.CreationTime;
                                id = (notification.Id, created.UtcTicks);
                            }
                            catch
                            {
                                continue;
                            }

                            if (live.TryGetValue(id, out var known))
                            {
                                next[id] = known;
                                continue;
                            }

                            var entry = Read(notification, created);
                            next[id] = entry.Key;
                            (fresh ??= new()).Add(entry);
                        }

                        // With nothing new and the same count, the set is the same as last time.
                        bool changed = first || fresh != null || next.Count != live.Count;
                        live = next;
                        first = false;
                        lastError = null;
                        SetState(WatcherState.Running);

                        if (changed)
                            Polled?.Invoke(fresh ?? (IReadOnlyList<NotificationEntry>)Array.Empty<NotificationEntry>(), new HashSet<string>(live.Values));
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // This also catches Windows cancelling a question or never answering it. Those
                    // must lead to another try, not to the end of the loop.
                    // Log each distinct failure once, not on every attempt.
                    string error = $"{ex.GetType().Name}: {ex.Message}";
                    if (error != lastError)
                    {
                        Log.Error("Could not read notifications from Windows", ex);
                        lastError = error;
                    }
                    SetState(WatcherState.Failed);
                    lastStamp = null;
                    wait = RetryAfterError;
                }
            }

            try { await Task.Delay(wait, stop); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// The size and last-written time of the notification database and its journal. Null if the
    /// file is not where it is expected, in which case the watcher falls back to asking on a timer.
    /// </summary>
    private static (long, long, long, long)? DatabaseStamp()
    {
        try
        {
            var database = new FileInfo(DatabasePath);
            if (!database.Exists) return null;

            // New writes land in the "-wal" journal first and are folded into the main file later.
            var journal = new FileInfo(DatabasePath + "-wal");
            return journal.Exists
                ? (database.Length, database.LastWriteTimeUtc.Ticks, journal.Length, journal.LastWriteTimeUtc.Ticks)
                : (database.Length, database.LastWriteTimeUtc.Ticks, -1L, 0L);
        }
        catch
        {
            return null;
        }
    }

    private void SetState(WatcherState state)
    {
        if (state == _state) return;
        _state = state;
        Log.Info($"Notification access: {state}");
        StateChanged?.Invoke(state);
    }

    private static NotificationEntry Read(UserNotification notification, DateTimeOffset created)
    {
        string appId = "", appName = "";
        try
        {
            var app = notification.AppInfo;
            if (app != null)
            {
                appId = app.AppUserModelId ?? "";
                try { appName = app.DisplayInfo?.DisplayName ?? ""; } catch { }
            }
        }
        catch
        {
            // Some system notifications have no app behind them.
        }

        var lines = new List<string>();
        try
        {
            var visual = notification.Notification?.Visual;
            if (visual != null)
            {
                var toast = visual.GetBinding(KnownNotificationBindings.ToastGeneric);
                if (toast != null) AddLines(toast, lines);
                if (lines.Count == 0)
                {
                    foreach (var other in visual.Bindings) AddLines(other, lines);
                }
            }
        }
        catch
        {
            // A notification without readable text is still recorded, just empty.
        }

        if (string.IsNullOrWhiteSpace(appName))
            appName = ShellApps.TryGetName(appId) ?? GuessName(appId);

        return new NotificationEntry
        {
            AppId = appId,
            AppName = appName.Trim(),
            Time = created,
            Title = lines.Count > 0 ? lines[0] : "",
            Body = string.Join("\n", lines.Skip(1)),
        };
    }

    private static void AddLines(NotificationBinding binding, List<string> lines)
    {
        foreach (var element in binding.GetTextElements())
        {
            string? text = element.Text?.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
            if (!string.IsNullOrEmpty(text)) lines.Add(text);
        }
    }

    /// <summary>Makes something readable out of an app id when Windows gave no name for it.</summary>
    private static string GuessName(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return "Unknown app";

        // Packaged apps look like "5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App".
        int bang = appId.IndexOf('!');
        if (bang > 0)
        {
            string family = appId[..bang];
            int underscore = family.LastIndexOf('_');
            if (underscore > 0) family = family[..underscore];
            int dot = family.LastIndexOf('.');
            return dot >= 0 && dot < family.Length - 1 ? family[(dot + 1)..] : family;
        }

        // Desktop programs are often a path to the .exe.
        if (appId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return Path.GetFileNameWithoutExtension(appId.Replace('/', '\\'));

        return appId;
    }
}
