namespace HumanDuck;

internal sealed partial class MainForm
{
    private readonly ToolStripDropDownButton viewportFraming = new("取景")
    {
        Name = "viewportFraming", ToolTipText = "切换视口相机取景", Enabled = false
    };
    private readonly Dictionary<CharacterViewportFrame, ToolStripMenuItem> viewportFrames = [];
    private readonly ViewportLensPanel viewportLensPanel = new();
    private readonly Dictionary<float, RadioButton> viewportLensPresets = [];
    private readonly ToolStripMenuItem viewportLensAutomatic = new("自适应取景") { Name = "viewportLensAutomatic" };
    private CharacterViewportFrame? lastViewportFrame;
    private Camera lastViewportFrameCamera;
    private CameraLens viewportLens;

    private void WireViewportFraming()
    {
        viewportFraming.DropDownItems.Add(new ToolStripLabel("取景范围"));
        foreach (var (frame, label) in new[]
        {
            (CharacterViewportFrame.Face, "脸部"), (CharacterViewportFrame.Body, "整身"),
            (CharacterViewportFrame.Far, "远景"), (CharacterViewportFrame.Hands, "双手"),
            (CharacterViewportFrame.Feet, "双脚")
        })
        {
            var item = new ToolStripMenuItem(label) { Name = $"viewportFrame{frame}" };
            item.Click += (_, _) => _ = SetViewportFramingAsync(frame);
            viewportFrames.Add(frame, item);
            viewportFraming.DropDownItems.Add(item);
        }
        int menuWidth = LogicalToDeviceUnits(245);
        var lenses = new TableLayoutPanel { Name = "viewportLensPresets", ColumnCount = 3, RowCount = 1,
            BackColor = StudioStyle.Surface, Padding = new Padding(8, 2, 8, 2) };
        lenses.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        foreach (float millimeters in new[] { 35f, 50f, 100f })
        {
            var item = StudioStyle.Choice($"{millimeters:0}mm", false);
            item.Name = $"viewportLens{millimeters:0}";
            item.AccessibleName = $"焦距 {millimeters:0} 毫米";
            item.Dock = DockStyle.Fill;
            item.AutoSize = false;
            item.AutoCheck = false;
            item.Padding = Padding.Empty;
            item.Click += (_, _) => SetViewportLens(CameraLens.FromFocalLength(millimeters));
            viewportLensPresets.Add(millimeters, item);
            lenses.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 1));
            lenses.Controls.Add(item);
        }
        viewportLensPanel.LensChanged += SetViewportLens;
        viewportLensPanel.ClippingChanged += clipping => ApplyViewportLens(viewportLens.WithClipping(clipping));
        var reset = new ToolStripMenuItem("恢复 UE 默认镜头") { Name = "viewportLensReset" };
        reset.Click += (_, _) => ApplyViewportLens(CameraLens.UeDefault);
        viewportLensAutomatic.Click += (_, _) => SetViewportLens(default);
        WireViewportBookmarks();
        viewportFraming.DropDownItems.AddRange([toggleCharacter, new ToolStripSeparator(), new ToolStripLabel("镜头预置"),
            Host(lenses, "viewportLensPresetsHost", 31), new ToolStripLabel("镜头参数"),
            Host(viewportLensPanel, "viewportLensSettingsHost", 174), reset, viewportLensAutomatic,
            new ToolStripSeparator(), viewportBookmarkMenu]);
        StyleMenu(viewportFraming);
        viewportFraming.DropDownOpening += (_, _) =>
        {
            viewportLensPanel.ShowLens(viewportLens, ViewSize, camera.ClipPlanes);
            UpdateViewportFraming();
        };

        ToolStripControlHost Host(Control control, string name, int height) => new(control)
        {
            Name = name, AutoSize = false, Size = new Size(menuWidth, LogicalToDeviceUnits(height)),
            Margin = Padding.Empty, Padding = Padding.Empty
        };
    }

    private DnaDocument? ViewportBodyRig => fusionEditor?.Data.BodyRig ??
        (showOriginalCharacter ? null : wholeCharacter?.Body);

    private bool CanFrameViewport => HasViewportScene && worker is not null && !busy && !uploading && !closing &&
        !viewportFailed && fusionDrag is null && headDrag is null && markingAnchor is null;

    private bool CanShowBodyForFraming => CanImport && !importFitInspection && !showWholeCharacter && wholeCharacter is not null && dna is not null;

    private void UpdateViewportFraming()
    {
        viewportFraming.Enabled = CanFrameViewport;
        viewportSpeed.Enabled = viewportFraming.Enabled;
        toggleCharacter.Available = wholeCharacter is not null;
        toggleCharacter.Enabled = viewportFraming.Enabled && CanImport && markingAnchor is null && !importFitInspection;
        toggleCharacter.Text = showWholeCharacter ? "仅显示头部" : "显示头身";
        UpdateViewportDisplayAvailability();
        bool limbs = ViewportBodyRig is not null && (CanShowBodyForFraming || EmbeddedGeometryInput is { } visible &&
            CharacterViewFraming.HasBody(visible));
        foreach (var (frame, item) in viewportFrames)
        {
            item.Enabled = viewportFraming.Enabled && (frame is not (CharacterViewportFrame.Hands or CharacterViewportFrame.Feet) || limbs);
            item.Checked = frame == lastViewportFrame && camera == lastViewportFrameCamera && item.Enabled;
        }
        foreach (var (millimeters, item) in viewportLensPresets)
            item.Checked = !viewportLens.IsAutomatic && MathF.Abs(viewportLens.FocalLengthMm(ViewSize) - millimeters) < .01f;
        viewportLensAutomatic.Checked = viewportLens.IsAutomatic;
        viewportFraming.Text = lastViewportFrame is { } last && viewportFrames[last].Checked
            ? $"取景 · {viewportFrames[last].Text}" : "取景";
    }

    internal async Task SetViewportFramingAsync(CharacterViewportFrame frame)
    {
        if (!CanFrameViewport || !viewportFrames.ContainsKey(frame))
            return;
        if (frame != CharacterViewportFrame.Face && CanShowBodyForFraming)
            await SetWholeCharacterVisibleAsync(true);
        if (!CanFrameViewport || EmbeddedGeometryInput is not { } visible)
            return;
        try
        {
            if (!CharacterViewFraming.TryCreate(frame, visible, ViewportBodyRig, ViewSize, out var next, viewportLens, camera.MirrorX))
            {
                status.Text = "当前视图缺少这项取景所需的头身网格与绑定。";
                return;
            }
            lastViewportFrame = frame;
            if (fusionEditor is not null)
                SetFusionFraming(frame == CharacterViewportFrame.Face ? FusionFraming.Face : FusionFraming.Whole, next);
            else
            {
                camera = next;
                Draw();
            }
            lastViewportFrameCamera = camera;
            UpdateViewportFraming();
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException)
        {
            status.Text = $"切换取景失败 · {error.Message}";
        }
    }

    internal void SetViewportLens(CameraLens lens) => ApplyViewportLens(lens.WithClipping(viewportLens.Clipping));

    private void ApplyViewportLens(CameraLens lens)
    {
        if (!CanFrameViewport || lens == viewportLens)
            return;
        bool framed = camera == lastViewportFrameCamera;
        viewportLens = lens;
        camera = camera with { Lens = lens };
        if (framed)
            lastViewportFrameCamera = camera;
        viewportLensPanel.ShowLens(lens, ViewSize, camera.ClipPlanes);
        UpdateViewportFraming();
        Draw();
    }
}
