namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly ToolStripDropDownButton viewportQualityMenu = new("极高")
    {
        Name = "viewportQualityMenu", ToolTipText = "渲染质量 · 场景分辨率与 Creator 灯光的直射阴影"
    };
    private readonly ToolStripMenuItem viewportDirectShadows = new("直射阴影")
    {
        Name = "viewportDirectShadows", ToolTipText = "使用当前 Creator 灯光场景中可投射阴影的光源"
    };
    private readonly ToolStripMenuItem viewportResetQualityShadows = new("恢复档位默认阴影")
    {
        Name = "viewportResetQualityShadows"
    };

    private void WireViewportQuality()
    {
        foreach (var (quality, label) in new[]
        {
            (ViewportRenderingQuality.Epic, "极高（Epic） · 100%"),
            (ViewportRenderingQuality.High, "高（High） · 70%"),
            (ViewportRenderingQuality.Medium, "中（Medium） · 50%")
        })
        {
            var item = new ToolStripMenuItem(label) { Name = $"viewportQuality{quality}", Tag = quality };
            item.Click += (_, _) => ApplyViewportDisplay(viewportDisplaySettings with { Quality = quality, DirectShadows = null },
                keepSculptMode: true);
            viewportQualityMenu.DropDownItems.Add(item);
        }
        viewportDirectShadows.Click += (_, _) => ApplyViewportDisplay(viewportDisplaySettings with
            { DirectShadows = !viewportDisplaySettings.Rendering.DirectShadows }, keepSculptMode: true);
        viewportResetQualityShadows.Click += (_, _) => ApplyViewportDisplay(viewportDisplaySettings with { DirectShadows = null },
            keepSculptMode: true);
        viewportQualityMenu.DropDownItems.AddRange([new ToolStripSeparator(), viewportDirectShadows, viewportResetQualityShadows]);
        StyleMenu(viewportQualityMenu);
    }

    private void UpdateViewportQualityMenu(ViewportDisplaySettings settings)
    {
        viewportQualityMenu.Text = settings.Quality switch
        {
            ViewportRenderingQuality.High => "高",
            ViewportRenderingQuality.Medium => "中",
            _ => "极高"
        };
        viewportQualityMenu.AccessibleName = $"渲染质量 {viewportQualityMenu.Text} · {settings.Rendering.Percent}%";
        foreach (var item in viewportQualityMenu.DropDownItems.OfType<ToolStripMenuItem>())
            if (item.Tag is ViewportRenderingQuality quality)
                item.Checked = quality == settings.Quality;
        viewportDirectShadows.Checked = settings.Rendering.DirectShadows;
        viewportResetQualityShadows.Enabled = settings.DirectShadows.HasValue;
    }
}
