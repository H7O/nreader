using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace NReader;

/// <summary>A day heading in the list ("Today", "Yesterday", ...).</summary>
public sealed class DateHeaderRow(string text)
{
    public string Text { get; } = text;
    public bool IsHeader => true;
}

/// <summary>One notification in the list, with its text prepared for display.</summary>
public sealed class EntryRow(NotificationEntry entry, AppVisual app)
{
    public NotificationEntry Entry { get; } = entry;
    public AppVisual App { get; } = app;
    public bool IsHeader => false;

    private bool IsBlank => Entry.Title.Length == 0 && Entry.Body.Length == 0;

    public string Title => IsBlank ? "(no text)" : Entry.Title;
    public string Body => Entry.Body;

    public Visibility TitleVisibility => Title.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BodyVisibility => Body.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NewVisibility => Entry.IsNew ? Visibility.Visible : Visibility.Collapsed;

    public string TimeText => Entry.Time.LocalDateTime.ToString("t", CultureInfo.CurrentCulture);
    public string FullTime => Entry.Time.LocalDateTime.ToString("F", CultureInfo.CurrentCulture);

    public FlowDirection TitleFlow => TextDirection.Of(Title);
    public FlowDirection BodyFlow => TextDirection.Of(Body);
}

/// <summary>One filter chip above the list. A null app id is the "All" chip.</summary>
public sealed class AppChip(string? appId, string label, AppVisual? app, bool isSelected, int newCount)
{
    public string? AppId { get; } = appId;
    public string Label { get; } = label;
    public AppVisual? App { get; } = app;
    public bool IsSelected { get; } = isSelected;
    public string NewText { get; } = newCount > 0 ? newCount.ToString(CultureInfo.CurrentCulture) : "";
}

/// <summary>
/// Decides whether a piece of text should be laid out right-to-left, by looking at its first
/// real letter. Without this, Arabic and Hebrew messages come out with the punctuation on the wrong side.
/// </summary>
internal static class TextDirection
{
    public static FlowDirection Of(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            // Characters outside the basic range (some scripts, all emoji) take two chars.
            int c = text[i];
            bool pair = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
            if (pair) c = char.ConvertToUtf32(text[i], text[i + 1]);

            if (IsRightToLeft(c)) return FlowDirection.RightToLeft;
            if (pair ? char.IsLetter(text, i) : char.IsLetter(text[i])) return FlowDirection.LeftToRight;
            if (pair) i++;
        }
        return FlowDirection.LeftToRight;
    }

    private static bool IsRightToLeft(int c) =>
        c is (>= 0x0590 and <= 0x08FF)      // Hebrew, Arabic, Syriac, Thaana, ...
          or (>= 0xFB1D and <= 0xFDFF)      // Hebrew and Arabic presentation forms
          or (>= 0xFE70 and <= 0xFEFF)
          or (>= 0x10800 and <= 0x10FFF)
          or (>= 0x1E800 and <= 0x1EFFF);
}

public partial class FlyoutWindow : Window
{
    private const double EdgeGap = 12;
    private const double MaxFlyoutHeight = 680;

    private readonly App _app;
    private ScrollViewer? _scroller;
    private string? _appFilter;
    private DateTime _hiddenAtUtc = DateTime.MinValue;
    private bool _captureMode;

    private readonly DispatcherTimer _focusWatch = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private IntPtr _foregroundAtShow;

    public FlyoutWindow(App app)
    {
        _app = app;
        InitializeComponent();
        _app.Store.Changed += OnStoreChanged;
        Theme.Changed += ApplyWindowTheme;
        _focusWatch.Tick += (_, _) => WatchFocus();
    }

    // ---- window plumbing ----

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;

        // A tool window stays out of Alt+Tab.
        Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE) | Native.WS_EX_TOOLWINDOW);

        // Windows 11 rounds the corners and adds the shadow. Windows 10 ignores this and keeps square corners.
        int round = Native.DWMWCP_ROUND;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));

        ApplyWindowTheme();
        ApplyTextMode();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ApplyTextMode();
    }

    private void ApplyWindowTheme()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = Theme.IsDark ? 1 : 0;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
    }

    /// <summary>Small text is sharper snapped to whole pixels on a normal screen, and better left alone on a dense one.</summary>
    private void ApplyTextMode()
    {
        bool dense = VisualTreeHelper.GetDpi(this).DpiScaleX >= 1.5;
        TextOptions.SetTextFormattingMode(this, dense ? TextFormattingMode.Ideal : TextFormattingMode.Display);
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (!_captureMode) HideFlyout();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Alt+F4 should put the list away, not end the program.
        if (!_app.IsExiting)
        {
            e.Cancel = true;
            HideFlyout();
        }
        base.OnClosing(e);
    }

    // ---- showing and hiding ----

    public void Toggle()
    {
        if (IsVisible)
        {
            HideFlyout();
            return;
        }

        // Clicking the tray icon while the list is open first takes focus away, which hides the list,
        // and then delivers the click. Without this check that click would open it straight back up.
        if ((DateTime.UtcNow - _hiddenAtUtc).TotalMilliseconds > 300) ShowFlyout();
    }

    public void ShowFlyout()
    {
        if (IsVisible)
        {
            Activate();
            return;
        }

        _appFilter = null;
        SearchBox.Text = "";
        Refresh();

        var area = SystemParameters.WorkArea;
        Height = Math.Min(MaxFlyoutHeight, area.Height - 2 * EdgeGap);
        Left = area.Right - Width - EdgeGap;
        Top = area.Bottom - Height - EdgeGap;

        Show();
        Activate();
        SearchBox.Focus();

        // Slide up a little while fading in.
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var time = TimeSpan.FromMilliseconds(140);
        Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, time));
        RootShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, time) { EasingFunction = ease });

        // Normally the list now has keyboard focus, and it closes when it loses it (OnDeactivated).
        // Windows can refuse to hand focus over when the list was opened by something other than a
        // click on it. Then there is no "lost focus" moment to react to, so watch for the user
        // moving to another window instead.
        _foregroundAtShow = Native.GetForegroundWindow();
        if (_foregroundAtShow != new WindowInteropHelper(this).Handle) _focusWatch.Start();
    }

    private void WatchFocus()
    {
        IntPtr foreground = Native.GetForegroundWindow();
        if (foreground == new WindowInteropHelper(this).Handle)
        {
            _focusWatch.Stop();   // it has focus after all, so the normal rule applies from here
            return;
        }
        if (foreground == IntPtr.Zero || foreground == _foregroundAtShow) return;

        Native.GetWindowThreadProcessId(foreground, out uint processId);
        if (processId == Environment.ProcessId) return;   // one of this program's own menus

        HideFlyout();
    }

    public void HideFlyout()
    {
        if (!IsVisible) return;
        _focusWatch.Stop();
        Hide();
        _hiddenAtUtc = DateTime.UtcNow;
        List.ItemsSource = null;
        _app.Store.MarkAllSeen();
        _app.TrimMemorySoon();
    }

    /// <summary>Lays the window out off-screen so it can be rendered to an image. Used by the demo screenshot.</summary>
    internal void ShowForCapture()
    {
        _captureMode = true;
        ShowActivated = false;
        Height = 1500;   // tall enough to show every sample row in one picture
        Left = -20000;
        Top = 0;
        Refresh();
        Show();
    }

    // ---- building the list ----

    private void Refresh()
    {
        RebuildChips();
        RebuildRows(keepPosition: false);
        UpdateBadge();
    }

    private void OnStoreChanged(StoreChange change)
    {
        if (!IsVisible || change == StoreChange.Seen) return;

        RebuildChips();
        UpdateBadge();

        // Reading further down? Leave the list where it is and offer a way back to the top.
        if (change == StoreChange.Added && _scroller is { VerticalOffset: > 4 })
        {
            NewPill.Visibility = Visibility.Visible;
            return;
        }

        RebuildRows(keepPosition: change == StoreChange.Removed);
    }

    private void UpdateBadge()
    {
        int count = _app.Store.NewCount;
        NewBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NewBadgeText.Text = $"{count} new";
    }

    private void RebuildChips()
    {
        // Entries are newest first, so the groups come out with the most recently active app first.
        var apps = _app.Store.Entries
            .GroupBy(e => e.AppId, StringComparer.OrdinalIgnoreCase)
            .Select(g => new { AppId = g.Key, Name = g.First().AppName, New = g.Count(e => e.IsNew) })
            .ToList();

        if (_appFilter != null && !apps.Any(a => SameApp(a.AppId, _appFilter))) _appFilter = null;

        var chips = new List<AppChip> { new(null, "All", null, _appFilter == null, 0) };
        foreach (var a in apps)
        {
            var visual = _app.Apps.Get(a.AppId, a.Name);
            chips.Add(new AppChip(a.AppId, visual.Name, visual, SameApp(a.AppId, _appFilter), a.New));
        }

        Chips.ItemsSource = chips;
        ChipScroller.Visibility = apps.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RebuildRows(bool keepPosition)
    {
        if (_scroller == null)
        {
            List.ApplyTemplate();
            _scroller = List.Template.FindName("Scroller", List) as ScrollViewer;
        }

        double offset = keepPosition && _scroller != null ? _scroller.VerticalOffset : 0;
        int selected = keepPosition ? List.SelectedIndex : -1;
        bool listHadFocus = List.IsKeyboardFocusWithin;

        string[] terms = SearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var rows = new List<object>();
        DateTime today = DateTime.Today;
        DateTime? day = null;

        foreach (var entry in _app.Store.Entries)
        {
            if (_appFilter != null && !SameApp(entry.AppId, _appFilter)) continue;
            if (!Matches(entry, terms)) continue;

            DateTime local = entry.Time.LocalDateTime;
            if (day != local.Date)
            {
                day = local.Date;
                rows.Add(new DateHeaderRow(DayName(local.Date, today)));
            }
            rows.Add(new EntryRow(entry, _app.Apps.Get(entry.AppId, entry.AppName)));
        }

        List.ItemsSource = rows;
        NewPill.Visibility = Visibility.Collapsed;

        bool filtered = terms.Length > 0 || _appFilter != null;
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = filtered ? "No matches" : "Nothing here yet";
        EmptyText.Text = filtered
            ? "No saved notification matches what you are looking for."
            : "Notifications are saved here as they arrive, so you can read them after they disappear.";

        if (_scroller != null)
        {
            if (keepPosition)
            {
                // Lay the new rows out first, so the old position means something again.
                List.UpdateLayout();
                _scroller.ScrollToVerticalOffset(offset);
            }
            else
            {
                _scroller.ScrollToTop();
            }
        }

        // After a delete, move the selection to the neighbour so Delete can be pressed again.
        if (selected >= 0 && rows.Count > 0)
        {
            int index = Math.Min(selected, rows.Count - 1);
            if (rows[index] is not EntryRow) index = index + 1 < rows.Count ? index + 1 : index - 1;
            if (index >= 0 && rows[index] is EntryRow)
            {
                List.SelectedIndex = index;
                if (listHadFocus)
                {
                    List.UpdateLayout();
                    (List.ItemContainerGenerator.ContainerFromIndex(index) as ListBoxItem)?.Focus();
                }
            }
        }
    }

    private static bool SameApp(string a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Every word typed has to appear somewhere in the app name, the title or the text.</summary>
    private static bool Matches(NotificationEntry entry, string[] terms)
    {
        foreach (string term in terms)
        {
            if (!entry.Title.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                !entry.Body.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                !entry.AppName.Contains(term, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static string DayName(DateTime day, DateTime today)
    {
        if (day == today) return "Today";
        if (day == today.AddDays(-1)) return "Yesterday";
        return day.ToString(day.Year == today.Year ? "dddd, d MMMM" : "dddd, d MMMM yyyy", CultureInfo.CurrentCulture);
    }

    // ---- banner for when Windows refuses access ----

    public void SetWatcherState(WatcherState state)
    {
        switch (state)
        {
            case WatcherState.Denied:
                BannerText.Text = "Windows is not letting NReader read notifications, so nothing is being saved. " +
                                  "Turn on notification access for desktop apps and it will start by itself.";
                BannerButton.Visibility = Visibility.Visible;
                Banner.Visibility = Visibility.Visible;
                break;
            case WatcherState.Failed:
                BannerText.Text = "NReader could not read notifications from Windows just now. It keeps trying. " +
                                  "The reason is written to nreader.log in %LOCALAPPDATA%\\NReader.";
                BannerButton.Visibility = Visibility.Collapsed;
                Banner.Visibility = Visibility.Visible;
                break;
            default:
                Banner.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private void OpenPrivacy_Click(object sender, RoutedEventArgs e) => _app.OpenUri("ms-settings:privacy-notifications");

    // ---- header, search and chips ----

    private void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = _app.BuildMenu(forTray: false);
        menu.PlacementTarget = MoreButton;
        menu.Placement = PlacementMode.Bottom;
        menu.HorizontalOffset = -10;
        menu.VerticalOffset = -6;
        menu.IsOpen = true;
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        ClearSearch.Visibility = SearchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (IsVisible) RebuildRows(keepPosition: false);
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        SearchBox.Focus();
    }

    private void Chip_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not AppChip chip) return;
        _appFilter = chip.AppId;
        RebuildRows(keepPosition: false);
    }

    private void Chips_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        ChipScroller.ScrollToHorizontalOffset(ChipScroller.HorizontalOffset - e.Delta);
        e.Handled = true;
    }

    private void NewPill_Click(object sender, RoutedEventArgs e) => RebuildRows(keepPosition: false);

    // ---- acting on one notification ----

    private EntryRow? RowAt(object source) =>
        source is DependencyObject element && ItemsControl.ContainerFromElement(List, element) is ListBoxItem item
            ? item.DataContext as EntryRow
            : null;

    private void List_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && RowAt(e.OriginalSource) is { } row)
            _app.LaunchApp(row.Entry.AppId);
    }

    private void List_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (RowAt(e.OriginalSource) is not { } row) return;
        List.SelectedItem = row;

        string name = row.App.Name.Length > 28 ? row.App.Name[..27] + "…" : row.App.Name;
        var open = App.NewMenuItem($"Open {name}", () => _app.LaunchApp(row.Entry.AppId));
        open.IsEnabled = row.App.CanLaunch;

        var menu = new ContextMenu { PlacementTarget = List, Placement = PlacementMode.MousePoint };
        menu.Items.Add(App.NewMenuItem("Copy text", () => Copy(row)));
        menu.Items.Add(open);
        menu.Items.Add(new Separator());
        menu.Items.Add(App.NewMenuItem("Delete", () => _app.Store.Remove(row.Entry)));
        menu.Items.Add(App.NewMenuItem($"Delete all from {name}", () => _app.Store.RemoveApp(row.Entry.AppId)));
        menu.Items.Add(App.NewMenuItem($"Stop saving {name}", () => _app.MuteApp(row.Entry.AppId, row.App.Name)));
        menu.IsOpen = true;
        e.Handled = true;
    }

    private static void Copy(EntryRow row)
    {
        string text = string.Join("\n", new[] { row.Entry.Title, row.Entry.Body }.Where(part => part.Length > 0));
        try
        {
            Clipboard.SetDataObject(text, copy: true);
        }
        catch (Exception ex)
        {
            // Another program can be holding the clipboard for a moment.
            Log.Error("Could not copy to the clipboard", ex);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool inSearch = SearchBox.IsKeyboardFocusWithin;
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

        if (e.Key == Key.Escape)
        {
            if (SearchBox.Text.Length > 0) SearchBox.Text = "";
            else HideFlyout();
            e.Handled = true;
        }
        else if (e.Key == Key.F && ctrl)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Down && inSearch)
        {
            // Step from the search field into the list.
            var rows = List.ItemsSource as List<object>;
            int first = rows?.FindIndex(row => row is EntryRow) ?? -1;
            if (first >= 0)
            {
                List.SelectedIndex = first;
                List.UpdateLayout();
                (List.ItemContainerGenerator.ContainerFromIndex(first) as ListBoxItem)?.Focus();
            }
            e.Handled = true;
        }
        else if (List.SelectedItem is EntryRow selected && List.IsKeyboardFocusWithin)
        {
            // Only while the list itself has the keyboard, so Delete typed elsewhere never removes a message.
            if (e.Key == Key.Delete)
            {
                _app.Store.Remove(selected.Entry);
                e.Handled = true;
            }
            else if (e.Key == Key.C && ctrl)
            {
                Copy(selected);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                _app.LaunchApp(selected.Entry.AppId);
                e.Handled = true;
            }
        }
    }
}
