using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using WinForms = System.Windows.Forms;

namespace NReader;

/// <summary>
/// The icon next to the clock. It is drawn at run time so it can match the taskbar colour
/// and show a dot when there is something unread.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const string MessageGlyph = "\uE8BD";
    private static readonly Color BadgeColor = Color.FromArgb(0xFF, 0x5F, 0x4A);

    private readonly WinForms.NotifyIcon _icon = new();
    private IntPtr _iconHandle;

    public TrayIcon()
    {
        _icon.MouseDown += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left) LeftDown?.Invoke();
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left) LeftClick?.Invoke();
            else if (e.Button == WinForms.MouseButtons.Right) RightClick?.Invoke();
        };
    }

    /// <summary>The left button went down on the icon. The click itself follows when it is let go.</summary>
    public event Action? LeftDown;

    public event Action? LeftClick;

    public event Action? RightClick;

    public void Update(int newCount)
    {
        int size = (int)Math.Round(16 * Native.PrimaryDpi() / 96.0);
        using var bitmap = Render(size, newCount > 0, Theme.TaskbarIsLight);

        IntPtr handle = bitmap.GetHicon();
        var previous = _icon.Icon;
        _icon.Icon = Icon.FromHandle(handle);
        _icon.Text = newCount switch
        {
            0 => "NReader - nothing new",
            1 => "NReader - 1 new notification",
            _ => $"NReader - {newCount} new notifications",
        };
        _icon.Visible = true;

        // Icon.FromHandle does not take ownership, so the old handle has to be freed by hand.
        previous?.Dispose();
        if (_iconHandle != IntPtr.Zero) Native.DestroyIcon(_iconHandle);
        _iconHandle = handle;
    }

    internal static Bitmap Render(int size, bool badge, bool lightTaskbar)
    {
        var ink = lightTaskbar ? Color.FromArgb(0x1B, 0x1B, 0x1B) : Color.White;

        // The glyph's one-pixel strokes land either on whole pixels or between two of them, and
        // which one depends on the icon size. Draw it both ways and keep the sharper result.
        var bitmap = DrawGlyph(size, ink, PixelOffsetMode.Default);
        var shifted = DrawGlyph(size, ink, PixelOffsetMode.HighQuality);
        if (Sharpness(shifted) > Sharpness(bitmap)) (bitmap, shifted) = (shifted, bitmap);
        shifted.Dispose();

        if (badge)
        {
            using var g = Graphics.FromImage(bitmap);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            float diameter = MathF.Round(size * 0.44f);
            var dot = new RectangleF(size - diameter, 0, diameter, diameter);

            // Clear a ring around the dot first, so it does not merge with the glyph behind it.
            g.CompositingMode = CompositingMode.SourceCopy;
            using (var nothing = new SolidBrush(Color.Transparent))
                g.FillEllipse(nothing, RectangleF.Inflate(dot, 1, 1));
            g.CompositingMode = CompositingMode.SourceOver;

            using var fill = new SolidBrush(BadgeColor);
            g.FillEllipse(fill, dot);
        }

        return bitmap;
    }

    private static Bitmap DrawGlyph(int size, Color ink, PixelOffsetMode offset)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = offset;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.Clear(Color.Transparent);

        using var font = IconFont(size);
        using var brush = new SolidBrush(ink);
        using var format = new StringFormat(StringFormat.GenericTypographic)
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
        };
        // Drawn around a point, not into a box: at some sizes the glyph is a hair wider than the
        // icon, and GDI+ then drops it completely instead of clipping it.
        g.DrawString(MessageGlyph, font, brush, new PointF(size / 2f, size / 2f), format);
        return bitmap;
    }

    /// <summary>Higher when the same ink sits in fewer, more solid pixels.</summary>
    private static long Sharpness(Bitmap bitmap)
    {
        long sum = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                int alpha = bitmap.GetPixel(x, y).A;
                sum += alpha * alpha;
            }
        }
        return sum;
    }

    /// <summary>Windows 11 has "Segoe Fluent Icons". Windows 10 has the older set with the same glyph codes.</summary>
    private static Font IconFont(int pixels)
    {
        var font = new Font("Segoe Fluent Icons", pixels, FontStyle.Regular, GraphicsUnit.Pixel);
        if (font.Name == "Segoe Fluent Icons") return font;
        font.Dispose();
        return new Font("Segoe MDL2 Assets", pixels, FontStyle.Regular, GraphicsUnit.Pixel);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        if (_iconHandle != IntPtr.Zero)
        {
            Native.DestroyIcon(_iconHandle);
            _iconHandle = IntPtr.Zero;
        }
    }
}
