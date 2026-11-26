using System.Drawing;
using System.Drawing.Drawing2D;

namespace HumanDuck;

internal enum FusionBodyView { Front, Left, Right, Rear }

internal sealed class FusionPanel : UserControl
{
    internal FusionPresetBoard PresetBoard { get; } = new();
    private readonly Button apply = StudioStyle.Button("应用融合", primary: true);
    private readonly Control[] previewControls;
    private readonly FusionWeight body = new("fusionBody", "身体 A/B 快调");
    private readonly Label family = StudioStyle.Label("头部融合点 · 按住展开影响圈", StudioStyle.Muted);
    private readonly Label pointName = StudioStyle.Label("在结果视口拖动融合点", StudioStyle.Text);
    private readonly FusionReadout pointWeights = new(StudioStyle.Muted);
    private readonly Button resetPoint = StudioStyle.Button("重置该点");
    private readonly Button undo = StudioStyle.Button("撤销");
    private readonly Button redo = StudioStyle.Button("重做");
    private readonly CheckBox comparison = new StudioCheckBox() { Text = "并排对照 A、B", AutoSize = true,
        ForeColor = StudioStyle.Text, Margin = Padding.Empty };
    private readonly CheckBox symmetry = new StudioCheckBox() { Name = "fusionSymmetry", Text = "左右对称", Checked = true, AutoSize = true,
        ForeColor = StudioStyle.Text, Margin = new Padding(0, 5, 12, 4) };
    private readonly NumericUpDown pointSize = new() { Minimum = 3, Maximum = 12, Value = 5, Width = 48,
        AccessibleName = "融合点大小" };
    private readonly ComboBox headView = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 113,
        AccessibleName = "头部观察角度" };
    private readonly ComboBox bodyView = new() { Name = "fusionBodyView", DropDownStyle = ComboBoxStyle.DropDownList, Width = 113,
        AccessibleName = "身体观察角度" };
    private readonly ComboBox headBlendMode = BlendModeChoice("fusionHeadBlendMode", "头部融合模式");
    private readonly ComboBox bodyBlendMode = BlendModeChoice("fusionBodyBlendMode", "身体融合模式");
    private readonly Label pointHelp = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Label viewLabel = StudioStyle.Label("观察角度", StudioStyle.Muted);
    private readonly BodyParameterScroller scroll;
    private FusionRatios ratios = new(50, 50);
    private FusionFraming framing = FusionFraming.Face;
    private FusionRatios? bodyScrubBefore;
    private FusionBlendMode bodyScrubMode;
    private bool canUseThirdBody;
    private bool hasThird;
    private bool setting;
    internal event Action? RatiosChanged, ApplyRequested, CancelRequested, ResetPointRequested, ResetFaceRequested, ResetBodyRequested;
    internal event Action<bool>? HistoryRequested;
    internal event Action<bool>? ComparisonChanged;
    internal event Action? ManipulatorChanged, BlendModeChanged;
    internal event Action<FusionRatios>? BodyWeightEditCompleted;
    internal event Action<bool>? BodyScrubbingChanged;
    internal event Action<FusionHeadView>? HeadViewRequested;
    internal event Action<FusionBodyView>? BodyViewRequested;
    internal bool Symmetric => symmetry.Checked;
    internal int PointRadius => (int)pointSize.Value;
    internal FusionRatios Ratios => ratios;
    internal FusionBlendMode HeadBlendMode => (FusionBlendMode)headBlendMode.SelectedIndex;
    internal FusionBlendMode BodyBlendMode => (FusionBlendMode)bodyBlendMode.SelectedIndex;
    internal bool BodyWeightEditing => bodyScrubBefore.HasValue;

    internal void SetBlendMode(bool body, FusionBlendMode mode) =>
        (body ? bodyBlendMode : headBlendMode).SelectedIndex = (int)mode;

    internal void SetComparisonAvailable(bool available)
    {
        if (!available)
            comparison.Checked = false;
        comparison.Enabled = available;
        comparison.AccessibleDescription = available ? null : "当前 Lumen 视口支持查看融合结果。A、B 并排预览需要 UE 多视口。";
    }

    internal FusionPanel()
    {
        Dock = DockStyle.Fill;
        BackColor = StudioStyle.Surface;
        ForeColor = StudioStyle.Text;
        var layout = new PaneWidthStack { AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Padding = new Padding(12, 5, 6, 8) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Add(PresetBoard, 8);
        var parameters = StudioStyle.Heading("操控参数", 10);
        parameters.Name = "fusionParametersHeading";
        Add(parameters, 4);
        Add(family, 8);
        var manipulators = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        var sizeLabel = StudioStyle.Label("点位大小", StudioStyle.Muted);
        sizeLabel.Margin = new Padding(0, 5, 5, 0);
        StudioStyle.Input(pointSize);
        manipulators.Controls.AddRange([symmetry, sizeLabel, pointSize]);
        Add(manipulators, 4);
        StudioStyle.Input(headView);
        StudioStyle.Input(bodyView);
        headView.Items.AddRange(["正面", "左侧", "右侧", "后方", "头顶", "下颌仰视"]);
        headView.SelectedIndex = 0;
        bodyView.Items.AddRange(["正面", "左侧", "右侧", "后方"]);
        bodyView.SelectedIndex = 0;
        bodyView.Visible = false;
        var viewRow = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        viewLabel.Margin = new Padding(0, 6, 6, 0);
        viewRow.Controls.AddRange([viewLabel, headView, bodyView]);
        Add(viewRow, 9);
        var modeRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2,
            BackColor = StudioStyle.Raised, Padding = new Padding(8, 5, 8, 8) };
        modeRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        modeRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        modeRow.Controls.Add(StudioStyle.Label("头部融合模式", StudioStyle.Text), 0, 0);
        modeRow.Controls.Add(StudioStyle.Label("身体融合模式", StudioStyle.Text), 1, 0);
        modeRow.Controls.Add(headBlendMode, 0, 1);
        modeRow.Controls.Add(bodyBlendMode, 1, 1);
        Add(modeRow, 8);
        var point = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill,
            BackColor = StudioStyle.Raised, Padding = new Padding(8), ColumnCount = 1 };
        resetPoint.Name = "fusionResetPoint";
        var resets = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 0) };
        resets.Controls.Add(resetPoint);
        point.Controls.Add(pointName);
        point.Controls.Add(pointWeights);
        point.Controls.Add(resets);
        Add(point, 8);
        undo.Name = "fusionUndo";
        redo.Name = "fusionRedo";
        undo.AccessibleDescription = "撤销上一次头身融合编辑，Ctrl+Z";
        redo.AccessibleDescription = "重做头身融合编辑，Ctrl+Y";
        HintPoint(null);
        Add(pointHelp, 14);
        Add(body, 8);
        Add(comparison, 12);

        previewControls = [parameters, family, manipulators, viewRow, modeRow, point, pointHelp, body, comparison];
        var close = StudioStyle.Button("取消融合");
        apply.Name = "fusionApply";
        close.Name = "fusionCancel";
        var actions = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = LogicalToDeviceUnits(51),
            ColumnCount = 4, RowCount = 1, Margin = Padding.Empty,
            BackColor = StudioStyle.Raised, Padding = new Padding(12, 8, 6, 7) };
        foreach (int width in new[] { 17, 17, 41, 25 })
            actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, width));
        Button[] commands = [undo, redo, apply, close];
        for (int index = 0; index < commands.Length; index++)
        {
            var button = commands[index];
            button.AutoSize = false;
            button.Padding = Padding.Empty;
            button.Dock = DockStyle.Fill;
            button.Margin = new Padding(0, 0, 5, 0);
            actions.Controls.Add(button, index, 0);
        }
        scroll = new BodyParameterScroller(layout) { Name = "fusionScroll", AccessibleName = "混合属性" };
        Controls.Add(scroll);
        Controls.Add(actions);
        RevealOnFocus(layout);
        SetPreviewReady(false);
        body.ValueChanged += ChangeBodyWeight;
        body.ScrubStarted += () =>
        {
            bodyScrubBefore = ratios;
            bodyScrubMode = BodyBlendMode;
            BodyScrubbingChanged?.Invoke(true);
        };
        body.ScrubCompleted += () =>
        {
            var before = bodyScrubBefore;
            bodyScrubBefore = null;
            if (before is { } value && value != ratios)
                BodyWeightEditCompleted?.Invoke(value);
            BodyScrubbingChanged?.Invoke(false);
        };
        resetPoint.Click += (_, _) => ResetPointRequested?.Invoke();
        PresetBoard.ResetHeadRequested += () => ResetFaceRequested?.Invoke();
        PresetBoard.ResetBodyRequested += () => ResetBodyRequested?.Invoke();
        undo.Click += (_, _) => HistoryRequested?.Invoke(false);
        redo.Click += (_, _) => HistoryRequested?.Invoke(true);
        comparison.CheckedChanged += (_, _) => ComparisonChanged?.Invoke(comparison.Checked);
        symmetry.CheckedChanged += (_, _) => ManipulatorChanged?.Invoke();
        pointSize.ValueChanged += (_, _) => ManipulatorChanged?.Invoke();
        headView.SelectionChangeCommitted += (_, _) => HeadViewRequested?.Invoke((FusionHeadView)headView.SelectedIndex);
        bodyView.SelectionChangeCommitted += (_, _) => BodyViewRequested?.Invoke((FusionBodyView)bodyView.SelectedIndex);
        headBlendMode.SelectedIndexChanged += (_, _) => RefreshBlendModes();
        bodyBlendMode.SelectedIndexChanged += (_, _) => RefreshBlendModes();
        apply.Click += (_, _) => ApplyRequested?.Invoke();
        close.Click += (_, _) => CancelRequested?.Invoke();

        void Add(Control control, int space)
        {
            control.Margin = new Padding(0, 0, 0, space);
            layout.Controls.Add(control, 0, layout.RowCount++);
        }

        void RevealOnFocus(Control control)
        {
            if (control.TabStop && control is not (Panel or Label))
                control.Enter += (_, _) => scroll.Reveal(control);
            foreach (Control child in control.Controls)
                RevealOnFocus(child);
        }
    }

    private static ComboBox BlendModeChoice(string name, string accessibleName)
    {
        var choice = new ComboBox { Name = name, AccessibleName = accessibleName, DropDownStyle = ComboBoxStyle.DropDownList,
            Dock = DockStyle.Fill, Margin = new Padding(0, 4, 6, 0) };
        choice.Items.AddRange(["形状与骨架", "仅形状", "仅骨架"]);
        choice.SelectedIndex = (int)FusionBlendMode.Both;
        StudioStyle.Input(choice);
        return choice;
    }

    internal void SetPreviewReady(bool ready)
    {
        foreach (var control in previewControls)
            control.Visible = ready;
        body.Visible = ready && ratios.Palette is null;
        undo.Visible = redo.Visible = ready;
        if (!ready)
            scroll.ScrollToStart();
        apply.Enabled = ready;
        PresetBoard.SetPreviewReady(ready);
    }

    internal void Start(string? third, bool supportsThirdBody, FusionRatios initial, FusionFraming view)
    {
        comparison.Checked = false;
        headView.SelectedIndex = 0;
        bodyView.SelectedIndex = 0;
        setting = true;
        headBlendMode.SelectedIndex = bodyBlendMode.SelectedIndex = (int)FusionBlendMode.Both;
        setting = false;
        ShowFraming(view);
        ReplaceSources(third, supportsThirdBody, initial);
    }

    internal void ReplaceSources(string? third, bool supportsThirdBody, FusionRatios initial)
    {
        hasThird = third is not null;
        canUseThirdBody = supportsThirdBody;
        ratios = initial;
        body.Visible = initial.Palette is null;
        bodyScrubBefore = null;
        DisplayBodyWeight();
        HintPoint(null);
        SelectPoint(null);
        SetHistory(false, false);
    }

    internal void ShowFraming(FusionFraming view)
    {
        framing = view;
        if (view != FusionFraming.Neck)
            PresetBoard.ShowFraming(view == FusionFraming.Whole);
        headView.Visible = view == FusionFraming.Face;
        bodyView.Visible = view == FusionFraming.Whole;
        viewLabel.Visible = view != FusionFraming.Neck;
        family.Text = view switch
        {
            FusionFraming.Whole => $"{FusionFace.Count} 个头部点 · {FusionBody.Count} 个身体点",
            FusionFraming.Face => $"{FusionFace.Count} 个头部融合点 · 按住展开影响圈",
            _ => "头颈接缝检查"
        };
        HintPoint(null);
    }

    internal void ShowBodyView(FusionBodyView view) => bodyView.SelectedIndex = (int)view;

    internal void SetHistory(bool canUndo, bool canRedo)
    {
        undo.Visible = redo.Visible = apply.Enabled || canUndo || canRedo;
        undo.Enabled = canUndo;
        redo.Enabled = canRedo;
    }

    internal void SetRatios(FusionRatios next)
    {
        if (ratios == next)
            return;
        ratios = next;
        DisplayBodyWeight();
        RatiosChanged?.Invoke();
    }

    private void DisplayBodyWeight()
    {
        bool prior = setting;
        setting = true;
        var mode = BodyWeightEditing ? bodyScrubMode : BodyBlendMode;
        var primary = ratios.ForMode(mode).BodyMix;
        var skeleton = ratios.ForMode(FusionBlendMode.Skeleton).BodyMix;
        body.SetMix(primary, mode == FusionBlendMode.Both && primary != skeleton ? skeleton : null);
        setting = prior;
    }

    private void ChangeBodyWeight()
    {
        if (setting)
            return;
        var before = ratios;
        int value = body.Value;
        var mode = BodyWeightEditing ? bodyScrubMode : BodyBlendMode;
        SetRatios(before.EditTracks(mode, track => track with { Body = value, ThirdBody = 0 }));
        if (!BodyWeightEditing && before != ratios)
            BodyWeightEditCompleted?.Invoke(before);
    }

    private void RefreshBlendModes()
    {
        if (setting)
            return;
        DisplayBodyWeight();
        BlendModeChanged?.Invoke();
    }

    internal void SelectPoint(FusionHandle? region, FusionDragScope scope = FusionDragScope.Point)
    {
        bool bodyPoint = region?.Body.HasValue == true || region is null && framing == FusionFraming.Whole;
        var mode = bodyPoint ? BodyBlendMode : HeadBlendMode;
        if (ratios.Palette is { } palette)
        {
            resetPoint.Enabled = region is { } handle && scope == FusionDragScope.Point &&
                (palette.ForMode(mode).HasOverride(handle) ||
                mode == FusionBlendMode.Both && palette.ForMode(FusionBlendMode.Skeleton).HasOverride(handle));
            pointName.Text = region?.Name ?? "在结果视口选择融合点";
            pointWeights.Text = "各来源配比见视口右侧";
            return;
        }
        var primary = ratios.ForMode(mode);
        var skeleton = ratios.ForMode(FusionBlendMode.Skeleton);
        resetPoint.Enabled = region is { } point && scope == FusionDragScope.Point &&
            (NeedsReset(point, primary) || mode == FusionBlendMode.Both && NeedsReset(point, skeleton));
        if (region is not { } selected)
        {
            pointName.Text = framing == FusionFraming.Neck ? "检查头颈接缝" : "在结果视口拖动融合点";
            pointWeights.Text = framing == FusionFraming.Neck ? "切回五官或整身继续编辑" : TrackWeights(bodyPoint, null, false);
            return;
        }
        pointName.Text = scope switch
        {
            FusionDragScope.Both => "头部与身体",
            FusionDragScope.Family => bodyPoint ? "整个身体" : "整个头部",
            _ => selected.Name
        };
        pointWeights.Text = scope == FusionDragScope.Both ? $"{TrackWeights(false, null, true)}\n{TrackWeights(true, null, true)}" :
            TrackWeights(bodyPoint, scope == FusionDragScope.Point ? selected : null, false);

        bool NeedsReset(FusionHandle handle, FusionRatios track) => handle.Mix(track) != handle.Base(track) ||
            Symmetric && handle.Mirror().Mix(track) != handle.Base(track);

        string TrackWeights(bool forBody, FusionHandle? handle, bool includeFamily)
        {
            var chosenMode = forBody ? BodyBlendMode : HeadBlendMode;
            var selectedTrack = ratios.ForMode(chosenMode);
            var selectedMix = handle?.Mix(selectedTrack) ?? (forBody ? selectedTrack.BodyMix : selectedTrack.FaceMix);
            var skeletonMix = handle?.Mix(skeleton) ?? (forBody ? skeleton.BodyMix : skeleton.FaceMix);
            bool showThird = hasThird && (!forBody || canUseThirdBody);
            string prefix = includeFamily ? (forBody ? "身体 " : "头部 ") : "";
            if (chosenMode == FusionBlendMode.Both && selectedMix != skeletonMix)
                return $"{prefix}形状  {Weights(selectedMix, showThird)}\n{prefix}骨架  {Weights(skeletonMix, showThird)}";
            string track = chosenMode switch { FusionBlendMode.Shape => "形状  ", FusionBlendMode.Skeleton => "骨架  ", _ => "" };
            return prefix + track + Weights(selectedMix, showThird);
        }

        static string Weights(FusionMix value, bool showThird) => $"A {value.First}%   ·   B {value.Second}%" +
            (showThird ? $"   ·   C {value.Third}%" : "");
    }

    internal void HintPoint(FusionHandle? hovered)
    {
        if (framing == FusionFraming.Neck)
        {
            pointHelp.Text = "中键环绕 · 滚轮缩放";
            return;
        }
        string scope = hovered is { } selected ? (selected.Body.HasValue ? "整个身体" : "整个头部") :
            framing == FusionFraming.Whole ? "所选点所属的头部或身体" : "整个头部";
        string prefix = hovered is { } point ? point.Name + "  ·  " : "";
        string fallback = framing == FusionFraming.Whole && hasThird && !canUseThirdBody ? "\nC 仅参与头部" : "";
        pointHelp.Text = $"{prefix}Shift 拖动{scope}\nShift+Ctrl 拖动头身  ·  Esc 撤回{fallback}";
    }

}

// Percentages change on every pointer move. Only a change in line height needs a parent layout.
internal sealed class FusionReadout : Label
{
    internal FusionReadout(Color color)
    {
        ForeColor = color;
        Margin = Padding.Empty;
        Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        UseMnemonic = false;
        FitHeight();
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        FitHeight();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        FitHeight();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        FitHeight();
    }

    private void FitHeight()
    {
        if (Width <= 0) return;
        int height = Math.Max(Font.Height, GetPreferredSize(new Size(Width, 0)).Height);
        if (Height != height) Height = height;
    }
}

internal sealed class FusionWeight : TableLayoutPanel
{
    private readonly FusionScrubber rail;
    private readonly NumericUpDown percent;
    private readonly FusionReadout first = new(StudioStyle.First);
    private readonly FusionReadout second = new(StudioStyle.Second);
    internal event Action? ValueChanged, ScrubStarted, ScrubCompleted;
    internal int Value => rail.Value;

    internal FusionWeight(string name, string title)
    {
        Dock = DockStyle.Fill;
        AutoSize = true;
        BackColor = StudioStyle.Raised;
        Padding = new Padding(8);
        ColumnCount = 4;
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 53));
        ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var label = StudioStyle.Label(title, StudioStyle.Text);
        label.Anchor = AnchorStyles.Left;
        Controls.Add(label, 0, 0);
        SetColumnSpan(label, 2);
        percent = new NumericUpDown { Name = name + "Percent", AccessibleName = title + "中人物 B 的百分比",
            Minimum = 0, Maximum = 100, Value = 50, Dock = DockStyle.Fill, TextAlign = HorizontalAlignment.Right,
            BackColor = StudioStyle.Surface, ForeColor = StudioStyle.Text, Margin = Padding.Empty };
        Controls.Add(percent, 2, 0);
        var unit = StudioStyle.Label("%", StudioStyle.Muted);
        unit.Anchor = AnchorStyles.Left;
        unit.Margin = new Padding(3, 0, 0, 0);
        Controls.Add(unit, 3, 0);
        rail = new FusionScrubber { Name = name, AccessibleName = title + "融合权重", Dock = DockStyle.Fill,
            Height = 28, Margin = new Padding(0, 4, 0, 2) };
        Controls.Add(rail, 0, 1);
        SetColumnSpan(rail, 4);
        Controls.Add(first, 0, 2);
        second.TextAlign = ContentAlignment.TopRight;
        Controls.Add(second, 1, 2);
        SetColumnSpan(second, 3);
        rail.ValueChanged += (_, _) =>
        {
            percent.Value = rail.Value;
            ValueChanged?.Invoke();
        };
        rail.ScrubStarted += () => ScrubStarted?.Invoke();
        rail.ScrubCompleted += () => ScrubCompleted?.Invoke();
        percent.ValueChanged += (_, _) => rail.Value = (int)percent.Value;
    }

    internal void SetMix(FusionMix mix, FusionMix? skeleton)
    {
        rail.Value = mix.Second;
        first.Text = skeleton is null ? $"A  {mix.First}%" : "形状 / 骨架";
        second.Text = skeleton is { } other ? $"B  {mix.Second}% / {other.Second}%" :
            mix.Third > 0 ? $"B  {mix.Second}%   ·   C  {mix.Third}%" : $"B  {mix.Second}%";
    }
}

internal sealed class FusionScrubber : Control
{
    internal Color? FillColor { get; init; }
    private int value = 50;
    private bool scrubbing;
    internal event EventHandler? ValueChanged;
    internal event Action? ScrubStarted, ScrubCompleted;
    internal int Value
    {
        get => value;
        set
        {
            int next = Math.Clamp(value, 0, 100);
            if (next == this.value)
                return;
            this.value = next;
            Invalidate();
            AccessibilityNotifyClients(AccessibleEvents.ValueChange, -1);
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    internal FusionScrubber()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
            ControlStyles.Selectable, true);
        TabStop = true;
        Cursor = Cursors.SizeWE;
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new ScrubberAccessibleObject(this);

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float y = ClientSize.Height / 2f;
        float x = Start + Span * Value / 100f;
        if (FillColor is { } tint)
        {
            using var line = new Pen(StudioStyle.Border, LogicalToDeviceUnits(4)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(line, Start, y, Start + Span, y);
            line.Color = Enabled ? tint : StudioStyle.Quiet;
            if (Value > 0) g.DrawLine(line, Start, y, x, y);
        }
        else
        {
            using var gradient = new LinearGradientBrush(new PointF(Start, y), new PointF(Start + Span, y),
                StudioStyle.First, StudioStyle.Second);
            using var line = new Pen(gradient, LogicalToDeviceUnits(3)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(line, Start, y, Start + Span, y);
        }
        int radius = LogicalToDeviceUnits((Focused || Capture ? 7 : 6) - (FillColor.HasValue ? 1 : 0));
        using var edge = new SolidBrush(StudioStyle.Surface);
        using var thumb = new SolidBrush(!Enabled ? StudioStyle.Quiet : Capture ? FillColor ?? StudioStyle.Accent : StudioStyle.Text);
        g.FillEllipse(edge, x - radius - 2, y - radius - 2, 2 * radius + 4, 2 * radius + 4);
        g.FillEllipse(thumb, x - radius, y - radius, 2 * radius, 2 * radius);
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(g, ClientRectangle);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left)
            return;
        Focus();
        scrubbing = true;
        ScrubStarted?.Invoke();
        Capture = true;
        SetFrom(e.X);
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Capture && scrubbing)
            SetFrom(e.X);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || !scrubbing)
            return;
        SetFrom(e.X);
        Capture = false;
        CompleteScrub();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture)
            CompleteScrub();
        Invalidate();
    }

    private void CompleteScrub()
    {
        if (!scrubbing)
            return;
        scrubbing = false;
        ScrubCompleted?.Invoke();
    }

    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Left or Keys.Right or Keys.Home or Keys.End || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        int step = e.Shift ? 10 : 1;
        int? next = e.KeyCode switch
        {
            Keys.Left => Value - step, Keys.Right => Value + step, Keys.Home => 0, Keys.End => 100, _ => null
        };
        if (next.HasValue)
        {
            Value = next.Value;
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    private int Start => LogicalToDeviceUnits(9);
    private int Span => Math.Max(1, ClientSize.Width - 2 * Start);
    private void SetFrom(int x) => Value = (int)Math.Round((x - Start) * 100.0 / Span);

    private sealed class ScrubberAccessibleObject(FusionScrubber owner) : ControlAccessibleObject(owner)
    {
        public override AccessibleRole Role => AccessibleRole.Slider;
        public override string? Value => $"{owner.Value}%";
    }
}

