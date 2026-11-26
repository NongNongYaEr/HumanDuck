using System.Globalization;
using System.Numerics;

namespace HumanDuck;

internal sealed class ViewportBackgroundPicker : Form
{
    private readonly NumericUpDown[] channels = new NumericUpDown[3];
    private readonly ColorWheel wheel = new() { Dock = DockStyle.Fill };
    private readonly StudioTrackBar brightness = new() { Minimum = 0, Maximum = 255,
        AutoSize = false, TickStyle = TickStyle.None, Dock = DockStyle.Fill };
    private readonly TextBox hex = new() { Dock = DockStyle.Fill, MaxLength = 7 };
    private readonly Label preview = new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter
    };
    private bool syncing;
    private int currentRgb;
    private Vector3 hsv;

    internal event Action<int>? ColorChanged;
    internal bool Accepted { get; private set; }

    internal ViewportBackgroundPicker(int rgb, string prefix = "viewportBackground", string label = "背景颜色")
    {
        Name = prefix + "Picker";
        Text = label;
        wheel.Name = prefix + "Wheel";
        brightness.Name = prefix + "Brightness";
        brightness.AccessibleName = label + "明度";
        hex.Name = prefix + "Hex";
        hex.AccessibleName = label + "十六进制 sRGB";
        preview.AccessibleName = label + "预览";
        ClientSize = new Size(470, 236);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        StudioStyle.Dialog(this);

        var rows = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 4 };
        rows.ColumnStyles.Add(new(SizeType.Absolute, 150));
        rows.ColumnStyles.Add(new(SizeType.Absolute, 43));
        rows.ColumnStyles.Add(new(SizeType.Percent, 100));
        rows.ColumnStyles.Add(new(SizeType.Absolute, 79));
        rows.RowStyles.Add(new(SizeType.Absolute, 31));
        rows.SetColumnSpan(preview, 3);
        rows.Controls.Add(preview, 0, 0);
        StudioStyle.Input(hex);
        hex.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                CommitHex();
                e.SuppressKeyPress = true;
            }
        };
        hex.Leave += (_, _) => CommitHex();
        rows.Controls.Add(hex, 3, 0);
        rows.SetRowSpan(wheel, 4);
        rows.Controls.Add(wheel, 0, 1);
        wheel.Picked += (hue, saturation) => SetHsv(new(hue, saturation, hsv.Z));
        brightness.ValueChanged += (_, _) =>
        {
            if (!syncing)
                SetHsv(hsv with { Z = brightness.Value / 255f });
        };
        for (int i = 0; i < channels.Length; i++)
        {
            int row = i + 1;
            char name = "RGB"[i];
            int value = (rgb >> ((2 - i) * 8)) & 0xff;
            var number = new NumericUpDown { Name = $"{prefix}{name}", Minimum = 0, Maximum = 255,
                Value = value, Dock = DockStyle.Fill, AccessibleName = $"{label} {name}" };
            var slider = new StudioTrackBar { Name = $"{prefix}{name}Slider", Minimum = 0, Maximum = 255,
                Value = value, TickStyle = TickStyle.None, AutoSize = false, Dock = DockStyle.Fill,
                AccessibleName = $"{label} {name} 滑杆", LargeChange = 16 };
            channels[i] = number;
            StudioStyle.Input(number);
            number.ValueChanged += (_, _) =>
            {
                slider.Value = (int)number.Value;
                if (!syncing)
                    SetRgb((int)channels[0].Value << 16 | (int)channels[1].Value << 8 | (int)channels[2].Value);
            };
            slider.ValueChanged += (_, _) => number.Value = slider.Value;
            rows.RowStyles.Add(new(SizeType.Absolute, 30));
            rows.Controls.Add(new Label { Text = name.ToString(), ForeColor = StudioStyle.Text,
                Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter }, 1, row);
            rows.Controls.Add(slider, 2, row);
            rows.Controls.Add(number, 3, row);
        }
        rows.RowStyles.Add(new(SizeType.Absolute, 30));
        rows.Controls.Add(new Label { Name = prefix + "BrightnessLabel", Text = "明度",
            ForeColor = StudioStyle.Text, Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter }, 1, 4);
        rows.SetColumnSpan(brightness, 2);
        rows.Controls.Add(brightness, 2, 4);

        var apply = StudioStyle.Button("确定", primary: true);
        apply.Name = prefix + "Accept";
        apply.Click += (_, _) => { CommitHex(); Accepted = true; Close(); };
        var cancel = StudioStyle.Button("取消");
        cancel.Name = prefix + "Cancel";
        cancel.Click += (_, _) => Close();
        AcceptButton = apply;
        CancelButton = cancel;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.AddRange([apply, cancel]);
        rows.RowStyles.Add(new(SizeType.Percent, 100));
        rows.SetColumnSpan(buttons, 4);
        rows.Controls.Add(buttons, 0, 5);
        Controls.Add(rows);
        SetRgb(rgb);
    }

    private void CommitHex()
    {
        string value = hex.Text.Trim().TrimStart('#');
        if (value.Length == 6 && int.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
        {
            if (rgb != currentRgb)
                SetRgb(rgb);
            else
                hex.Text = $"#{currentRgb:X6}";
        }
        else
            hex.Text = $"#{currentRgb:X6}";
    }

    private void SetRgb(int rgb)
    {
        var color = FromRgb(rgb);
        var linear = new Vector3(SurfaceEditPanel.Decode(color.R), SurfaceEditPanel.Decode(color.G),
            SurfaceEditPanel.Decode(color.B));
        float maximum = Math.Max(linear.X, Math.Max(linear.Y, linear.Z));
        float delta = maximum - Math.Min(linear.X, Math.Min(linear.Y, linear.Z));
        float hue = delta == 0 ? hsv.X : maximum == linear.X ? (linear.Y - linear.Z) / delta :
            maximum == linear.Y ? 2 + (linear.Z - linear.X) / delta : 4 + (linear.X - linear.Y) / delta;
        SetColor(color, new(delta == 0 ? hue : (hue + 6) % 6 / 6, maximum == 0 ? hsv.Y : delta / maximum, maximum));
    }

    private void SetHsv(Vector3 value) => SetColor(FromHsv(value), value);

    private void SetColor(Color color, Vector3 value)
    {
        hsv = value;
        syncing = true;
        channels[0].Value = color.R;
        channels[1].Value = color.G;
        channels[2].Value = color.B;
        brightness.Value = (int)MathF.Round(value.Z * 255);
        syncing = false;
        wheel.SetSelection(value.X, value.Y);
        preview.BackColor = color;
        preview.ForeColor = ContrastFor(color);
        preview.Text = "sRGB";
        int rgb = color.ToArgb() & 0xffffff;
        hex.Text = $"#{rgb:X6}";
        if (currentRgb != rgb)
        {
            currentRgb = rgb;
            ColorChanged?.Invoke(rgb);
        }
    }

    internal static Color FromRgb(int rgb) => Color.FromArgb(rgb | unchecked((int)0xff000000));

    internal static Color ContrastFor(Color color) =>
        .2126f * SurfaceEditPanel.Decode(color.R) + .7152f * SurfaceEditPanel.Decode(color.G) +
        .0722f * SurfaceEditPanel.Decode(color.B) > .179f ? Color.Black : Color.White;

    private static Color FromHsv(Vector3 value)
    {
        float Channel(float offset)
        {
            float k = (offset + value.X * 6) % 6;
            return value.Z * (1 - value.Y * Math.Clamp(Math.Min(k, 4 - k), 0, 1));
        }
        return SurfaceEditPanel.DisplayColor(new(Channel(5), Channel(3), Channel(1)));
    }

    private sealed class ColorWheel : Control
    {
        private readonly Bitmap palette = new(128, 128);
        private Vector2 selection;
        internal event Action<float, float>? Picked;

        internal ColorWheel()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            AccessibleName = "背景色环";
            Cursor = Cursors.Cross;
            for (int y = 0; y < palette.Height; y++)
                for (int x = 0; x < palette.Width; x++)
                {
                    var delta = new Vector2(x - 63.5f, 63.5f - y) / 63.5f;
                    float saturation = delta.Length();
                    if (saturation <= 1)
                        palette.SetPixel(x, y, FromHsv(new(Hue(delta), saturation, 1)));
                }
        }

        private float Radius => Math.Max(1, Math.Min(Width, Height) / 2f - 7);
        private Vector2 Center => new(Width / 2f, Height / 2f);
        private static float Hue(Vector2 delta) => (MathF.Atan2(delta.Y, delta.X) / MathF.Tau + 1) % 1;

        internal void SetSelection(float hue, float saturation)
        {
            float angle = hue * MathF.Tau;
            selection = new Vector2(MathF.Cos(angle), -MathF.Sin(angle)) * saturation;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var center = Center;
            float radius = Radius;
            e.Graphics.DrawImage(palette, center.X - radius, center.Y - radius, 2 * radius, 2 * radius);
            var point = center + selection * radius;
            using var border = new Pen(Color.Black, 3);
            using var marker = new Pen(Color.White, 1.5f);
            e.Graphics.DrawEllipse(border, point.X - 4, point.Y - 4, 8, 8);
            e.Graphics.DrawEllipse(marker, point.X - 4, point.Y - 4, 8, 8);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left)
                return;
            Capture = true;
            Pick(e.Location);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (Capture)
                Pick(e.Location);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || !Capture)
                return;
            Pick(e.Location);
            Capture = false;
        }

        private void Pick(Point point)
        {
            var delta = (new Vector2(point.X, point.Y) - Center) / Radius;
            delta.Y = -delta.Y;
            Picked?.Invoke(Hue(delta), Math.Min(1, delta.Length()));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                palette.Dispose();
            base.Dispose(disposing);
        }
    }
}
