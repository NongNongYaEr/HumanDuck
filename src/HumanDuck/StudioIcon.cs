using System.Drawing.Drawing2D;

namespace HumanDuck;

internal enum StudioIcon
{
    Library, Presets, Import, Export, Edit, Material, Wardrobe, Assembly, Blend, Transform,
    HeadSculpt, Body, Brush, Teeth, Save, Refresh, Search, Clear, Settings, Portrait, Info, Frame, Lighting, Layers, Fold, Unfold, Eye, Play
}

internal static class StudioIcons
{
    internal static void Draw(Graphics g, StudioIcon icon, RectangleF box, Color color)
    {
        float scale = Math.Min(box.Width, box.Height) / 24f;
        if (scale <= 0) return;
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TranslateTransform(box.X + (box.Width - 24 * scale) / 2, box.Y + (box.Height - 24 * scale) / 2);
        g.ScaleTransform(scale, scale);
        using var pen = new Pen(color, 1.65f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        void Line(params PointF[] points) => g.DrawLines(pen, points);
        void Tile(float x, float y, float w, float h, float r)
        {
            using var path = StudioStyle.RoundPath(new RectangleF(x, y, w, h), r);
            g.DrawPath(pen, path);
        }
        switch (icon)
        {
            case StudioIcon.Library:
                Tile(3, 5, 4, 14, 1); Tile(9, 5, 4, 14, 1);
                Line(new(15, 6), new(18, 5), new(21, 18), new(18, 19), new(15, 6));
                break;
            case StudioIcon.Presets:
                Tile(3, 3, 7, 7, 2); Tile(14, 3, 7, 7, 2); Tile(3, 14, 7, 7, 2); Tile(14, 14, 7, 7, 2);
                break;
            case StudioIcon.Import:
            case StudioIcon.Export:
                Line(new(4, 14), new(4, 20), new(20, 20), new(20, 14));
                Line(new(12, 3), new(12, 15));
                if (icon == StudioIcon.Import) Line(new(7, 10), new(12, 15), new(17, 10));
                else Line(new(7, 8), new(12, 3), new(17, 8));
                break;
            case StudioIcon.Edit:
                Line(new(3, 7), new(9, 7)); Line(new(14, 7), new(21, 7)); g.DrawEllipse(pen, 9, 4.5f, 5, 5);
                Line(new(3, 17), new(13, 17)); Line(new(18, 17), new(21, 17)); g.DrawEllipse(pen, 13, 14.5f, 5, 5);
                break;
            case StudioIcon.Material:
                g.DrawEllipse(pen, 3, 3, 18, 18);
                g.DrawBezier(pen, 5, 17, 13, 17, 17, 12, 17, 5);
                g.DrawArc(pen, 6, 6, 10, 10, 192, 63);
                break;
            case StudioIcon.Wardrobe:
                Line(new(3, 7), new(8, 4), new(10, 6), new(14, 6), new(16, 4), new(21, 7), new(18, 12), new(16, 11), new(16, 20), new(8, 20), new(8, 11), new(6, 12), new(3, 7));
                break;
            case StudioIcon.Assembly:
                Line(new(12, 2.5f), new(21, 7.5f), new(21, 16.5f), new(12, 21.5f), new(3, 16.5f), new(3, 7.5f), new(12, 2.5f));
                Line(new(3, 7.5f), new(12, 12.5f), new(21, 7.5f)); Line(new(12, 12.5f), new(12, 21));
                break;
            case StudioIcon.Blend:
                g.DrawEllipse(pen, 2, 5, 13, 14); g.DrawEllipse(pen, 9, 5, 13, 14);
                break;
            case StudioIcon.Transform:
                Tile(4, 10, 10, 10, 2); Line(new(11, 13), new(20, 4)); Line(new(14, 4), new(20, 4), new(20, 10));
                break;
            case StudioIcon.HeadSculpt:
                g.DrawBezier(pen, 7, 21, 8, 16, 3, 15, 4, 9);
                g.DrawBezier(pen, 4, 9, 5, 1, 17, 1, 17, 10);
                Line(new(17, 10), new(20, 13), new(17, 14), new(16, 17), new(12, 17), new(12, 21));
                break;
            case StudioIcon.Body:
                g.DrawEllipse(pen, 9.5f, 2, 5, 5);
                Line(new(4, 11), new(9, 9), new(15, 9), new(20, 11));
                Line(new(9, 10), new(10, 15), new(8, 22)); Line(new(15, 10), new(14, 15), new(16, 22));
                break;
            case StudioIcon.Brush:
                Line(new(9, 13), new(18, 3), new(21, 6), new(11, 16), new(9, 13));
                g.DrawBezier(pen, 10, 15, 3, 13, 7, 19, 3, 20);
                g.DrawBezier(pen, 3, 20, 7, 22, 12, 21, 12, 16);
                break;
            case StudioIcon.Teeth:
                g.DrawBezier(pen, 12, 5, 0, -2, 4, 12, 6, 17);
                g.DrawBezier(pen, 6, 17, 9, 26, 10, 14, 12, 14);
                g.DrawBezier(pen, 12, 14, 15, 14, 15, 26, 18, 17);
                g.DrawBezier(pen, 18, 17, 22, 5, 21, 1, 12, 5);
                break;
            case StudioIcon.Save:
                Line(new(4, 3), new(16, 3), new(20, 7), new(20, 21), new(4, 21), new(4, 3));
                Tile(8, 3, 7, 6, 1); Tile(8, 13, 8, 8, 1); break;
            case StudioIcon.Refresh:
                g.DrawArc(pen, 4, 4, 16, 16, 18, 302);
                Line(new(20, 3), new(20, 9), new(14, 9)); break;
            case StudioIcon.Search:
                g.DrawEllipse(pen, 3, 3, 13, 13); Line(new(14, 14), new(21, 21)); break;
            case StudioIcon.Clear:
                Line(new(6, 6), new(18, 18)); Line(new(18, 6), new(6, 18)); break;
            case StudioIcon.Settings:
                Line(new(3, 7), new(21, 7)); Line(new(3, 17), new(21, 17));
                Tile(7, 4, 4, 6, 1); Tile(14, 14, 4, 6, 1); break;
            case StudioIcon.Portrait:
                g.DrawEllipse(pen, 8, 3, 8, 9); g.DrawBezier(pen, 3, 21, 3, 12, 21, 12, 21, 21); break;
            case StudioIcon.Frame:
                Line(new(3, 9), new(3, 4), new(8, 4)); Line(new(16, 4), new(21, 4), new(21, 9));
                Line(new(21, 15), new(21, 20), new(16, 20)); Line(new(8, 20), new(3, 20), new(3, 15));
                g.DrawEllipse(pen, 9, 9, 6, 6); break;
            case StudioIcon.Lighting:
                g.DrawEllipse(pen, 7, 7, 10, 10);
                Line(new(12, 2), new(12, 4)); Line(new(12, 20), new(12, 22));
                Line(new(2, 12), new(4, 12)); Line(new(20, 12), new(22, 12));
                Line(new(5, 5), new(6.5f, 6.5f)); Line(new(17.5f, 17.5f), new(19, 19));
                Line(new(5, 19), new(6.5f, 17.5f)); Line(new(17.5f, 6.5f), new(19, 5)); break;
            case StudioIcon.Layers:
                Line(new(12, 3), new(21, 8), new(12, 13), new(3, 8), new(12, 3));
                Line(new(3, 12), new(12, 17), new(21, 12)); Line(new(3, 16), new(12, 21), new(21, 16)); break;
            case StudioIcon.Eye:
                g.DrawBezier(pen, 2, 12, 8, 3, 16, 3, 22, 12);
                g.DrawBezier(pen, 2, 12, 8, 21, 16, 21, 22, 12);
                g.DrawEllipse(pen, 9, 9, 6, 6); break;
            case StudioIcon.Play:
                Line(new(7, 4), new(20, 12), new(7, 20), new(7, 4)); break;
            case StudioIcon.Fold:
            case StudioIcon.Unfold:
                Line(new(4, 5), new(20, 5));
                if (icon == StudioIcon.Fold) Line(new(6, 16), new(12, 10), new(18, 16));
                else Line(new(6, 11), new(12, 17), new(18, 11));
                break;
            case StudioIcon.Info:
                g.DrawEllipse(pen, 3, 3, 18, 18);
                Line(new(12, 11), new(12, 17)); Line(new(12, 7), new(12, 7.5f)); break;
        }
        g.Restore(state);
    }

    internal static void FitToolIcons(ToolStrip toolbar, int fullWidth)
    {
        var commands = toolbar.Items.Cast<ToolStripItem>().Where(item =>
            item.Image is not null && item is ToolStripButton or ToolStripDropDownItem).ToArray();
        bool? last = null;
        toolbar.SizeChanged += (_, _) => Fit();
        Fit();
        void Fit()
        {
            bool wide = toolbar.ClientSize.Width >= toolbar.LogicalToDeviceUnits(fullWidth);
            if (last == wide) return;
            last = wide;
            var style = wide ? ToolStripItemDisplayStyle.ImageAndText : ToolStripItemDisplayStyle.Text;
            toolbar.SuspendLayout();
            try
            {
                foreach (var item in commands) item.DisplayStyle = style;
            }
            finally { toolbar.ResumeLayout(); }
        }
    }

    internal static void SetToolIcon(ToolStripItem item, StudioIcon icon, Color ink, Size? imageSize = null)
    {
        var size = imageSize ?? item.Owner?.ImageScalingSize ?? new Size(18, 18);
        var image = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(image)) Draw(g, icon, new Rectangle(Point.Empty, size), ink);
        item.Image = image;
        item.DisplayStyle = ToolStripItemDisplayStyle.ImageAndText;
        item.Disposed += (_, _) => image.Dispose();
    }
}
