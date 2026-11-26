using System.Numerics;

namespace HumanDuck;

internal sealed class MaterialPalettePicker : Control
{
    private readonly Bitmap palette;
    private readonly bool invertY;
    private Vector2? selected;
    private bool dragging;

    internal event Action<Vector2>? Changed;
    internal event Action? GestureStarted;
    internal event Action<bool>? GestureFinished;

    internal MaterialPalettePicker(Func<Vector2, Vector3> sample, string label, bool invertY = false)
    {
        this.invertY = invertY;
        SetStyle(ControlStyles.Selectable, true);
        TabStop = true;
        DoubleBuffered = true;
        ResizeRedraw = true;
        AccessibleName = label;
        Cursor = Cursors.Cross;
        palette = new Bitmap(112, 52);
        SetPalette(sample);
    }

    internal void SetPalette(Func<Vector2, Vector3> sample)
    {
        for (int y = 0; y < palette.Height; y++)
            for (int x = 0; x < palette.Width; x++)
                palette.SetPixel(x, y, SurfaceEditPanel.DisplayColor(sample(new(x / (palette.Width - 1f),
                    Vertical(y / (palette.Height - 1f))))));
        Invalidate();
    }

    internal void SetTone(Vector2? value)
    {
        if (selected == value)
            return;
        selected = value;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.DrawImage(palette, ClientRectangle);
        if (selected is not { } uv)
            return;
        float x = Math.Clamp(uv.X * Width, 6, Math.Max(6, Width - 6));
        float y = Math.Clamp(Vertical(uv.Y) * Height, 6, Math.Max(6, Height - 6));
        using var shadow = new Pen(StudioStyle.Canvas, 3);
        using var ring = new Pen(Color.White, 1.5f);
        e.Graphics.DrawEllipse(shadow, x - 5, y - 5, 10, 10);
        e.Graphics.DrawEllipse(ring, x - 5, y - 5, 10, 10);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left)
            return;
        Focus();
        dragging = Capture = true;
        GestureStarted?.Invoke();
        Pick(e.Location);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragging && Capture)
            Pick(e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left && dragging)
        {
            Pick(e.Location);
            EndGesture(true);
        }
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (dragging && !Capture)
            EndGesture(false);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (dragging && keyData == Keys.Escape)
        {
            EndGesture(false);
            return true;
        }
        float down = invertY ? -.01f : .01f;
        var step = keyData switch
        {
            Keys.Left => new Vector2(-.01f, 0), Keys.Right => new(.01f, 0),
            Keys.Up => new(0, -down), Keys.Down => new(0, down), _ => Vector2.Zero
        };
        if (step == Vector2.Zero || dragging)
            return base.ProcessCmdKey(ref msg, keyData);
        var uv = Vector2.Clamp((selected ?? new Vector2(.5f)) + step, Vector2.Zero, Vector2.One);
        ChangeTone(uv);
        return true;
    }

    private void EndGesture(bool commit)
    {
        dragging = false;
        Capture = false;
        GestureFinished?.Invoke(commit);
    }

    private float Vertical(float value) => invertY ? 1 - value : value;

    private void Pick(Point point) => ChangeTone(new(
        Math.Clamp(point.X / (float)Math.Max(1, Width), 0, 1),
        Vertical(Math.Clamp(point.Y / (float)Math.Max(1, Height), 0, 1))));

    private void ChangeTone(Vector2 value)
    {
        if (selected == value)
            return;
        SetTone(value);
        Changed?.Invoke(value);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            palette.Dispose();
        base.Dispose(disposing);
    }
}
