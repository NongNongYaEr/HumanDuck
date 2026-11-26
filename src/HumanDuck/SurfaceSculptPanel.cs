namespace HumanDuck;

internal enum SculptArea { Auto, Head, Body }

internal sealed partial class SurfaceSculptPanel : UserControl
{
    private static readonly string[] PreviewPoseLabels = ["中性", "闭眼", "张嘴", "微笑", "转头屈肘", "半眨", "向上看", "向下看"];
    private SculptPreviewPose[] previewPoses = [];
    private readonly ComboBox area = new() { Name = "surfaceSculptArea", DropDownStyle = ComboBoxStyle.DropDownList,
        Dock = DockStyle.Fill, AccessibleName = "雕刻范围" };
    private readonly ComboBox mouthRegion = new() { Name = "surfaceSculptMouthRegion", DropDownStyle = ComboBoxStyle.DropDownList,
        AccessibleName = "口周选区" };
    private readonly ComboBox pose = new() { Name = "surfaceSculptPose", DropDownStyle = ComboBoxStyle.DropDownList,
        AccessibleName = "预览姿态" };
    private readonly ComboBox falloff = new() { Name = "surfaceSculptFalloff", DropDownStyle = ComboBoxStyle.DropDownList,
        AccessibleName = "笔刷影响范围" };
    private readonly BodyParameterValue radius = new("surfaceSculptRadius", "半径（mm）", 1, showMeasurement: false,
        dragModifiers: true);
    private readonly BodyParameterValue strength = new("surfaceSculptStrength", "强度", .05m, showMeasurement: false);
    private readonly BodyParameterValue hardness = new("surfaceSculptHardness", "边缘硬度", .05m, showMeasurement: false);
    private readonly CheckBox mirror = BodyParameterStyle.Toggle("X 左右对称", "surfaceSculptMirror", selected: true);
    private readonly CheckBox frontOnly = BodyParameterStyle.Toggle("可见面取样", "surfaceSculptFrontOnly", selected: true);
    private readonly CheckBox quickClay = BodyParameterStyle.Toggle("快速白模", "surfaceSculptQuickClay", selected: true);
    private readonly CheckBox compare = BodyParameterStyle.Toggle("编辑前", "surfaceSculptCompare");
    private readonly CheckBox mask = BodyParameterStyle.Toggle("显示遮罩", "surfaceSculptShowMask", selected: true);
    private readonly CheckBox protectRig = BodyParameterStyle.Toggle("保护唇眼与表情", "surfaceSculptProtectRig");
    private readonly CheckBox clothing = BodyParameterStyle.Toggle("隐藏衣物", "surfaceSculptHideClothing");
    private readonly Button clearMask = StudioStyle.Button("清除遮罩");
    private readonly Button invertMask = StudioStyle.Button("反转遮罩");
    private readonly Button undo = StudioStyle.Button("撤销");
    private readonly Button redo = StudioStyle.Button("重做");
    private readonly Button apply = StudioStyle.Button("生成绑定 DNA", primary: true);
    private readonly Button fitAttachments = StudioStyle.Button("眼口重新适配");
    private readonly Button saveDraft = StudioStyle.Button("保存雕刻稿…");
    private readonly Button cancel = StudioStyle.Button("退出雕刻");
    private readonly Button export = StudioStyle.Button("导出雕刻底稿…");
    private readonly Button import = StudioStyle.Button("读入雕刻文件…");
    private readonly Label message = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Label measurements = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Label radiusCaption = StudioStyle.Label("半径（mm）", StudioStyle.Text);
    private readonly Label strengthCaption = StudioStyle.Label("强度", StudioStyle.Text);
    private readonly Label hardnessCaption = StudioStyle.Label("边缘硬度", StudioStyle.Text);
    private readonly Label help = StudioStyle.Label("", StudioStyle.Muted);
    private readonly ToolTip tips = new();
    private readonly Control settings;
    private readonly Control brushSettings;
    private readonly Control textBrushTools;
    private readonly Control mouthRegionField;
    private readonly Control tools, mouthDepthTools, radiusField, hardnessField, falloffField;
    private readonly RadioButton grabButton;
    private readonly RadioButton rollButton;
    private readonly Dictionary<SculptBrush, RadioButton> brushButtonsByType = [];
    private SculptBrush brush;
    private (decimal Radius, decimal Strength, decimal Hardness) faceValues = (30, .65m, .35m);
    private (decimal Radius, decimal Strength, decimal Hardness) bodyValues = (65, .65m, .35m);
    private bool bodySelected, supportsLipSculpt;
    private SculptFalloff faceFalloff = SculptFalloff.Sphere, bodyFalloff = SculptFalloff.Surface;
    private (decimal Radius, decimal Strength, decimal Hardness) Values
    {
        get => bodySelected ? bodyValues : faceValues;
        set { if (bodySelected) bodyValues = value; else faceValues = value; }
    }
    private bool updating;

    internal event Action<SculptArea>? AreaRequested;
    internal event Action? MouthRegionChanged;
    internal event Action<bool>? ClothingRequested, CompareRequested, HistoryRequested;
    internal event Action<bool>? QuickClayRequested;
    internal event Action<int>? PoseRequested;
    internal event Action? BrushCursorChanged, ClearMaskRequested, InvertMaskRequested, ApplyRequested, CancelRequested,
        ExportRequested, ImportRequested, SaveDraftRequested, AttachmentFitRequested;
    internal bool ShowMask => mask.Checked;
    internal bool ProtectRig { get => protectRig.Checked; set => protectRig.Checked = value; }
    internal bool QuickClay => quickClay.Checked;
    internal SculptMouthRegion MouthRegion => supportsLipSculpt && Area != SculptArea.Body && mouthRegion.SelectedIndex > 0
        ? (SculptMouthRegion)mouthRegion.SelectedIndex : SculptMouthRegion.Auto;
    internal string? SelectedLip => MouthRegion switch
    {
        SculptMouthRegion.UpperLip => "上唇",
        SculptMouthRegion.LowerLip => "下唇",
        _ => null
    };
    internal string? SelectedMouthArea => MouthRegion == SculptMouthRegion.WholeMouth ? "整嘴" : SelectedLip;
    internal SculptArea Area => area.SelectedItem is string label ? label switch
    {
        "头部" => SculptArea.Head,
        "身体" => SculptArea.Body,
        _ => SculptArea.Auto
    } : SculptArea.Auto;

    internal SurfaceSculptPanel()
    {
        Name = "surfaceSculptPanel";
        BackColor = StudioStyle.Surface;
        ForeColor = StudioStyle.Text;
        Padding = new Padding(11, 4, 10, 9);
        Disposed += (_, _) => tips.Dispose();
        StudioStyle.Input(area);
        StudioStyle.Input(mouthRegion);
        StudioStyle.Input(pose);
        StudioStyle.Input(falloff);
        falloff.Items.AddRange(["沿表面", "球形", "沿视线投影"]);
        area.Items.AddRange(["自动（整人）", "头部", "身体"]);
        mouthRegion.Items.AddRange(["自动（按落点）", "上唇", "下唇", "整嘴"]);
        mouthRegion.SelectedIndex = 0;
        SetPreviewPoses(hasBody: false, poseIndex: 0);
        var brushButtons = Row();
        tools = brushButtons;
        grabButton = AddBrush(SculptBrush.Grab, "抓取");
        AddBrush(SculptBrush.ClayStrips, "黏土");
        AddBrush(SculptBrush.Smooth, "平滑");
        AddBrush(SculptBrush.Inflate, "鼓起");
        AddBrush(SculptBrush.Mask, "遮罩");
        rollButton = AddBrush(SculptBrush.Roll, "翻卷");
        AddBrush(SculptBrush.Nudge, "沿面推移");
        AddBrush(SculptBrush.FineCrease, "细褶皱");
        AddBrush(SculptBrush.Restore, "局部还原");
        var mouthDepthButton = StudioStyle.Choice("前后推拉", selected: true);
        mouthDepthButton.Name = "surfaceSculptBrushMouthDepth";
        mouthDepthTools = Row(mouthDepthButton);

        radius.SetRange(1, 600);
        strength.SetRange(.01m, 1);
        hardness.SetRange(0, 1);
        BindValue(radius, () => CurrentRadius, SetCurrentRadius, "笔刷半径");
        BindValue(strength, () => Values.Strength, value =>
        {
            if (Values.Strength == value)
                return;
            Values = Values with { Strength = value };
            ShowValues();
        }, "笔刷强度");
        BindValue(hardness, () => Values.Hardness, value =>
        {
            if (Values.Hardness == value)
                return;
            Values = Values with { Hardness = value };
            ShowValues();
            BrushCursorChanged?.Invoke();
        }, "笔刷边缘硬度");
        radiusCaption.Name = "surfaceSculptRadiusCaption";
        strengthCaption.Name = "surfaceSculptStrengthCaption";
        hardnessCaption.Name = "surfaceSculptHardnessCaption";
        help.Name = "surfaceSculptHelp";
        mouthRegionField = Field(StudioStyle.Label("口周选区", StudioStyle.Text), mouthRegion);
        radiusField = Field(radiusCaption, radius);
        hardnessField = Field(hardnessCaption, hardness);
        falloffField = Field(StudioStyle.Label("影响范围", StudioStyle.Text), falloff);
        var precision = BuildPrecisionSettings();
        textBrushTools = Column(tools, mouthDepthTools, radiusField, Field(strengthCaption, strength),
            hardnessField, Row(mirror, frontOnly, mask), protectRig, falloffField);
        var brushHelp = Column(help);
        brushHelp.Padding = new Padding(7, 2, 6, 2);
        brushHelp.BackColor = StudioStyle.Raised;
        brushHelp.Margin = new Padding(0, 3, 0, 4);
        brushSettings = Column(mouthRegionField, textBrushTools, brushHelp, Row(clearMask, invertMask), precision);
        var poseControls = Column(Field(StudioStyle.Label("范围", StudioStyle.Muted), area),
            Field(StudioStyle.Label("预览姿态", StudioStyle.Muted), pose), poseGrab, Row(quickClay, clothing, dentalPlacement),
            BuildDentalPlacement());
        poseControls.Margin = new Padding(0, 0, 0, 5);
        var sculptSettings = Column(poseControls, Divider(), brushSettings, measurements, Row(export, import));
        settings = sculptSettings;
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        scroll.HandleCreated += (_, _) => StudioStyle.ApplyNativeTheme(scroll);
        scroll.Controls.Add(sculptSettings);
        var footer = Column(Divider(), message, Row(compare, undo, redo), Row(saveDraft, cancel), Row(fitAttachments, apply));
        footer.Dock = DockStyle.Bottom;
        Controls.Add(scroll);
        Controls.Add(footer);

        foreach (var label in new[] { message, measurements, help })
            label.Margin = new Padding(0, 4, 0, 5);
        Resize += (_, _) =>
        {
            foreach (var label in new[] { message, measurements, help })
                label.MaximumSize = new Size(Math.Max(1, ClientSize.Width - Padding.Horizontal - 28), 0);
        };
        clearMask.Name = "surfaceSculptClearMask";
        invertMask.Name = "surfaceSculptInvertMask";
        message.Name = "surfaceSculptMessage";
        undo.Name = "surfaceSculptUndo";
        redo.Name = "surfaceSculptRedo";
        apply.Name = "surfaceSculptApply";
        fitAttachments.Name = "surfaceSculptFitAttachments";
        saveDraft.Name = "surfaceSculptSaveDraft";
        cancel.Name = "surfaceSculptCancel";
        export.Name = "surfaceSculptBlenderExport";
        import.Name = "surfaceSculptBlenderImport";
        area.SelectedIndexChanged += (_, _) =>
        {
            if (updating || area.SelectedIndex < 0)
                return;
            ShowMouthSettings();
            AreaRequested?.Invoke(Area);
        };
        mouthRegion.SelectedIndexChanged += (_, _) =>
        {
            if (updating || mouthRegion.SelectedIndex < 0)
                return;
            ShowMouthSettings();
            MouthRegionChanged?.Invoke();
        };
        pose.SelectedIndexChanged += (_, _) =>
        {
            if (!updating && pose.SelectedIndex >= 0)
                PoseRequested?.Invoke((int)previewPoses[pose.SelectedIndex]);
        };
        poseGrab.CheckedChanged += (_, _) => { if (!updating) PoseGrabRequested?.Invoke(); };
        tips.SetToolTip(poseGrab, "在当前姿态下抓取表面，位移回写到人物的中性形状。切回中性可应用。");
        falloff.SelectedIndexChanged += (_, _) =>
        {
            if (updating || falloff.SelectedIndex < 0)
                return;
            if (bodySelected)
                bodyFalloff = (SculptFalloff)falloff.SelectedIndex;
            else
                faceFalloff = (SculptFalloff)falloff.SelectedIndex;
            BrushCursorChanged?.Invoke();
        };
        clothing.CheckedChanged += (_, _) => { if (!updating) ClothingRequested?.Invoke(clothing.Checked); };
        compare.CheckedChanged += (_, _) => { if (!updating) CompareRequested?.Invoke(compare.Checked); };
        mask.CheckedChanged += (_, _) => BrushCursorChanged?.Invoke();
        mirror.CheckedChanged += (_, _) =>
        {
            ShowMirrorState();
            BrushCursorChanged?.Invoke();
        };
        frontOnly.CheckedChanged += (_, _) => BrushCursorChanged?.Invoke();
        protectRig.CheckedChanged += (_, _) => { if (!updating) AreaRequested?.Invoke(Area); };
        quickClay.CheckedChanged += (_, _) =>
        {
            clothing.Enabled = !QuickClay;
            if (!updating)
                QuickClayRequested?.Invoke(QuickClay);
        };
        clearMask.Click += (_, _) => ClearMaskRequested?.Invoke();
        invertMask.Click += (_, _) => InvertMaskRequested?.Invoke();
        undo.Click += (_, _) => HistoryRequested?.Invoke(false);
        redo.Click += (_, _) => HistoryRequested?.Invoke(true);
        apply.Click += (_, _) => ApplyRequested?.Invoke();
        fitAttachments.Click += (_, _) => AttachmentFitRequested?.Invoke();
        saveDraft.Click += (_, _) => SaveDraftRequested?.Invoke();
        cancel.Click += (_, _) => CancelRequested?.Invoke();
        export.Click += (_, _) => ExportRequested?.Invoke();
        import.Click += (_, _) => ImportRequested?.Invoke();
        tips.SetToolTip(radius, "左右拖动调半径，按 Ctrl 精调，单击可输入毫米。也可按 [ 或 ] 调整。");
        tips.SetToolTip(hardness, "低值使笔刷边缘过渡柔和，高值使变化更集中在笔刷范围内。");
        tips.SetToolTip(frontOnly, "从当前视角的可见面取样。自由抓取和弹性抓取会带动同一片皮肤折进去的部分。");
        tips.SetToolTip(falloff, "球形按空间距离衰减。沿表面按相连网格的距离衰减。");
        tips.SetToolTip(quickClay, "Q 切换。白模 · 50% · 隐藏毛发和衣物。");
        tips.SetToolTip(clothing, "关闭快速白模后，可以单独隐藏衣物。");
        tips.SetToolTip(area, "整人模式可跨头颈连续雕刻。也可将编辑范围设为头部或身体。");
        tips.SetToolTip(protectRig, "启用原有唇眼接触和表情保护。自由造型时可关闭。");
        tips.SetToolTip(saveDraft, "把整人形状与遮罩存入人物库，无需生成 DNA。");
        tips.SetToolTip(fitAttachments, "检查上牙、下牙、左右眼球及眼睑，可预览后选择应用到雕刻稿。");
        tips.SetToolTip(mouthRegion, "上唇和下唇可分开雕刻，选择整嘴可同时前后推拉两片唇。");
        tips.SetToolTip(rollButton, "在所选唇面按住左键。向上拖外翻，向下拖内卷。");
        tips.SetToolTip(mouthDepthButton, "在可见的唇面按住左键。向上拖使整嘴前移，向下拖使整嘴后移。");
        ShowMirrorState();
        ShowMouthSettings();
        ShowValues();
        WireShelfParameters();

        RadioButton AddBrush(SculptBrush type, string label)
        {
            var button = StudioStyle.Choice(label, type == SculptBrush.Grab);
            button.Name = $"surfaceSculptBrush{type}";
            brushButtonsByType.Add(type, button);
            button.CheckedChanged += (_, _) =>
            {
                if (!button.Checked)
                    return;
                brush = type;
                ShowBrushHelp();
                BrushCursorChanged?.Invoke();
            };
            brushButtons.Controls.Add(button);
            return button;
        }
    }

    internal void Begin(bool body, bool hasBody, bool hideClothing, bool lipSculptAvailable, int poseIndex = 0, bool? useQuickClay = null)
    {
        updating = true;
        supportsLipSculpt = lipSculptAvailable;
        mouthRegion.SelectedIndex = 0;
        area.Items.Clear();
        if (hasBody)
            area.Items.AddRange(["自动（整人）", "头部", "身体"]);
        else
            area.Items.Add("头部");
        area.SelectedIndex = 0;
        SetPreviewPoses(hasBody, poseIndex);
        poseGrab.Checked = false;
        protectRig.Checked = false;
        clothing.Checked = hideClothing;
        if (useQuickClay is { } clay)
            quickClay.Checked = clay;
        compare.Checked = false;
        updating = false;
        SetBrushArea(body);
        ShowMouthSettings();
        measurements.Text = "";
    }

    internal string PreviewPoseName => pose.SelectedItem as string ?? PreviewPoseLabels[0];

    private void SetPreviewPoses(bool hasBody, int poseIndex)
    {
        previewPoses = Enum.GetValues<SculptPreviewPose>().Where(mode => hasBody || mode != SculptPreviewPose.BodyGesture).ToArray();
        pose.Items.Clear();
        pose.Items.AddRange(previewPoses.Select(mode => PreviewPoseLabels[(int)mode]).ToArray());
        pose.SelectedIndex = Math.Max(0, Array.IndexOf(previewPoses, (SculptPreviewPose)poseIndex));
    }

    internal void SetBrushArea(bool body)
    {
        bodySelected = body;
        radius.SetFallbackTrack(1, screenRadius.Checked ? 200 : body ? 180 : 85);
        updating = true;
        falloff.SelectedIndex = (int)(body ? bodyFalloff : faceFalloff);
        updating = false;
        ShowValues();
    }

    internal void Display(bool interactive, bool hasBody, bool stroke, bool comparing, bool canApply, bool canUndo, bool canRedo,
        bool posed = false, bool poseGrabReady = false, bool poseGrabAvailable = false, bool canSaveDraft = false,
        bool canFitAttachments = false, bool unsaved = false)
    {
        settings.Enabled = interactive && !stroke;
        brushSettings.Enabled = (!posed || poseGrabReady) && !comparing;
        dentalSettings.Enabled = !comparing;
        dentalPlacement.Enabled = !comparing;
        poseGrab.Visible = poseGrabAvailable;
        poseGrab.Enabled = interactive && !stroke && !comparing;
        area.Enabled = area.Items.Count > 1;
        clothing.Visible = hasBody;
        clothing.Enabled = !QuickClay;
        undo.Enabled = interactive && !stroke && canUndo;
        redo.Enabled = interactive && !stroke && canRedo;
        compare.Enabled = interactive && !stroke;
        apply.Enabled = interactive && canApply;
        fitAttachments.Enabled = interactive && canFitAttachments;
        saveDraft.Enabled = interactive && !stroke && canSaveDraft;
        cancel.Enabled = interactive && !stroke;
        cancel.Text = unsaved ? "放弃本次雕刻…" : "退出雕刻";
        export.Enabled = import.Enabled = interactive && !stroke && !comparing && !posed;
        ShelfChanged?.Invoke();
    }

    internal SculptSettings Settings(Keys keys, bool? body = null)
    {
        bool onBody = body ?? bodySelected;
        var values = onBody ? bodyValues : faceValues;
        if (!onBody && MouthRegion == SculptMouthRegion.WholeMouth)
            return new(SculptBrush.MouthDepth, (float)values.Radius / 1000, (float)values.Strength,
                Symmetric: true, MouthRegion: SculptMouthRegion.WholeMouth);
        var selectedBrush = onBody && brush == SculptBrush.Roll ? SculptBrush.Grab : brush;
        var basic = new SculptSettings(selectedBrush,
            (float)values.Radius / 1000, (float)values.Strength, mirror.Checked, keys.HasFlag(Keys.Control),
            Hardness: (float)values.Hardness, FrontOnly: frontOnly.Checked, Falloff: onBody ? bodyFalloff : faceFalloff,
            MouthRegion: onBody ? SculptMouthRegion.Auto : MouthRegion, ProtectRig: protectRig.Checked || selectedBrush == SculptBrush.Roll);
        return ApplyPrecisionSettings(basic, onBody);
    }

    internal void SetMessage(string text, bool error = false)
    {
        message.Text = text;
        message.ForeColor = error ? StudioStyle.Second : StudioStyle.Muted;
    }

    internal void SetMeasurements(string text) => measurements.Text = text;

    private void SetRadius(decimal value)
    {
        if (Values.Radius == value)
            return;
        Values = Values with { Radius = value };
        ShowValues();
        BrushCursorChanged?.Invoke();
    }

    private static void BindValue(BodyParameterValue field, Func<decimal> get, Action<decimal> set, string name)
    {
        decimal start = 0;
        field.Input!.AccessibleName = name;
        field.Committed += set;
        field.DragStarted += () => start = get();
        field.Dragged += set;
        field.DragFinished += (commit, value) => set(commit ? value : start);
    }

    private void ShowValues()
    {
        var values = Values;
        radiusCaption.Text = screenRadius.Checked ? $"半径 {ScreenRadius:0.#} px" : $"半径 {values.Radius:0.#} mm";
        strengthCaption.Text = $"强度 {values.Strength:0.00}";
        hardnessCaption.Text = $"硬度 {values.Hardness:0.00}";
        radius.Display(screenRadius.Checked ? ScreenRadius : values.Radius, null, false, true,
            screenRadius.Checked ? "笔刷半径（像素）" : "笔刷半径（毫米）");
        strength.Display(values.Strength, null, false, true, "笔刷强度");
        hardness.Display(values.Hardness, null, false, true, "笔刷边缘硬度");
        ShelfChanged?.Invoke();
    }

    private void ShowMirrorState()
    {
        mirror.Text = mirror.Checked ? "X 左右对称" : "X 单侧";
        mirror.AccessibleName = mirror.Checked ? "X 轴左右对称，已启用" : "X 轴左右对称，已关闭，单侧雕刻";
        tips.SetToolTip(mirror, "以人物中线镜像另一侧的笔迹。");
    }

    private void ShowMouthSettings()
    {
        ShowDentalPlacement();
        bool wholeMouth = MouthRegion == SculptMouthRegion.WholeMouth;
        mouthRegionField.Visible = rollButton.Visible = supportsLipSculpt && Area != SculptArea.Body;
        mouthDepthTools.Visible = wholeMouth;
        tools.Visible = radiusField.Visible = hardnessField.Visible = falloffField.Visible = !wholeMouth;
        mirror.Visible = frontOnly.Visible = !wholeMouth;
        bool canRoll = SelectedLip is not null;
        rollButton.Enabled = canRoll;
        if (!wholeMouth && !canRoll && brush == SculptBrush.Roll)
            grabButton.Checked = true;
        ShowBrushHelp();
        ShelfChanged?.Invoke();
    }

    private void ShowBrushHelp()
    {
        if (MouthRegion == SculptMouthRegion.WholeMouth)
        {
            help.Text = "在唇面向上拖使整嘴前移，向下拖使整嘴后移。";
            return;
        }
        string instruction = brush switch
        {
            SculptBrush.Roll => $"在{SelectedLip}向上拖外翻，向下拖内卷 · Shift 平滑",
            SculptBrush.Mask => "涂画保护区 · Ctrl 擦除遮罩",
            SculptBrush.Inflate => "沿表面增加体积 · Ctrl 压低 · Shift 平滑",
            SculptBrush.ClayStrips => "沿表面堆料 · Ctrl 削减 · Shift 平滑",
            SculptBrush.Smooth => "沿表面涂抹，平滑局部过渡",
            SculptBrush.Relax => "整理面边，保留表面形状 · Shift 左拖平滑凹凸",
            SculptBrush.Nudge => "按住拖，让笔下皮肤沿表面移动 · Ctrl 反向 · Shift 平滑",
            SculptBrush.FineCrease => "沿表面描浅褶 · Ctrl 描细脊 · Shift 平滑",
            SculptBrush.Restore => "擦回进入自由雕刻时的形状 · Shift 平滑",
            SculptBrush.Grab or SculptBrush.ContourGrab or SculptBrush.ElasticGrab => "拖动表面 · Ctrl 沿表面法线推拉 · Shift 平滑",
            _ => $"{BrushLabel(brush)} · Ctrl 反向 · Shift 平滑"
        };
        string mouthInstruction = supportsLipSculpt && Area != SculptArea.Body && MouthRegion == SculptMouthRegion.Auto
            ? "\n选择上唇或下唇可翻卷，选择整嘴可前后推拉。" : "";
        help.Text = instruction + mouthInstruction;
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = true,
            Margin = new Padding(0, 4, 0, 4) };
        row.Controls.AddRange(controls);
        return row;
    }

    private static Control Divider() => new Panel { Dock = DockStyle.Top, Height = 1,
        BackColor = StudioStyle.Edge, Margin = new Padding(0, 3, 0, 4) };

    private static TableLayoutPanel Column(params Control[] controls)
    {
        var column = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, GrowStyle = TableLayoutPanelGrowStyle.AddRows };
        column.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var control in controls)
            column.Controls.Add(control);
        return column;
    }

    private Control Field(Label caption, Control input)
    {
        int height = LogicalToDeviceUnits(28);
        var row = new Panel { Height = height, MinimumSize = new Size(0, height), Dock = DockStyle.Top,
            Margin = new Padding(0, 1, 0, 3) };
        caption.AutoSize = false;
        caption.TextAlign = ContentAlignment.MiddleLeft;
        caption.UseCompatibleTextRendering = true;
        input.Dock = DockStyle.None;
        row.Controls.AddRange([caption, input]);
        row.SizeChanged += (_, _) => FitField();
        row.ControlAdded += (_, _) => FitField();
        FitField();
        return row;

        void FitField()
        {
            int labelWidth = Math.Min(LogicalToDeviceUnits(105), row.ClientSize.Width / 2);
            caption.SetBounds(0, 0, labelWidth, row.ClientSize.Height);
            if (input.Parent == row)
                input.SetBounds(labelWidth, 1, Math.Max(0, row.ClientSize.Width - labelWidth), Math.Max(0, row.ClientSize.Height - 2));
        }
    }
}
