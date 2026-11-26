using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace HumanDuck;

internal sealed class DentalDiagram : Control
{
    internal static readonly string[] MeasureNames =
    ["牙冠长度", "牙弓间距", "上排偏移", "下排偏移", "覆合", "覆盖", "磨耗", "犬牙突出", "牙龈退缩", "牙弓收窄"];

    private const int CanvasWidth = 320, CanvasHeight = 260;
    private const int MarkerRadius = 10, DragTrack = 90;
    private static readonly (PointF Center, bool Horizontal)[] Points =
    [
        (new(230, 115), false), (new(135, 200), true), (new(230, 55), true), (new(200, 210), true),
        (new(280, 90), true), (new(290, 150), true), (new(60, 170), false), (new(135, 100), false),
        (new(85, 100), false), (new(20, 100), true)
    ];

    private readonly ToolTip hints = new();
    private readonly Bitmap? preview = LoadCreatorPreview();
    private int hovered = -1, pressed = -1;
    private Point mouseDown;
    private float dragScale;
    private ToothMeasure selected;

    internal event Action<ToothMeasure>? MeasureSelected;
    internal event Action<ToothMeasure>? DragStarted;
    internal event Action<ToothMeasure, float>? MeasureDragged;
    internal event Action<bool>? DragFinished;

    internal ToothMeasure Selected
    {
        get => selected;
        set { selected = value; Invalidate(); }
    }

    internal DentalDiagram()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        AccessibleName = "牙齿参数操作图";
        BackColor = StudioStyle.Canvas;
    }

    private float LayoutScale => Math.Min(ClientSize.Width / (float)CanvasWidth, ClientSize.Height / (float)CanvasHeight);
    private float LeftEdge => (ClientSize.Width - CanvasWidth * LayoutScale) / 2;
    private float TopEdge => (ClientSize.Height - CanvasHeight * LayoutScale) / 2;

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (LayoutScale <= 0)
            return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TranslateTransform(LeftEdge, TopEdge);
        g.ScaleTransform(LayoutScale, LayoutScale);
        if (preview is not null)
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(preview, new Rectangle(0, 0, CanvasWidth, CanvasHeight));
        }
        else
        {
            // Reframe the local sketch within the same canvas and handle layout.
            var fallback = g.Save();
            g.TranslateTransform(-79, 10);
            g.ScaleTransform(1.42f, 1.4f);
            DrawArch(g, upper: true);
            DrawArch(g, upper: false);
            g.Restore(fallback);
        }
        for (int i = 0; i < Points.Length; i++)
        {
            var (p, horizontal) = Points[i];
            var color = pressed == i || (int)selected == i ? StudioStyle.Accent :
                hovered == i ? StudioStyle.Text : StudioStyle.Muted;
            using var disk = new SolidBrush(Color.FromArgb(230, StudioStyle.Canvas));
            using var line = new Pen(color, 1.5f);
            g.FillEllipse(disk, p.X - MarkerRadius, p.Y - MarkerRadius, MarkerRadius * 2, MarkerRadius * 2);
            g.DrawEllipse(line, p.X - MarkerRadius, p.Y - MarkerRadius, MarkerRadius * 2, MarkerRadius * 2);
            var save = g.Save();
            g.TranslateTransform(p.X, p.Y);
            if (!horizontal)
                g.RotateTransform(90);
            g.DrawLine(line, -4, 0, 4, 0);
            g.DrawLines(line, [new PointF(-2, -2), new(-4, 0), new(-2, 2)]);
            g.DrawLines(line, [new PointF(2, -2), new(4, 0), new(2, 2)]);
            g.Restore(save);
        }
    }

    private static Bitmap? LoadCreatorPreview()
    {
        const int bytes = 81520;
        const string sha256 = "37B1B7216FCE09227971445CB2ABC6DF36E2A9FE3D7010DE700D707B6B3DEAD0";
        try
        {
            using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Assets", "CreatorTeeth", "teeth-preview.png"));
            if (stream.Length != bytes)
                return null;
            var data = new byte[bytes];
            stream.ReadExactly(data);
            if (Convert.ToHexString(SHA256.HashData(data)) != sha256)
                return null;
            using var input = new MemoryStream(data, writable: false);
            using var image = Image.FromStream(input, useEmbeddedColorManagement: false, validateImageData: true);
            return image.Width == 336 && image.Height == 257 ? new Bitmap(image) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or ExternalException)
        {
            return null;
        }
    }

    private static void DrawArch(Graphics g, bool upper)
    {
        float y = upper ? 33 : 105;
        using var gum = new GraphicsPath();
        if (upper)
        {
            gum.AddBezier(78, y + 8, 122, y - 4, 219, y + 6, 248, y + 13);
            gum.AddBezier(248, y + 13, 255, y + 18, 254, y + 33, 248, y + 39);
            gum.AddBezier(248, y + 39, 203, y + 58, 118, y + 41, 78, y + 26);
        }
        else
        {
            gum.AddBezier(78, y - 15, 134, y + 2, 207, y + 10, 249, y - 4);
            gum.AddBezier(249, y - 4, 254, y + 5, 251, y + 25, 245, y + 28);
            gum.AddBezier(245, y + 28, 206, y + 45, 121, y + 29, 82, y + 11);
        }
        gum.CloseFigure();
        using var gingiva = new LinearGradientBrush(new RectangleF(72, y - 18, 187, 64),
            Color.FromArgb(72, 83, 94), Color.FromArgb(36, 43, 51), LinearGradientMode.Vertical);
        g.FillPath(gingiva, gum);
        for (int i = 0; i < 12; i++)
        {
            float t = i / 11f;
            float x = 81 + t * 158;
            float arch = MathF.Sin(t * 2.55f) * 15;
            float width = 8 + (t * 8), height = (upper ? 19 : 17) + t * 5;
            float top = upper ? 54 + arch : 84 + arch;
            using var tooth = new GraphicsPath();
            tooth.AddBezier(x, top + 3, x + 3, top - 1, x + width - 3, top - 1, x + width, top + 2);
            tooth.AddBezier(x + width, top + 2, x + width + 1, top + height, x + 2, top + height + 3, x, top + height - 2);
            tooth.CloseFigure();
            using var enamel = new LinearGradientBrush(new RectangleF(x, top - 1, width + 1, height + 4),
                upper ? Color.FromArgb(117, 129, 139) : Color.FromArgb(201, 211, 216),
                upper ? Color.FromArgb(215, 225, 229) : Color.FromArgb(99, 112, 121), LinearGradientMode.Vertical);
            g.FillPath(enamel, tooth);
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (pressed >= 0)
        {
            ReportDrag(e.Location);
            return;
        }
        int hit = Hit(e.Location);
        if (hovered != hit)
        {
            hovered = hit;
            Cursor = hit < 0 ? Cursors.Default : Points[hit].Horizontal ? Cursors.SizeWE : Cursors.SizeNS;
            hints.SetToolTip(this, hit < 0 ? "" : MeasureNames[hit]);
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        int hit = Hit(e.Location);
        if (e.Button != MouseButtons.Left || hit < 0)
            return;
        pressed = hit;
        mouseDown = e.Location;
        dragScale = LayoutScale;
        Capture = true;
        if (!Capture)
        {
            pressed = -1;
            return;
        }
        MeasureSelected?.Invoke((ToothMeasure)hit);
        DragStarted?.Invoke((ToothMeasure)hit);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (pressed < 0 || e.Button != MouseButtons.Left)
            return;
        ReportDrag(e.Location);
        FinishDrag(commit: true);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture)
            FinishDrag(commit: false);
    }

    internal bool CancelDrag() => FinishDrag(commit: false);

    private void ReportDrag(Point location)
    {
        int distance = Points[pressed].Horizontal ? location.X - mouseDown.X : mouseDown.Y - location.Y;
        float delta = Math.Abs(distance) < 2 ? 0 : distance / dragScale / DragTrack;
        MeasureDragged?.Invoke((ToothMeasure)pressed, delta);
    }

    private bool FinishDrag(bool commit)
    {
        if (pressed < 0)
            return false;
        pressed = -1;
        Capture = false;
        DragFinished?.Invoke(commit);
        Invalidate();
        return true;
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hovered = -1;
        Invalidate();
    }

    private int Hit(Point location)
    {
        if (LayoutScale <= 0)
            return -1;
        var p = new PointF((location.X - LeftEdge) / LayoutScale, (location.Y - TopEdge) / LayoutScale);
        for (int i = 0; i < Points.Length; i++)
        {
            var q = Points[i].Center;
            if ((p.X - q.X) * (p.X - q.X) + (p.Y - q.Y) * (p.Y - q.Y) <= MarkerRadius * MarkerRadius)
                return i;
        }
        return -1;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            hints.Dispose();
            preview?.Dispose();
        }
        base.Dispose(disposing);
    }
}
