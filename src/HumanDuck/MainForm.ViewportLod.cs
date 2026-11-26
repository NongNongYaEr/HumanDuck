namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly ToolStripDropDownButton viewportLod = new("LOD 0")
    {
        Name = "viewportLod", Enabled = false
    };
    private readonly ToolStripMenuItem viewportAlwaysUseHairCards = new("始终使用毛发卡片")
    {
        Name = "viewportAlwaysUseHairCards",
        ToolTipText = "匹配本机资源的睫毛和 LOD 0 下长度为 0.40 的同拓扑自然眉使用卡片。"
    };
    private int preferredViewportLod, renderedViewportLod;

    private bool HasSelectableViewportLod => markingAnchor is null && !showOriginalCharacter &&
        dna?.Metadata.LodCount > 1 && (fitComparison is null || reviewViewRequested == LatestFitView);

    private bool CanChooseViewportLod => (CanImport || CanChooseAnimationLod) && HasSelectableViewportLod &&
        !(RequireUnrealViewport && EmbeddedShapeCounts.Deformed);

    private bool CanChooseAnimationLod => animationSession is { Resetting: false } && worker is not null &&
        !busy && !closing && !viewportFailed;

    private int RequestedViewportLod => CanChooseViewportLod
        ? Math.Min(preferredViewportLod, dna!.Metadata.LodCount - 1) : 0;

    private int AnimationViewportLod(AnimationSession session) => HasSelectableViewportLod
        ? Math.Min(preferredViewportLod, session.Head.Metadata.LodCount - 1) : 0;

    private int PresentedViewportLod => worker is not { } view ? 0 : animationSession is not null
        ? view.RenderedScene.FaceRig?.Lod ?? 0
        : !ReferenceEquals(view.VisibleScene, view.RenderedScene) ? renderedViewportLod : 0;

    private void WireViewportLod()
    {
        for (int i = 0; i < 8; i++)
        {
            int level = i;
            var item = new ToolStripMenuItem($"LOD {level}") { Name = $"viewportLod{level}" };
            item.Click += (_, _) =>
            {
                if (!CanChooseViewportLod || level >= dna!.Metadata.LodCount || preferredViewportLod == level)
                    return;
                preferredViewportLod = level;
                if (animationSession is { } animation)
                    ChangeAnimationLod(animation);
                else
                    SchedulePreview();
            };
            viewportLod.DropDownItems.Add(item);
        }
        viewportAlwaysUseHairCards.Click += (_, _) => ApplyViewportDisplay(viewportDisplaySettings with
            { AlwaysUseHairCards = !viewportDisplaySettings.AlwaysUseHairCards });
        viewportLod.DropDownItems.AddRange([new ToolStripSeparator(), viewportAlwaysUseHairCards]);
        StyleMenu(viewportLod);
        UpdateViewportLodControls();
    }

    private void UpdateViewportLodControls()
    {
        bool lodAvailable = CanChooseViewportLod;
        viewportAlwaysUseHairCards.Enabled = dna is not null && HasViewportScene;
        viewportAlwaysUseHairCards.Checked = viewportDisplaySettings.AlwaysUseHairCards;
        viewportLod.Enabled = lodAvailable || viewportAlwaysUseHairCards.Enabled;
        bool shapeLod = RequireUnrealViewport && EmbeddedShapeCounts.Deformed;
        viewportLod.ToolTipText = shapeLod ? "当前形变使用 LOD 0 查看完整细节。" :
            lodAvailable ? "切换 DNA 原生细节级别。整人预览使用对应的身体级别。" :
            "编辑工具和原始网格对照使用完整细节。";
        int level = shapeLod ? 0 : PresentedViewportLod;
        viewportLod.Text = $"LOD {level}";
        int count = dna?.Metadata.LodCount ?? 0;
        for (int i = 0; i < 8; i++)
        {
            var item = (ToolStripMenuItem)viewportLod.DropDownItems[i];
            item.Enabled = lodAvailable && i < count;
            item.Checked = i == level;
        }
    }
}
