using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace NReader;

/// <summary>
/// Looks an app up in the same list the Start menu uses ("shell:AppsFolder"), by the id
/// Windows attaches to its notifications. That gives the app's name and icon, and a way to open it.
/// </summary>
internal static class ShellApps
{
    private const int IconOnly = 0x4;          // SIIGBF_ICONONLY
    private static Guid _shellItemId = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    public static string PathFor(string appId) => @"shell:AppsFolder\" + appId;

    private static Native.IShellItem? Find(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return null;
        int hr = Native.SHCreateItemFromParsingName(PathFor(appId), IntPtr.Zero, ref _shellItemId, out var item);
        return hr == 0 ? item : null;
    }

    public static string? TryGetName(string appId)
    {
        try
        {
            var item = Find(appId);
            if (item == null) return null;
            try
            {
                if (item.GetDisplayName(0, out IntPtr text) != 0 || text == IntPtr.Zero) return null;
                try { return Marshal.PtrToStringUni(text); }
                finally { Marshal.FreeCoTaskMem(text); }
            }
            finally { Marshal.ReleaseComObject(item); }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Returns whether the app is known to the shell, and its icon if it has one.</summary>
    public static bool TryGetIcon(string appId, int pixels, out BitmapSource? icon)
    {
        icon = null;
        try
        {
            var item = Find(appId);
            if (item == null) return false;
            try
            {
                var factory = (Native.IShellItemImageFactory)item;
                var size = new Native.SIZE { cx = pixels, cy = pixels };
                if (factory.GetImage(size, IconOnly, out IntPtr bitmap) == 0 && bitmap != IntPtr.Zero)
                {
                    try { icon = ToBitmapSource(bitmap); }
                    finally { Native.DeleteObject(bitmap); }
                }
                return true;
            }
            finally { Marshal.ReleaseComObject(item); }
        }
        catch (Exception ex)
        {
            Log.Error($"Could not load the icon for {appId}", ex);
            return false;
        }
    }

    /// <summary>
    /// Copies the pixels out by hand. WPF's own converter treats the transparency as the wrong kind
    /// and leaves a dark fringe around icons.
    /// </summary>
    private static BitmapSource? ToBitmapSource(IntPtr bitmap)
    {
        if (Native.GetObject(bitmap, Marshal.SizeOf<Native.BITMAP>(), out var info) == 0) return null;
        int width = info.bmWidth, height = Math.Abs(info.bmHeight);
        if (width <= 0 || height <= 0) return null;

        var header = new Native.BITMAPINFO
        {
            biSize = 40,
            biWidth = width,
            biHeight = -height,      // negative asks for rows from the top down
            biPlanes = 1,
            biBitCount = 32,
        };
        var pixels = new byte[width * height * 4];
        IntPtr screen = Native.GetDC(IntPtr.Zero);
        try
        {
            if (Native.GetDIBits(screen, bitmap, 0, (uint)height, pixels, ref header, 0) == 0) return null;
        }
        finally { Native.ReleaseDC(IntPtr.Zero, screen); }

        // Old icons carry no transparency at all, which reads here as fully see-through. Make those solid.
        bool anyAlpha = false;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 0) { anyAlpha = true; break; }
        }
        if (!anyAlpha)
        {
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        }

        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, pixels, width * 4);
        source.Freeze();
        return source;
    }
}

/// <summary>How one app is drawn in the list: its name, and its icon once that has been loaded.</summary>
public sealed class AppVisual : INotifyPropertyChanged
{
    private static readonly Color[] AvatarColors =
    {
        Color.FromRgb(0x4F, 0x6B, 0xED), Color.FromRgb(0x0F, 0x8A, 0x6C), Color.FromRgb(0xC2, 0x57, 0x0C),
        Color.FromRgb(0xB1, 0x46, 0xC2), Color.FromRgb(0xC5, 0x3B, 0x5B), Color.FromRgb(0x2B, 0x7C, 0xB8),
        Color.FromRgb(0x6B, 0x7A, 0x1F), Color.FromRgb(0x7A, 0x5A, 0xD6),
    };

    internal AppVisual(string appId, string name)
    {
        AppId = appId;
        Name = string.IsNullOrWhiteSpace(name) ? "Unknown app" : name;

        // The same app always gets the same colour.
        uint hash = 2166136261;
        foreach (char c in appId.ToUpperInvariant()) hash = (hash ^ c) * 16777619;
        var brush = new SolidColorBrush(AvatarColors[hash % (uint)AvatarColors.Length]);
        brush.Freeze();
        AvatarBrush = brush;
    }

    public string AppId { get; }

    public string Name { get; }

    /// <summary>The letter shown in place of an icon when the app has none.</summary>
    public string Initial
    {
        get
        {
            string first = StringInfo.GetNextTextElement(Name.TrimStart());
            return first.ToUpper(CultureInfo.CurrentCulture);
        }
    }

    public Brush AvatarBrush { get; }

    public ImageSource? Icon { get; private set; }

    /// <summary>True when Windows knows the app well enough to open it from here.</summary>
    public bool CanLaunch { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetResolved(bool known, ImageSource? icon)
    {
        CanLaunch = known;
        Icon = icon;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanLaunch)));
    }
}

/// <summary>
/// Hands out one <see cref="AppVisual"/> per app and loads the icons in the background,
/// so opening the list never waits on the shell.
/// </summary>
public sealed class AppDirectory
{
    private const int IconPixels = 64;

    private readonly Dispatcher _ui;
    private readonly Dictionary<string, AppVisual> _apps = new(StringComparer.OrdinalIgnoreCase);
    private readonly BlockingCollection<AppVisual> _queue = new();

    public AppDirectory(Dispatcher ui)
    {
        _ui = ui;
        var worker = new Thread(LoadIcons) { IsBackground = true, Name = "App icons" };
        worker.SetApartmentState(ApartmentState.STA);   // the shell expects this kind of thread
        worker.Start();
    }

    /// <summary>Call from the UI thread.</summary>
    public AppVisual Get(string appId, string name)
    {
        if (!_apps.TryGetValue(appId, out var visual))
        {
            visual = new AppVisual(appId, name);
            _apps[appId] = visual;
            if (appId.Length > 0) _queue.Add(visual);
        }
        return visual;
    }

    private void LoadIcons()
    {
        foreach (var visual in _queue.GetConsumingEnumerable())
        {
            bool known = ShellApps.TryGetIcon(visual.AppId, IconPixels, out var icon);
            if (known) _ui.InvokeAsync(() => visual.SetResolved(true, icon));
        }
    }
}
