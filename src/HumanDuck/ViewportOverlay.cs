using System.Numerics;

namespace HumanDuck;

internal sealed class ViewportOverlay : Control
{
    private const TextFormatFlags TextFlags = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak;
    private readonly bool axis;
    private Camera camera = Camera.Empty;
    private bool interactiveAxis;
    internal event Action<CameraView>? AxisRequested;
    internal event Action? ProjectionRequested;
    private int measuredWidth = -1, measuredHeight, measuredDpi;
    private Font? measuredFont;

    internal ViewportOverlay(string name, bool axis = false)
    {
        this.axis = axis;
        Name = name;
        Visible = false;
        TabStop = false;
        ForeColor = StudioStyle.Text;
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    internal void ShowText(string text, Color background)
    {
        BackColor = background;
        ForeColor = ViewportBackgroundPicker.ContrastFor(background);
        if (Text == text)
            return;
        measuredWidth = -1;
        Text = text;
        AccessibleName = text.Replace('\n', ' ');
        Invalidate();
    }

    internal int MeasureTextHeight(int width)
    {
        if (width == measuredWidth && DeviceDpi == measuredDpi && ReferenceEquals(Font, measuredFont))
            return measuredHeight;
        var content = new Size(Math.Max(1, width - LogicalToDeviceUnits(12)), 4096);
        measuredWidth = width;
        measuredDpi = DeviceDpi;
        measuredFont = Font;
        measuredHeight = TextRenderer.MeasureText(Text, Font, content, TextFlags).Height + LogicalToDeviceUnits(8);
        return measuredHeight;
    }

    internal void ShowAxis(Camera view, Color background, bool interactive = false)
    {
        BackColor = background;
        if (camera.Yaw == view.Yaw && camera.Pitch == view.Pitch && camera.MirrorX == view.MirrorX &&
            camera.Roll == view.Roll && interactiveAxis == interactive)
            return;
        interactiveAxis = interactive;
        Cursor = interactive ? Cursors.Hand : Cursors.Default;
        AccessibleDescription = interactive ? "点端点切换视角，点中心切换透视和正交" : "";
        camera = view;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (!axis)
        {
            var bounds = Rectangle.Inflate(ClientRectangle, -LogicalToDeviceUnits(6), -LogicalToDeviceUnits(4));
            TextRenderer.DrawText(e.Graphics, Text, Font, bounds, ForeColor, TextFlags);
            return;
        }
        var center = new PointF(Width / 2f, Height / 2f);
        var length = LogicalToDeviceUnits(20);
        if (interactiveAxis)
        {
            foreach (var (vector, _, text, color) in Directions)
            {
                var point = AxisTarget(vector);
                using var pen = new Pen(color);
                e.Graphics.DrawLine(pen, center, point);
                var bounds = Rectangle.FromLTRB((int)point.X - 8, (int)point.Y - 8, (int)point.X + 8, (int)point.Y + 8);
                e.Graphics.FillEllipse(Brushes.DimGray, bounds);
                TextRenderer.DrawText(e.Graphics, text, Font, bounds, color,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
            return;
        }
        Axis(Vector3.UnitX, "X", Color.LightCoral);
        Axis(Vector3.UnitY, "Y", Color.LightGreen);
        Axis(Vector3.UnitZ, "Z", StudioStyle.First);

        void Axis(Vector3 vector, string letter, Color color)
        {
            var projected = camera.ProjectAxis(vector);
            if (projected.X * projected.X + projected.Y * projected.Y < .025f)
                return;
            var end = new PointF(center.X + length * projected.X, center.Y - length * projected.Y);
            using var pen = new Pen(color, LogicalToDeviceUnits(2));
            e.Graphics.DrawLine(pen, center, end);
            TextRenderer.DrawText(e.Graphics, letter, Font, Point.Round(end), color, TextFormatFlags.NoPadding);
        }
    }

    private static readonly (Vector3 Axis, CameraView View, string Text, Color Color)[] Directions =
    [
        (Vector3.UnitX, CameraView.Right, "右", Color.LightCoral),
        (-Vector3.UnitX, CameraView.Left, "左", Color.LightCoral),
        (Vector3.UnitY, CameraView.Top, "顶", Color.LightGreen),
        (-Vector3.UnitY, CameraView.Bottom, "底", Color.LightGreen),
        (Vector3.UnitZ, CameraView.Front, "前", Color.LightSkyBlue),
        (-Vector3.UnitZ, CameraView.Back, "后", Color.LightSkyBlue)
    ];

    private PointF AxisTarget(Vector3 axisDirection)
    {
        var point = camera.ProjectAxis(axisDirection);
        float scale = LogicalToDeviceUnits(25);
        if (point.LengthSquared() < .025f)
        {
            float side = (axisDirection.X + axisDirection.Y + axisDirection.Z) * LogicalToDeviceUnits(11);
            return new(Width / 2f + side, Height / 2f - side);
        }
        return new(Width / 2f + point.X * scale, Height / 2f - point.Y * scale);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (!interactiveAxis || e.Button != MouseButtons.Left)
            return;
        float Dist(PointF p) => (p.X - e.X) * (p.X - e.X) + (p.Y - e.Y) * (p.Y - e.Y);
        var center = new PointF(Width / 2f, Height / 2f);
        if (Dist(center) < LogicalToDeviceUnits(7) * LogicalToDeviceUnits(7))
        {
            ProjectionRequested?.Invoke();
            return;
        }
        var nearest = Directions
            .Select(direction => (direction.View, Distance: Dist(AxisTarget(direction.Axis))))
            .MinBy(item => item.Distance);
        if (nearest.Distance <= LogicalToDeviceUnits(11) * LogicalToDeviceUnits(11))
            AxisRequested?.Invoke(nearest.View);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0084 && !interactiveAxis) // WM_NCHITTEST
        {
            message.Result = -1; // HTTRANSPARENT
            return;
        }
        base.WndProc(ref message);
    }
}
