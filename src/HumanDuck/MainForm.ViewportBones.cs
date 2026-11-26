namespace HumanDuck;

internal readonly record struct ViewportBoneOptions(bool Face, bool Body, float FaceSize = 1, float BodySize = 1)
{
    internal static ViewportBoneOptions Defaults => new(false, false);
    internal bool IsValid => float.IsFinite(FaceSize) && FaceSize is >= 0 and <= 1 &&
        float.IsFinite(BodySize) && BodySize is >= 0 and <= 1;
}

internal sealed partial class MainForm
{
    private readonly ToolStripDropDownButton viewportSkeleton = new("骨骼")
    {
        Name = "viewportSkeleton", Enabled = false, ToolTipText = "分别显示头部和身体的当前骨骼"
    };
    private readonly ToolStripMenuItem viewportFaceBones = new("显示骨骼") { Name = "viewportSkeletonFace" };
    private readonly ToolStripMenuItem viewportBodyBones = new("显示骨骼") { Name = "viewportSkeletonBody" };
    private readonly TrackBar viewportFaceBoneSize = BoneSizeSlider("Face", "头部骨骼大小");
    private readonly TrackBar viewportBodyBoneSize = BoneSizeSlider("Body", "身体骨骼大小");

    private static TrackBar BoneSizeSlider(string slot, string label) => new()
    {
        Name = "viewportSkeleton" + slot + "Size", AccessibleName = label, Minimum = 0, Maximum = 100,
        Value = 100, SmallChange = 1, LargeChange = 10, TickStyle = TickStyle.None,
        AutoSize = false, Size = new Size(154, 24)
    };

    private ViewportBoneOptions BoneSettings => viewportLighting.Bones ?? ViewportBoneOptions.Defaults;

    private void WireViewportBones()
    {
        viewportSkeleton.DropDownItems.AddRange([
            new ToolStripLabel("头部"), viewportFaceBones, SizeRow("Face", viewportFaceBoneSize),
            new ToolStripSeparator(),
            new ToolStripLabel("身体"), viewportBodyBones, SizeRow("Body", viewportBodyBoneSize)
        ]);
        viewportFaceBones.Click += (_, _) => UpdateBoneSettings(BoneSettings with { Face = !BoneSettings.Face });
        viewportBodyBones.Click += (_, _) => UpdateBoneSettings(BoneSettings with { Body = !BoneSettings.Body });
        viewportFaceBoneSize.ValueChanged += (_, _) =>
        {
            if (!settingViewportLight)
                UpdateBoneSettings(BoneSettings with { FaceSize = viewportFaceBoneSize.Value / 100f });
        };
        viewportBodyBoneSize.ValueChanged += (_, _) =>
        {
            if (!settingViewportLight)
                UpdateBoneSettings(BoneSettings with { BodySize = viewportBodyBoneSize.Value / 100f });
        };
        viewportSkeleton.DropDownOpening += (_, _) => RefreshViewportBoneControls();
        StyleMenu(viewportSkeleton);
        RefreshViewportBoneControls();

        static ToolStripControlHost SizeRow(string slot, TrackBar slider)
        {
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false,
                BackColor = StudioStyle.Raised, Padding = new Padding(7, 2, 7, 2) };
            var label = StudioStyle.Label("大小", StudioStyle.Text);
            label.Margin = new Padding(0, 5, 5, 0);
            row.Controls.AddRange([label, slider]);
            return new(row) { Name = "viewportSkeleton" + slot + "SizeHost" };
        }
    }

    private bool NeedsFusionBoneBinding(Scene? preview) =>
        BoneSettings.Face && preview?.FaceRig is null || BoneSettings.Body && preview?.BodyRig is null;

    private void UpdateBoneSettings(ViewportBoneOptions options)
    {
        SetViewportLight(viewportLighting with { Bones = options == ViewportBoneOptions.Defaults ? null : options });
        if (NeedsFusionBoneBinding(worker?.RenderedScene))
            RequestSettledFusionLook();
    }

    private void RefreshViewportBoneControls()
    {
        var rendered = worker?.RenderedScene;
        var first = fusionReferenceA?.RenderedScene;
        var second = fusionReferenceB?.RenderedScene;
        viewportFaceBones.Enabled = rendered?.FaceRig is not null || first?.FaceRig is not null || second?.FaceRig is not null;
        viewportBodyBones.Enabled = rendered?.BodyRig is not null || first?.BodyRig is not null || second?.BodyRig is not null;
        viewportSkeleton.Enabled = !closing && !viewportFailed && (viewportFaceBones.Enabled || viewportBodyBones.Enabled);
        var options = BoneSettings;
        viewportFaceBones.Checked = options.Face;
        viewportBodyBones.Checked = options.Body;
        viewportSkeleton.DropDownItems["viewportSkeletonFaceSizeHost"]!.Available = viewportFaceBones.Enabled && options.Face;
        viewportSkeleton.DropDownItems["viewportSkeletonBodySizeHost"]!.Available = viewportBodyBones.Enabled && options.Body;
        settingViewportLight = true;
        viewportFaceBoneSize.Value = (int)MathF.Round(options.FaceSize * 100);
        viewportBodyBoneSize.Value = (int)MathF.Round(options.BodySize * 100);
        settingViewportLight = false;
    }
}
