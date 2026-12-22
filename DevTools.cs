using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Drawing = System.Drawing;

namespace NReader;

/// <summary>
/// Support for "nreader --demo": made-up notifications to look at the window without showing
/// anyone's real messages, and a way to save what the window looks like as a picture.
/// </summary>
internal static class DevTools
{
    public static List<NotificationEntry> SampleEntries()
    {
        const string Telegram = "Telegram.TelegramDesktop";
        const string WhatsApp = "5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App";
        const string Store = "Microsoft.WindowsStore_8wekyb3d8bbwe!App";
        const string Snip = "Microsoft.ScreenSketch_8wekyb3d8bbwe!App";
        const string Outlook = "Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows";
        const string Phone = "Microsoft.YourPhone_8wekyb3d8bbwe!App";

        var now = DateTimeOffset.Now;
        var yesterday = new DateTimeOffset(now.Date.AddDays(-1), now.Offset);
        var earlier = new DateTimeOffset(now.Date.AddDays(-3), now.Offset);

        NotificationEntry Make(string appId, string app, DateTimeOffset time, string title, string body, bool isNew = false) =>
            new() { AppId = appId, AppName = app, Time = time, Title = title, Body = body, IsNew = isNew };

        return new List<NotificationEntry>
        {
            Make(Telegram, "Telegram Desktop", now.AddMinutes(-2), "Layla Haddad", "Running ten minutes late, save me a seat?", true),
            Make(WhatsApp, "WhatsApp", now.AddMinutes(-9), "Omar", "The flight lands at 6:40. I'll text you when I'm through customs.", true),
            Make(Telegram, "Telegram Desktop", now.AddMinutes(-21), "سارة", "مرحبا، هل ما زلنا على موعدنا غداً الساعة 5؟", true),
            Make(Phone, "Phone Link", now.AddMinutes(-48), "Northbank", "Your verification code is 482 913. Do not share it with anyone."),
            Make(Outlook, "Outlook", now.AddHours(-2), "Priya Nair", "Design review moved to Thursday\nCan everyone make 14:00 instead? The room is booked until 15:00, and I'd like to go through the three open comments on the spec before we sign it off."),
            Make(Telegram, "Telegram Desktop", now.AddHours(-3), "Dev chat", "Marcus: the build is green again 🎉"),
            Make(Store, "Microsoft Store", yesterday.AddHours(18.2), "Updates installed", "3 apps were updated."),
            Make(WhatsApp, "WhatsApp", yesterday.AddHours(15.7), "Nadia", "Did you see the photos from Saturday?"),
            Make(Snip, "Snipping Tool", yesterday.AddHours(11.1), "Screenshot copied to clipboard", "Select here to mark up and share."),
            Make(Telegram, "Telegram Desktop", earlier.AddHours(20.5), "Layla Haddad", "ok, see you there"),
            Make(WhatsApp, "WhatsApp", earlier.AddHours(9.4), "Omar", "Call me when you get a minute."),
        };
    }

    /// <summary>Saves pictures of the window, the menu and the tray icon next to <paramref name="path"/>, then calls <paramref name="done"/>.</summary>
    public static void Capture(App app, FlyoutWindow window, string path, Action done)
    {
        window.ShowForCapture();

        // Give the app icons a moment to load in the background before taking the picture.
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try
            {
                string stem = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetFileNameWithoutExtension(path));
                SaveWindow(window, path);
                SaveMenu(app.BuildMenu(forTray: true), stem + ".menu.png");
                SaveTrayIcons(stem + ".tray.png");
            }
            catch (Exception ex)
            {
                Log.Error("Could not save the screenshot", ex);
            }
            done();
        };
        timer.Start();
    }

    private static void SaveWindow(Window window, string path)
    {
        var size = new Size(window.ActualWidth, window.ActualHeight);
        var backdrop = new DrawingVisual();
        using (var dc = backdrop.RenderOpen())
            dc.DrawRectangle(window.Background, null, new Rect(size));
        Save(path, size, backdrop, (Visual)window.Content);
    }

    private static void SaveMenu(ContextMenu menu, string path)
    {
        // Lay the menu out by hand instead of opening it, so nothing pops up on screen.
        menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        menu.Arrange(new Rect(menu.DesiredSize));
        menu.UpdateLayout();

        var backdrop = new DrawingVisual();
        using (var dc = backdrop.RenderOpen())
            dc.DrawRectangle((Brush)Application.Current.Resources["Bg"], null, new Rect(menu.DesiredSize));
        Save(path, menu.DesiredSize, backdrop, menu);
    }

    private static void Save(string path, Size size, params Visual[] layers)
    {
        const double Scale = 2;   // twice the size, so small details are easy to check
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * Scale), (int)Math.Ceiling(size.Height * Scale),
            96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
        foreach (var layer in layers) bitmap.Render(layer);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    /// <summary>The tray icon in each size and state, enlarged, on a dark and a light taskbar colour.</summary>
    private static void SaveTrayIcons(string path)
    {
        int[] sizes = { 16, 20, 24, 32 };
        const int Zoom = 6, Gap = 12;

        int rowHeight = 32 * Zoom + 2 * Gap;
        int width = Gap + sizes.Sum(s => 2 * (s * Zoom + Gap));
        using var sheet = new Drawing.Bitmap(width, 2 * rowHeight);
        using var g = Drawing.Graphics.FromImage(sheet);
        g.InterpolationMode = Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = Drawing.Drawing2D.PixelOffsetMode.Half;

        for (int row = 0; row < 2; row++)
        {
            bool light = row == 1;
            using var taskbar = new Drawing.SolidBrush(light ? Drawing.Color.FromArgb(0xEE, 0xEE, 0xEE) : Drawing.Color.FromArgb(0x1C, 0x1C, 0x1C));
            g.FillRectangle(taskbar, 0, row * rowHeight, width, rowHeight);

            int x = Gap;
            foreach (int size in sizes)
            {
                foreach (bool badge in new[] { false, true })
                {
                    using var icon = TrayIcon.Render(size, badge, light);
                    g.DrawImage(icon, x, row * rowHeight + Gap, size * Zoom, size * Zoom);
                    x += size * Zoom + Gap;
                }
            }
        }

        sheet.Save(path, Drawing.Imaging.ImageFormat.Png);
    }
}
