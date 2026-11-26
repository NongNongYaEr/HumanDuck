namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly ToolStripDropDownButton viewportDisplay = new("皮肤")
    {
        Name = "viewportDisplay", ToolTipText = "选择预览材质或切换穿戴可见性"
    };
    private readonly ToolStripDropDownButton viewportViewModeMenu = new("光照")
    {
        Name = "viewportViewModeMenu", ToolTipText = "切换视口显示模式"
    };
    private readonly ToolStripMenuItem viewportShowGrooms = new("显示毛发") { Name = "viewportShowGrooms", Checked = true };
    private readonly ToolStripMenuItem viewportAuthoredGrooms = new("分项显示毛发") { Name = "viewportAuthoredGrooms", Visible = false };
    private readonly ToolStripMenuItem viewportShowClothing = new("显示服装") { Name = "viewportShowClothing", Checked = true };
    private ViewportDisplaySettings viewportDisplaySettings;
    private bool SculptQuickClay => sculptSession is not null && !sculptResultPreview && sculptPanel.QuickClay;
    private ViewportDisplaySettings EffectiveViewportDisplay => SculptQuickClay ? viewportDisplaySettings with
    {
        Material = ViewportPreviewMaterial.Clay, ViewMode = ViewportViewMode.Lit,
        Quality = SculptWireActive ? ViewportRenderingQuality.Epic : ViewportRenderingQuality.Medium,
        DirectShadows = false
    } : SculptBaseColor ? viewportDisplaySettings with
    {
        Material = ViewportPreviewMaterial.Skin, ViewMode = ViewportViewMode.Unlit, DirectShadows = false
    } : viewportDisplaySettings;
    private ViewportAppearance viewportAppearance => EffectiveViewportDisplay.Appearance;

    private void WireViewportDisplay()
    {
        foreach (var (material, label) in new[]
        {
            (ViewportPreviewMaterial.Skin, "皮肤"),
            (ViewportPreviewMaterial.Clay, "灰模"),
            (ViewportPreviewMaterial.Topology, "拓扑")
        })
        {
            var item = new ToolStripMenuItem(label) { Name = $"viewportDisplay{material}", Tag = material };
            item.Click += (_, _) => ApplyViewportDisplay(viewportDisplaySettings with { Material = material });
            viewportDisplay.DropDownItems.Add(item);
        }
        viewportShowGrooms.Click += (_, _) => ApplyWardrobeVisibility(PreviewWardrobeVisibility ^ ViewportWardrobeVisibility.Grooms);
        viewportShowClothing.Click += (_, _) => ApplyWardrobeVisibility(PreviewWardrobeVisibility ^ ViewportWardrobeVisibility.Clothing);
        viewportDisplay.DropDownItems.AddRange([new ToolStripSeparator(), viewportShowGrooms, viewportAuthoredGrooms, viewportShowClothing]);
        StyleMenu(viewportDisplay);

        foreach (var (mode, label, shortcut) in new[]
        {
            (ViewportViewMode.Lit, "光照", "Alt+4"),
            (ViewportViewMode.Unlit, "无光照", "Alt+3"),
            (ViewportViewMode.Wireframe, "线框", "Alt+2"),
            (ViewportViewMode.Normals, "世界法线", "")
        })
        {
            var item = new ToolStripMenuItem(label) { Name = $"viewportViewMode{mode}", Tag = mode,
                ShortcutKeyDisplayString = shortcut };
            item.Click += (_, _) => ApplyViewportDisplay(viewportDisplaySettings with { ViewMode = mode });
            viewportViewModeMenu.DropDownItems.Add(item);
        }
        StyleMenu(viewportViewModeMenu);
        WireViewportQuality();
        ApplyViewportDisplay(default);
    }

    private bool HandleViewportViewModeKey(Keys keyData)
    {
        if (!viewportViewModeMenu.Enabled || IsTextEditing())
            return false;
        var item = keyData switch
        {
            Keys.Alt | Keys.D2 => ViewportViewMode.Wireframe,
            Keys.Alt | Keys.D3 => ViewportViewMode.Unlit,
            Keys.Alt | Keys.D4 => ViewportViewMode.Lit,
            _ => (ViewportViewMode?)null
        };
        if (item is not { } mode)
            return false;
        ApplyViewportDisplay(viewportDisplaySettings with { ViewMode = mode });
        return true;
    }

    private void ApplyViewportDisplay(ViewportDisplaySettings settings, bool keepSculptMode = false)
    {
        if (RequireUnrealViewport && settings.ViewMode == ViewportViewMode.Normals)
            settings = settings with { ViewMode = ViewportViewMode.Lit };
        if (sculptSession is not null && !keepSculptMode)
            sculptBaseColor = false;
        viewportDisplaySettings = settings;
        UpdateEffectiveViewportDisplay();
    }

    private void UpdateEffectiveViewportDisplay()
    {
        var settings = EffectiveViewportDisplay;
        foreach (var item in viewportDisplay.DropDownItems.OfType<ToolStripMenuItem>())
            if (item.Tag is ViewportPreviewMaterial material)
            {
                item.Checked = material == settings.Material;
                if (item.Checked)
                    viewportDisplay.Text = item.Text;
            }
        foreach (var item in viewportViewModeMenu.DropDownItems.OfType<ToolStripMenuItem>())
            if (item.Tag is ViewportViewMode mode)
            {
                item.Checked = mode == settings.ViewMode;
                if (item.Checked)
                    viewportViewModeMenu.Text = item.Text;
            }

        UpdateViewportQualityMenu(settings);
        UpdateViewportDisplayAvailability();
        UpdateSculptDisplayMenu();
        if (SculptQuickClay)
        {
            viewportDisplay.Text = "快速白模";
            viewportQualityMenu.Text = $"{settings.Rendering.Percent}%";
        }
        else if (SculptBaseColor)
            viewportDisplay.Text = "基础色";
        viewportShowClothing.Checked = EffectiveWardrobeVisibility.HasFlag(ViewportWardrobeVisibility.Clothing);
        viewportShowGrooms.Checked = EffectiveWardrobeVisibility.HasFlag(ViewportWardrobeVisibility.Grooms);
        viewportShowClothing.Enabled = viewportShowGrooms.Enabled = !SculptQuickClay;
        viewportAlwaysUseHairCards.Checked = settings.AlwaysUseHairCards;
        worker?.SetDisplay(settings.Appearance, settings.Rendering, settings.AlwaysUseHairCards);
        fusionReferenceA?.SetDisplay(settings.Appearance, settings.Rendering, settings.AlwaysUseHairCards);
        fusionReferenceB?.SetDisplay(settings.Appearance, settings.Rendering, settings.AlwaysUseHairCards);
        if (viewportStatusInfo.Checked)
            UpdateViewportOverlays();
        RefreshEmbeddedWorkspace();
    }

    private void UpdateViewportDisplayAvailability()
    {
        bool available = HasViewportScene && !closing && !viewportFailed;
        viewportDisplay.Enabled = viewportViewModeMenu.Enabled = viewportQualityMenu.Enabled = available && !SculptQuickClay;
        viewportEnvironment.Enabled = viewportOverlays.Enabled = available;
    }

    private void UpdateUnrealDisplayModes()
    {
        if (RequireUnrealViewport && viewportViewModeMenu.DropDownItems["viewportViewModeNormals"] is { } normals)
            normals.Available = false;
    }

    private void ApplyWardrobeVisibility(ViewportWardrobeVisibility visibility)
    {
        SetViewportWardrobeVisibility(visibility);
        viewportShowGrooms.Checked = EffectiveWardrobeVisibility.HasFlag(ViewportWardrobeVisibility.Grooms);
        viewportShowClothing.Checked = EffectiveWardrobeVisibility.HasFlag(ViewportWardrobeVisibility.Clothing);
        animationPanel.SetWardrobeVisibility(visibility);
        RefreshEmbeddedWorkspace();
    }
}
