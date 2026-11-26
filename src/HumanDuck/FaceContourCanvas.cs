using System.Drawing.Drawing2D;
using System.Numerics;

namespace HumanDuck;

internal sealed class ContourCanvas : Control
{
    private sealed record Drag(ContourDraft.Curve Curve, int Index, Vector2 Start, Vector2 Offset,
        ContourDraft.Snapshot Before);

    private readonly Bitmap source;
    private Drag? drag;
    private Vector2? panStart;
    private Vector2 pan;
    private float zoom = 1;
    private Color curveColor = Color.Lime, pointColor = Color.Yellow;
    private float pointSize = 4;
    internal ContourDraft Draft { get; }
    internal ContourDraft.Curve? Selected { get; private set; }
    internal event Action? Edited;

    internal ContourCanvas(FaceTrackingArchive archive)
    {
        Draft = archive.CreateDraft();
        source = archive.OpenPicture();
        curveColor = Rgb(archive.Style.CurveRgb);
        pointColor = Rgb(archive.Style.PointRgb);
        pointSize = archive.Style.PointSize;
        Name = "faceContourCanvas";
        BackColor = StudioStyle.Surface;
        TabStop = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
    }

    private static Color Rgb(int value) => Color.FromArgb(unchecked((int)0xff000000) | value);
    internal Color CurveColor { get => curveColor; set { curveColor = value; Changed(); } }
    internal Color PointColor { get => pointColor; set { pointColor = value; Changed(); } }
    internal int PointSize { get => (int)pointSize; set { pointSize = Math.Clamp(value, 2, 18); Changed(); } }
    internal FaceTrackingStyle Style => new(curveColor.ToArgb() & 0xffffff, pointColor.ToArgb() & 0xffffff, PointSize);

    private float ImageScale => MathF.Max(.01f, MathF.Min(Width / (float)source.Width, Height / (float)source.Height)) * zoom;
    private Vector2 Origin => new Vector2(Width - source.Width * ImageScale, Height - source.Height * ImageScale) * .5f + pan;
    private Vector2 ToCanvas(Vector2 pixel) => Origin + pixel * ImageScale;
    private Vector2 ToImage(Vector2 point) => (point - Origin) / ImageScale;
    private static Vector2 Position(Point point) => new(point.X, point.Y);
    private static PointF Screen(Vector2 point) => new(point.X, point.Y);
    internal Point PointOnCanvas(ContourDraft.Curve curve, float at) =>
        Point.Round(Screen(ToCanvas(curve.At(at, Draft.SharedOffsets))));

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var graphics = e.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        var origin = Origin;
        graphics.DrawImage(source, new RectangleF(origin.X, origin.Y, source.Width * ImageScale, source.Height * ImageScale));
        using var curve = new Pen(curveColor, 1.2f);
        using var highlighted = new Pen(curveColor, 2.1f);
        using var point = new SolidBrush(pointColor);
        using var pointOutline = new Pen(Color.FromArgb(180, 12, 17, 24), 1.1f);
        foreach (var contour in Draft.Curves.Where(contour => contour.Visible))
        {
            var samples = contour.Sampling();
            var polyline = samples.Select(at => Screen(ToCanvas(contour.At(at, Draft.SharedOffsets)))).ToArray();
            graphics.DrawLines(contour == Selected ? highlighted : curve, polyline);
            foreach (var knot in contour.Knots)
            {
                Vector2 p = ToCanvas(contour.At(knot.At, Draft.SharedOffsets));
                float size = contour == Selected ? pointSize + 1 : pointSize;
                graphics.FillEllipse(point, p.X - size / 2, p.Y - size / 2, size, size);
                graphics.DrawEllipse(pointOutline, p.X - size / 2, p.Y - size / 2, size, size);
            }
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button == MouseButtons.Middle)
        {
            panStart = Position(e.Location);
            Capture = true;
        }
        if (e.Button == MouseButtons.Left)
        {
            if (BeginPointer(e.Location, ModifierKeys))
                Capture = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (panStart is { } previous)
        {
            var current = Position(e.Location);
            pan += current - previous;
            panStart = current;
            Invalidate();
        }
        MovePointer(e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left)
            EndPointer();
        if (e.Button == MouseButtons.Middle)
            panStart = null;
        if (drag is null && panStart is null)
            Capture = false;
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (Capture)
            return;
        CancelPointer();
        panStart = null;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        ZoomAt(e.Location, e.Delta);
    }

    protected override bool IsInputKey(Keys keyData) => (keyData & Keys.KeyCode) == Keys.Escape || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        e.Handled = e.KeyData switch
        {
            Keys.Control | Keys.Z => Undo(),
            Keys.Control | Keys.Y => Redo(),
            Keys.Escape => CancelPointer(),
            _ => false
        };
    }

    internal void ZoomAt(Point point, int delta)
    {
        Vector2 cursor = Position(point);
        var sourcePoint = ToImage(cursor);
        zoom = Math.Clamp(zoom * MathF.Pow(1.15f, delta / 120f), .6f, 8);
        pan += cursor - ToCanvas(sourcePoint);
        Invalidate();
    }

    internal void ResetView()
    {
        zoom = 1;
        pan = Vector2.Zero;
        Invalidate();
    }

    internal bool BeginPointer(Point location, Keys modifiers)
    {
        if ((modifiers & Keys.Control) != 0)
        {
            if (NearestCurve(location) is { } segment)
            {
                Selected = segment.Curve;
                if (Draft.AddKnot(segment.Curve, segment.At))
                    Changed();
            }
            return false;
        }
        if (NearestKnot(location) is { } knot)
        {
            Selected = knot.Curve;
            if ((modifiers & Keys.Alt) != 0)
            {
                if (Draft.RemoveKnot(knot.Curve, knot.Index))
                    Changed();
                return false;
            }
            drag = new(knot.Curve, knot.Index, ToImage(Position(location)),
                knot.Curve.Offset(knot.Index, Draft.SharedOffsets), Draft.Capture());
            Invalidate();
            return true;
        }

        Selected = NearestCurve(location)?.Curve;
        Invalidate();
        return false;
    }

    internal void MovePointer(Point location)
    {
        if (drag is not { } edit)
            return;
        Vector2 offset = edit.Offset + ToImage(Position(location)) - edit.Start;
        Vector2 initial = edit.Curve.Source(edit.Curve.Knots[edit.Index].At);
        Vector2 bounded = Vector2.Clamp(initial + offset, Vector2.Zero, new(source.Width - 1, source.Height - 1));
        Draft.SetKnot(edit.Curve, edit.Index, bounded - initial);
        Invalidate();
    }

    internal void EndPointer()
    {
        if (drag is not { } edit)
            return;
        drag = null;
        if (Vector2.DistanceSquared(edit.Curve.Offset(edit.Index, Draft.SharedOffsets), edit.Offset) <= 1e-5f)
        {
            Draft.Restore(edit.Before);
            return;
        }
        Draft.Commit(edit.Before);
        Changed();
    }

    internal bool CancelPointer()
    {
        if (drag is not { } edit)
            return false;
        drag = null;
        Draft.Restore(edit.Before);
        Invalidate();
        return true;
    }

    internal void SetCurveVisible(ContourDraft.Curve curve, bool visible)
    {
        if (!Draft.SetVisible(curve, visible))
            return;
        if (!visible && Selected == curve)
            Selected = null;
        Changed();
    }

    internal bool Undo() => MoveHistory(Draft.Undo);
    internal bool Redo() => MoveHistory(Draft.Redo);

    private bool MoveHistory(Func<bool> move)
    {
        CancelPointer();
        bool changed = move();
        if (changed)
            Changed();
        return changed;
    }

    private void Changed()
    {
        Invalidate();
        Edited?.Invoke();
    }

    private (ContourDraft.Curve Curve, int Index)? NearestKnot(Point location)
    {
        (ContourDraft.Curve Curve, int Index)? result = null;
        float best = MathF.Pow(MathF.Max(6, pointSize), 2);
        foreach (var curve in Draft.Curves.Where(curve => curve.Visible).OrderByDescending(curve => curve == Selected))
            for (int i = 0; i < curve.Knots.Count; i++)
            {
                var point = ToCanvas(curve.At(curve.Knots[i].At, Draft.SharedOffsets));
                float distance = Vector2.DistanceSquared(point, Position(location));
                if (distance >= best)
                    continue;
                result = (curve, i);
                best = distance;
            }
        return result;
    }

    private (ContourDraft.Curve Curve, float At)? NearestCurve(Point location)
    {
        (ContourDraft.Curve Curve, float At)? result = null;
        float best = 36;
        Vector2 cursor = Position(location);
        foreach (var curve in Draft.Curves.Where(curve => curve.Visible))
        {
            var samples = curve.Sampling();
            var a = ToCanvas(curve.At(samples[0], Draft.SharedOffsets));
            for (int i = 1; i < samples.Length; i++)
            {
                var b = ToCanvas(curve.At(samples[i], Draft.SharedOffsets));
                Vector2 delta = b - a;
                float fraction = Math.Clamp(Vector2.Dot(cursor - a, delta) / MathF.Max(delta.LengthSquared(), 1e-6f), 0, 1);
                float distance = Vector2.DistanceSquared(a + delta * fraction, cursor);
                if (distance < best)
                {
                    best = distance;
                    result = (curve, samples[i - 1] + (samples[i] - samples[i - 1]) * fraction);
                }
                a = b;
            }
        }
        return result;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            source.Dispose();
        base.Dispose(disposing);
    }
}
