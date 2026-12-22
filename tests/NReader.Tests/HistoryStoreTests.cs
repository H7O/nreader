using System.IO;

namespace NReader.Tests;

public class HistoryStoreTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    private static NotificationEntry Message(string title, int minutesAgo = 1, string app = "app.one", string body = "hello") =>
        new() { AppId = app, AppName = app, Time = Now.AddMinutes(-minutesAgo), Title = title, Body = body };

    /// <summary>The same notification as Windows would hand it over a second time: equal content, a new object.</summary>
    private static NotificationEntry Again(NotificationEntry e) =>
        new() { AppId = e.AppId, AppName = e.AppName, Time = e.Time, Title = e.Title, Body = e.Body };

    /// <summary>What Windows says it is holding at the moment.</summary>
    private static HashSet<string> Holding(params NotificationEntry[] held) => held.Select(e => e.Key).ToHashSet();

    private static string NewPath() => Path.Combine(TestSetup.NewFolder(), "history.dat");

    private static HistoryStore Open(string path, Settings? settings = null) => HistoryStore.Open(settings ?? new Settings(), path);

    private static IEnumerable<string> Titles(HistoryStore store) => store.Entries.Select(e => e.Title);

    // ---- recording

    [Fact]
    public void Saves_and_loads_back_newest_first()
    {
        string path = NewPath();
        var store = Open(path);
        var a = Message("A", minutesAgo: 2);
        var b = Message("B", minutesAgo: 1);
        store.Apply(new[] { a, b }, Holding(a, b));
        store.Flush();

        var reopened = Open(path);
        Assert.Equal(new[] { "B", "A" }, Titles(reopened));
        Assert.Equal(2, reopened.NewCount);
    }

    [Fact]
    public void Marking_everything_as_read_is_saved()
    {
        string path = NewPath();
        var store = Open(path);
        var a = Message("A");
        store.Apply(new[] { a }, Holding(a));
        store.MarkAllSeen();
        store.Flush();

        Assert.Equal(0, Open(path).NewCount);
    }

    [Fact]
    public void The_same_notification_is_recorded_once()
    {
        var store = Open(NewPath());
        var a = Message("A");
        store.Apply(new[] { a }, Holding(a));
        store.Apply(new[] { Again(a) }, Holding(a));

        Assert.Single(store.Entries);
    }

    [Fact]
    public void A_notification_with_the_same_title_but_other_text_is_a_different_one()
    {
        var store = Open(NewPath());
        var a = Message("A", body: "first");
        var b = Message("A", body: "second");
        store.Apply(new[] { a, b }, Holding(a, b));

        Assert.Equal(2, store.Entries.Count);
        Assert.Equal(a.Key, Again(a).Key);
        Assert.NotEqual(a.Key, b.Key);
    }

    [Fact]
    public void Apps_the_user_stopped_are_not_recorded()
    {
        var settings = new Settings();
        settings.MutedApps["APP.ONE"] = "One";   // app ids match whatever their case
        var store = Open(NewPath(), settings);
        var a = Message("A", app: "app.one");
        var b = Message("B", app: "app.two");
        store.Apply(new[] { a, b }, Holding(a, b));

        Assert.Equal(new[] { "B" }, Titles(store));
    }

    [Fact]
    public void Old_messages_and_those_over_the_limit_are_dropped()
    {
        var store = Open(NewPath(), new Settings { RetentionDays = 1, MaxEntries = 2 });
        var old = Message("old", minutesAgo: 60 * 48);
        var m1 = Message("1", minutesAgo: 3);
        var m2 = Message("2", minutesAgo: 2);
        var m3 = Message("3", minutesAgo: 1);
        store.Apply(new[] { old, m1, m2, m3 }, Holding(old, m1, m2, m3));

        Assert.Equal(new[] { "3", "2" }, Titles(store));
    }

    // ---- deleting

    [Fact]
    public void A_deleted_message_does_not_come_back_while_Windows_still_holds_it()
    {
        var store = Open(NewPath());
        var a = Message("A");
        store.Apply(new[] { a }, Holding(a));
        store.Remove(a);
        store.Apply(new[] { Again(a) }, Holding(a));

        Assert.Empty(store.Entries);
    }

    [Fact]
    public void A_deleted_message_does_not_come_back_after_a_restart_either()
    {
        string path = NewPath();
        var store = Open(path);
        var a = Message("A");
        store.Apply(new[] { a }, Holding(a));
        store.Remove(a);
        store.Flush();

        // After a restart the program has forgotten what it saw, so Windows reports the notification as new.
        var reopened = Open(path);
        reopened.Apply(new[] { Again(a) }, Holding(a));

        Assert.Empty(reopened.Entries);
    }

    [Fact]
    public void Deleting_before_the_first_check_with_Windows_is_remembered_too()
    {
        string path = NewPath();
        var store = Open(path);
        var a = Message("A");
        store.Apply(new[] { a }, Holding(a));
        store.Flush();

        var reopened = Open(path);
        reopened.Clear();                              // nothing is known yet about what Windows holds
        reopened.Apply(new[] { Again(a) }, Holding(a));

        Assert.Empty(reopened.Entries);
    }

    [Fact]
    public void Delete_all_from_one_app_leaves_the_others()
    {
        var store = Open(NewPath());
        var a = Message("A", app: "App.One");
        var b = Message("B", app: "app.two");
        var c = Message("C", minutesAgo: 3, app: "app.one");
        store.Apply(new[] { a, b, c }, Holding(a, b, c));
        store.RemoveApp("APP.ONE");

        Assert.Equal(new[] { "B" }, Titles(store));
    }

    // ---- surviving a damaged or busy file

    [Fact]
    public void Falls_back_to_the_previous_save_when_the_latest_is_damaged()
    {
        string path = NewPath();
        var store = Open(path);
        var a = Message("A", minutesAgo: 2);
        store.Apply(new[] { a }, Holding(a));
        store.Flush();                                                   // first save
        var b = Message("B", minutesAgo: 1);
        store.Apply(new[] { b }, Holding(a, b));
        store.Flush();                                                   // second save; the first is now the backup
        File.WriteAllBytes(path, new byte[new FileInfo(path).Length]);   // what a power cut can leave: the right size, all zeros

        var reopened = Open(path);

        Assert.Equal(new[] { "A" }, Titles(reopened));
        Assert.True(reopened.CanSave);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.bad"));   // the damaged file is kept, not thrown away

        // And saving works again from there.
        var c = Message("C", minutesAgo: 0);
        reopened.Apply(new[] { c }, Holding(a, c));
        reopened.Flush();
        Assert.Equal(new[] { "C", "A" }, Titles(Open(path)));
    }

    [Fact]
    public void Starts_empty_when_the_file_is_damaged_and_there_is_no_earlier_save()
    {
        string path = NewPath();
        var store = Open(path);
        var a = Message("A");
        store.Apply(new[] { a }, Holding(a));
        store.Flush();
        File.WriteAllText(path, "this is not an encrypted history");

        var reopened = Open(path);

        Assert.Empty(reopened.Entries);
        Assert.True(reopened.CanSave);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.bad"));

        var b = Message("B", minutesAgo: 0);
        reopened.Apply(new[] { b }, Holding(b));
        reopened.Flush();
        Assert.Equal(new[] { "B" }, Titles(Open(path)));
    }

    [Fact]
    public void Never_writes_over_a_file_it_could_not_read()
    {
        string path = NewPath();
        var store = Open(path);
        var a = Message("A");
        store.Apply(new[] { a }, Holding(a));
        store.Flush();
        byte[] before = File.ReadAllBytes(path);

        HistoryStore reopened;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))   // another program has it open and keeps it
        {
            reopened = Open(path);
        }

        Assert.False(reopened.CanSave);
        var b = Message("B", minutesAgo: 0);
        reopened.Apply(new[] { b }, Holding(b));
        reopened.Flush();
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(new[] { "A" }, Titles(Open(path)));   // the next start finds everything as it was
    }

    [Fact]
    public void Waits_for_a_file_that_is_only_busy_for_a_moment()
    {
        string path = NewPath();
        var store = Open(path);
        var a = Message("A");
        store.Apply(new[] { a }, Holding(a));
        store.Flush();

        var busy = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var release = new Thread(() =>
        {
            Thread.Sleep(400);
            busy.Dispose();
        });
        release.Start();
        var reopened = Open(path);
        release.Join();

        Assert.Equal(new[] { "A" }, Titles(reopened));
        Assert.True(reopened.CanSave);
    }
}
