using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NReader;

/// <summary>One notification, as Windows showed it.</summary>
public sealed class NotificationEntry
{
    /// <summary>The id Windows uses for the app that sent it (its AppUserModelID).</summary>
    public string AppId { get; set; } = "";

    public string AppName { get; set; } = "";

    public DateTimeOffset Time { get; set; }

    /// <summary>The first line of the notification. For a chat message this is usually the sender.</summary>
    public string Title { get; set; } = "";

    /// <summary>Everything after the first line.</summary>
    public string Body { get; set; } = "";

    /// <summary>True until the list has been opened after this notification arrived.</summary>
    public bool IsNew { get; set; }

    private string? _key;

    /// <summary>
    /// Identifies the notification across restarts. Windows does not promise that its own
    /// notification ids survive a reboot, so the key is built from what the notification says.
    /// </summary>
    [JsonIgnore]
    public string Key => _key ??= $"{AppId}|{Time.UtcTicks}|{StableHash(Title + "\n" + Body):x16}";

    /// <summary>FNV-1a. string.GetHashCode changes on every run, and these keys are saved to disk.</summary>
    private static ulong StableHash(string text)
    {
        ulong hash = 14695981039346656037;
        foreach (char c in text)
        {
            hash ^= c;
            hash *= 1099511628211;
        }
        return hash;
    }
}

internal static class AppPaths
{
    /// <summary>Where the history, the settings and the log are kept. The tests point this at a temporary folder.</summary>
    public static string DataDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NReader");

    public static string HistoryFile => Path.Combine(DataDir, "history.dat");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string LogFile => Path.Combine(DataDir, "nreader.log");
}

/// <summary>The few things a user can tune by hand in settings.json.</summary>
public sealed class Settings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Notifications older than this are dropped.</summary>
    public int RetentionDays { get; set; } = 30;

    /// <summary>Upper limit on how many notifications are kept.</summary>
    public int MaxEntries { get; set; } = 5000;

    /// <summary>Apps the user chose not to record: app id to display name.</summary>
    public Dictionary<string, string> MutedApps { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool InMemoryOnly { get; set; }

    public static Settings Load()
    {
        Settings settings;
        try
        {
            settings = File.Exists(AppPaths.SettingsFile)
                ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(AppPaths.SettingsFile)) ?? new Settings()
                : new Settings();
            settings.Tidy();
        }
        catch (Exception ex)
        {
            Log.Error("Could not read settings.json, using defaults", ex);
            settings = new Settings();
        }
        return settings;
    }

    /// <summary>Brings values typed by hand back into a sensible range.</summary>
    private void Tidy()
    {
        RetentionDays = Math.Clamp(RetentionDays, 1, 3650);
        MaxEntries = Math.Clamp(MaxEntries, 50, 100_000);

        // App ids are compared without regard to case. Copied one at a time, so that two entries
        // differing only by case merge into one instead of being an error.
        var muted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (appId, name) in MutedApps ?? new()) muted[appId] = name ?? "";
        MutedApps = muted;
    }

    public void Save()
    {
        if (InMemoryOnly) return;
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex)
        {
            Log.Error("Could not save settings.json", ex);
        }
    }
}

/// <summary>A small log for problems. It never contains notification text.</summary>
internal static class Log
{
    private const long MaxBytes = 512 * 1024;
    private static readonly object Gate = new();

    public static void Info(string message) => Write("INFO ", message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : $"{message}: {ex.GetType().Name}: {ex.Message}");

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.DataDir);
                var file = new FileInfo(AppPaths.LogFile);
                if (file.Exists && file.Length > MaxBytes)
                    File.Move(AppPaths.LogFile, AppPaths.LogFile + ".old", overwrite: true);
                File.AppendAllText(AppPaths.LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never be the reason the app fails.
        }
    }
}
