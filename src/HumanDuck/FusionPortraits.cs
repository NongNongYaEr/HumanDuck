using System.Drawing.Drawing2D;

namespace HumanDuck;

internal readonly record struct FusionPortrait(Point Center, int Diameter, string Name, int Percent, Color Color, Bitmap? Image);

internal sealed class FusionPortraits : IDisposable
{
    private readonly List<PortraitWindow> windows = [];

    internal void Show(Form owner, Control surface, IReadOnlyList<FusionPortrait> portraits)
    {
        var viewport = surface.RectangleToScreen(surface.ClientRectangle);
        if (!surface.Visible || viewport.Width < 40 || viewport.Height < 40)
        {
            Hide();
            return;
        }
        for (int index = 0; index < portraits.Count; index++)
        {
            if (index == windows.Count)
                windows.Add(new PortraitWindow());
            var popup = windows[index];
            var portrait = portraits[index];
            int width = Math.Min(viewport.Width, portrait.Diameter + surface.LogicalToDeviceUnits(14));
            int height = Math.Min(viewport.Height, portrait.Diameter + surface.LogicalToDeviceUnits(24));
            var center = surface.PointToScreen(portrait.Center);
            int left = Math.Clamp(center.X - width / 2, viewport.Left, viewport.Right - width);
            int top = Math.Clamp(center.Y - portrait.Diameter / 2, viewport.Top, viewport.Bottom - height);
            popup.Present(portrait, surface.Font, new Rectangle(left, top, width, height));
            if (!popup.Visible)
                popup.Show(owner);
        }
        for (int index = portraits.Count; index < windows.Count; index++)
            windows[index].Hide();
    }

    internal void Hide()
    {
        foreach (var popup in windows)
            popup.Hide();
    }

    public void Dispose()
    {
        foreach (var popup in windows)
            popup.Dispose();
        windows.Clear();
    }

    private sealed class PortraitWindow : Form
    {
        private FusionPortrait portrait;

        internal PortraitWindow()
        {
            Name = "fusionDirectionPortrait";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = StudioStyle.Raised;
            DoubleBuffered = true;
        }

        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get
            {
                var result = base.CreateParams;
                result.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return result;
            }
        }

        internal void Present(FusionPortrait value, Font font, Rectangle bounds)
        {
            if (portrait == value && Font == font && Bounds == bounds) return;
            portrait = value;
            Font = font;
            var resized = Size != bounds.Size;
            Bounds = bounds;
            if (resized)
            {
                using var shape = StudioStyle.RoundPath(ClientRectangle, LogicalToDeviceUnits(7));
                var previous = Region;
                Region = new Region(shape);
                previous?.Dispose();
            }
            Text = AccessibleName = $"{value.Name} {value.Percent}%";
            Invalidate();
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0084) // WM_NCHITTEST
            {
                message.Result = -1;
                return;
            }
            base.WndProc(ref message);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var graphics = e.Graphics;
            int edge = LogicalToDeviceUnits(4);
            int side = Math.Min(portrait.Diameter, Math.Min(Width, Height) - 2 * edge);
            if (side < 1)
                return;
            var avatar = new Rectangle((Width - side) / 2, edge, side, side);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            if (portrait.Image is { } image)
            {
                var state = graphics.Save();
                using var clip = new GraphicsPath();
                clip.AddEllipse(avatar);
                graphics.SetClip(clip);
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.DrawImage(image, avatar);
                graphics.Restore(state);
            }
            else
            {
                TextRenderer.DrawText(graphics, portrait.Name, Font, avatar, StudioStyle.Text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
            using var stroke = new Pen(portrait.Color, Math.Max(1, LogicalToDeviceUnits(2)));
            graphics.DrawEllipse(stroke, avatar);
            TextRenderer.DrawText(graphics, $"{portrait.Percent}%", Font,
                new Rectangle(edge, avatar.Bottom + 1, Width - 2 * edge, Height - avatar.Bottom - 1), StudioStyle.Text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }
}
