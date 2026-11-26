using System.Numerics;

namespace HumanDuck;

internal enum HeadEditMode { ScreenMove, AxisMove, Rotate, Scale }

internal sealed class HeadEditPanel : UserControl
{
    private static readonly Vector3[] Constraints =
        [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, new(1, 1, 0), new(1, 0, 1), new(0, 1, 1)];
    private readonly RadioButton[] modes = [ModeButton("✥ Q", "视口平移", true), ModeButton("↔ W", "轴向平移"),
        ModeButton("⟳ E", "旋转"), ModeButton("□ R", "统一缩放")];
    private readonly ToolTip tips = new();
    private readonly Label selection = StudioStyle.Label("", StudioStyle.Text);
    private readonly Label hint = StudioStyle.Label("", StudioStyle.Muted);
    private readonly ComboBox axis = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 54,
        AccessibleName = "变换轴或平面" };
    private readonly CheckBox symmetry = new StudioCheckBox() { Checked = true, AccessibleName = "对称操作" };
    private readonly CheckBox hideDuringDrag = new StudioCheckBox() { Checked = true, AccessibleName = "拖动时隐藏其他标记" };
    private readonly BodyParameterValue markerSizeBar = new("headEditMarkerSize", "操控器大小", .1m, showMeasurement: false);
    private readonly BodyParameterValue speedBar = new("headEditSpeed", "拖动速度", .05m, showMeasurement: false);
    private readonly BodyParameterValue radiusBar = new("headEditRadius", "雕刻半径，毫米", 1, showMeasurement: false);
    private readonly BodyParameterValue strengthBar = new("headEditStrength", "塑形强度", .05m, showMeasurement: false);
    private readonly BodyParameterValue proportionBar = new("headEditProportion", "整体头部比例", .01m, showMeasurement: false);
    private readonly BodyParameterValue globalDeltaBar = new("headEditGlobalDelta", "全局拟合残差", .01m, showMeasurement: false);
    private readonly NumericUpDown markerSize, speed, radius, strength, proportion;
    private readonly Button resetParameters = ParameterAction("重设头部参数");
    private readonly Button alignNeck = ParameterAction("将颈部与身体对齐");
    private readonly Label alignmentStatus = StudioStyle.Label("", StudioStyle.Muted);
    private readonly CheckBox statistical = BodyParameterStyle.Toggle("统计塑形", "headStatisticalSculpt");
    private readonly Label statisticalStatus = StudioStyle.Label("", StudioStyle.Muted);
    private readonly ComboBox pose = new() { Name = "headEditPreviewPose", DropDownStyle = ComboBoxStyle.DropDownList,
        Width = 125, AccessibleName = "表情检查" };
    private readonly CheckBox before = BodyParameterStyle.Toggle("查看编辑前", "headEditBefore");
    private readonly Button front = StudioStyle.Button("正面");
    private readonly Button side = StudioStyle.Button("侧面");
    private readonly Label previewHint = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Button undo = StudioStyle.Button("撤销");
    private readonly Button redo = StudioStyle.Button("重做");
    private readonly Button reset = StudioStyle.Button("重置本次编辑");
    private readonly Button apply = StudioStyle.Button("应用头部编辑", primary: true);
    private readonly Button close = StudioStyle.Button("取消塑形");
    private readonly Control modeRow, axisRow, radiusRow, deltaRow;
    private bool sculpt, updating, scaleAvailable, viewportDragging, proportionDragging;
    private bool GestureActive => viewportDragging || proportionDragging;
    private HeadEditMode transformMode;

    internal event Action? ApplyRequested, CancelRequested, ResetRequested, ResetParametersRequested, ModeChanged,
        AlignNeckRequested;
    internal event Action<bool>? FrameRequested;
    internal event Action<bool>? StatisticalRequested;
    internal event Action<float, float>? ParametersChanged;
    internal event Action? ProportionDragStarted;
    internal event Action<float>? ProportionDragged;
    internal event Action<bool, float>? ProportionDragFinished;
    internal event Action<float>? GlobalDeltaChanged;
    internal event Action<HeadEditPreviewMode, bool>? PreviewChanged;
    internal event Action<bool>? HistoryRequested;

    internal bool Symmetric => symmetry.Checked;
    internal bool HideDuringDrag => hideDuringDrag.Checked;
    internal float MarkerSize => (float)markerSize.Value;
    internal float Speed => (float)speed.Value;
    internal float Radius => (float)radius.Value / 1000f;
    internal HeadEditMode Mode => sculpt ? HeadEditMode.ScreenMove : transformMode;
    internal Vector3 AxisMask => ConstraintMask(axis.SelectedIndex);

    internal static Vector3 ConstraintMask(int index) => Constraints[Math.Clamp(index, 0, Constraints.Length - 1)];

    internal void SetConstraintHandle(int handle)
    {
        if (handle >= 0 && handle < axis.Items.Count)
            axis.SelectedIndex = handle;
    }

    internal HeadEditPanel()
    {
        Name = "headEditWorkspace";
        BackColor = BodyParameterStyle.Panel;
        ForeColor = BodyParameterStyle.Text;
        previewHint.MaximumSize = hint.MaximumSize = new(325, 0);
        selection.Name = "headEditSelection";
        hint.Name = "headEditHint";
        undo.Name = "headEditUndo";
        redo.Name = "headEditRedo";
        reset.Name = "headEditReset";
        apply.Name = "headEditApply";
        close.Name = "headEditCancel";
        axis.Name = "headEditConstraint";
        symmetry.Name = "headEditSymmetry";
        hideDuringDrag.Name = "headEditHideWhileDragging";
        resetParameters.Name = "headEditResetParameters";
        alignNeck.Name = "headAlignNeck";
        alignmentStatus.Name = "headAlignNeckStatus";
        alignmentStatus.MaximumSize = new(325, 0);
        statistical.AccessibleName = "使用本机模型进行统计塑形";
        statisticalStatus.Name = "headStatisticalStatus";
        statisticalStatus.MaximumSize = new(325, 0);
        pose.Items.AddRange(["中性", "闭眼", "张嘴", "微笑", "当前人物表情"]);
        pose.SelectedIndex = 0;
        StudioStyle.Input(pose);
        StudioStyle.Input(axis);
        tips.SetToolTip(axis, "也可在视口直接拖动彩色轴或平面。");
        markerSize = InitializeBar(markerSizeBar, "headEditMarkerSize", .5m, 2, 1,
            "拖动或输入。统一调整点位、轴、平面和旋转手柄大小。", () => ModeChanged?.Invoke());
        speed = InitializeBar(speedBar, "headEditSpeed", .05m, 1.5m, .2m,
            "拖动或输入。控制视口拖动的响应速度。");
        radius = InitializeBar(radiusBar, "headEditRadius", 10, 70, 30,
            "拖动或输入。普通雕刻的局部半径，单位毫米。", () => ModeChanged?.Invoke());
        strength = InitializeBar(strengthBar, "headEditStrength", 0, 1, 1,
            "拖动或输入。松手或确认后修改塑形强度，可撤销。", ChangeParameters);
        proportion = InitializeBar(proportionBar, "headEditProportion", .9m, 1.1m, 1,
            "拖动时预览整体头部比例，松手记录一次撤销。也可直接输入。", ChangeParameters,
            (commit, amount) => ProportionDragFinished?.Invoke(commit, (float)amount));
        proportionBar.DragStarted += () => ProportionDragStarted?.Invoke();
        proportionBar.Dragged += value => ProportionDragged?.Invoke((float)value);
        InitializeBar(globalDeltaBar, "headEditGlobalDelta", 0, 1, 1,
            "0 使用粗拟合基底，1 保留完整拟合细节。松手或确认后预览，可撤销。",
            () => { if (!updating) GlobalDeltaChanged?.Invoke((float)globalDeltaBar.Input!.Value); });
        deltaRow = Property("全局拟合残差", globalDeltaBar);
        deltaRow.Visible = false;
        axis.Margin = new Padding(6, 3, 0, 0);
        modeRow = Row([.. modes, axis]);
        modeRow.Name = "headEditGizmoModes";
        modeRow.Dock = DockStyle.Fill;
        axisRow = axis;
        radiusRow = Property("雕刻半径 mm", radiusBar);
        front.Click += (_, _) => FrameRequested?.Invoke(false);
        side.Click += (_, _) => FrameRequested?.Invoke(true);
        var stack = new PaneWidthStack { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1,
            Padding = new Padding(8, 5, 8, 6) };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var control in new Control[] { modeRow,
            Section("Manipulator", "操作器", Property("大小", markerSizeBar), Property("速度", speedBar), Property("对称操作", symmetry),
                Property("拖动时隐藏标记", hideDuringDrag), radiusRow),
            Section("Parameters", "头部参数", deltaRow, Property("塑形强度", strengthBar), Property("整体头部比例", proportionBar),
                resetParameters, alignNeck, alignmentStatus, statistical, statisticalStatus),
            Section("Preview", "预览检查", Property("表情", pose), Row(front, side, before), previewHint),
            hint })
        {
            control.Margin = new Padding(0, 0, 0, 5);
            stack.Controls.Add(control, 0, stack.RowCount++);
        }
        var properties = new BodyParameterScroller(stack) { Name = "headEditProperties", AccessibleName = "头部工具属性" };
        Controls.Add(properties);
        RevealOnFocus(stack);
        var footer = new TableLayoutPanel { Name = "headEditFooter", Dock = DockStyle.Bottom, AutoSize = true,
            ColumnCount = 1, Padding = new Padding(8, 5, 8, 5), BackColor = BodyParameterStyle.Group };
        footer.ColumnStyles.Add(new(SizeType.Percent, 100));
        selection.Margin = new Padding(0, 0, 0, 3);
        footer.Controls.Add(selection, 0, footer.RowCount++);
        footer.Controls.Add(Row(undo, redo, reset), 0, footer.RowCount++);
        footer.Controls.Add(StudioStyle.CommitRow(apply, close), 0, footer.RowCount++);
        Controls.Add(footer);
        for (int i = 0; i < modes.Length; i++)
        {
            var choice = modes[i];
            var value = (HeadEditMode)i;
            choice.Name = "headEditMode" + value;
            tips.SetToolTip(choice, $"{choice.Text[^1]} · {choice.AccessibleName}");
            choice.CheckedChanged += (_, _) =>
            {
                if (choice.Checked)
                {
                    transformMode = value;
                    SetAxisChoices();
                }
            };
        }
        resetParameters.Click += (_, _) => ResetParametersRequested?.Invoke();
        alignNeck.Click += (_, _) => AlignNeckRequested?.Invoke();
        statistical.CheckedChanged += (_, _) =>
        {
            if (!updating)
                StatisticalRequested?.Invoke(statistical.Checked);
        };
        pose.SelectedIndexChanged += (_, _) => ChangePreview();
        before.CheckedChanged += (_, _) => ChangePreview();
        axis.SelectionChangeCommitted += (_, _) => ModeChanged?.Invoke();
        symmetry.CheckedChanged += (_, _) => ModeChanged?.Invoke();
        hideDuringDrag.CheckedChanged += (_, _) => ModeChanged?.Invoke();
        undo.Click += (_, _) => HistoryRequested?.Invoke(false);
        redo.Click += (_, _) => HistoryRequested?.Invoke(true);
        reset.Click += (_, _) => ResetRequested?.Invoke();
        apply.Click += (_, _) => ApplyRequested?.Invoke();
        close.Click += (_, _) => CancelRequested?.Invoke();
        SetTool(false);

        void RevealOnFocus(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                if (child.TabStop)
                    child.Enter += (_, _) => properties.Reveal(child);
                RevealOnFocus(child);
            }
        }
    }

    internal void SetTool(bool useSculpt)
    {
        sculpt = useSculpt;
        hint.Text = sculpt ? "拖动标记塑形 · Ctrl＋点击增删标记" :
            "Q 直接拖区域 · W 拖彩色轴或平面 · E/R 旋转与缩放";
        modeRow.Visible = !sculpt;
        radiusRow.Visible = sculpt;
        SetAxisChoices();
    }

    internal void SetMode(HeadEditMode value)
    {
        if (!proportionDragging)
            modes[(int)value].Checked = true;
    }

    internal bool SetDragActive(bool viewport, bool proportion)
    {
        if (viewportDragging == viewport && proportionDragging == proportion)
            return false;
        viewportDragging = viewport;
        proportionDragging = proportion;
        bool editable = !GestureActive;
        foreach (var mode in modes)
            mode.Enabled = editable;
        axis.Enabled = symmetry.Enabled = hideDuringDrag.Enabled = editable;
        pose.Enabled = before.Enabled = front.Enabled = side.Enabled = close.Enabled = editable;
        markerSizeBar.Enabled = speedBar.Enabled = radiusBar.Enabled = editable;
        strengthBar.Enabled = globalDeltaBar.Enabled = editable;
        proportionBar.Enabled = !viewport;
        return true;
    }

    internal void CancelProportionDrag() => proportionBar.CancelDrag();

    internal void BeginSession(bool canScale)
    {
        updating = true;
        pose.SelectedIndex = 0;
        before.Checked = false;
        scaleAvailable = canScale;
        ShowBar(proportionBar, proportion.Value, scaleAvailable);
        updating = false;
        previewHint.Text = "";
    }

    internal void Display(string current, int editCount, bool canUndo, bool canRedo, bool canReset,
        bool canApply, float currentStrength, float currentProportion)
    {
        selection.Text = $"{current}   ·   {editCount} 次形变";
        undo.Enabled = canUndo && !GestureActive;
        redo.Enabled = canRedo && !GestureActive;
        reset.Enabled = canReset && !GestureActive;
        apply.Enabled = canApply && !GestureActive;
        updating = true;
        ShowBar(strengthBar, (decimal)currentStrength, true);
        ShowBar(proportionBar, (decimal)currentProportion, scaleAvailable && !statistical.Checked);
        updating = false;
        resetParameters.Enabled = !GestureActive && (currentStrength != 1 || currentProportion != 1);
    }

    internal void SetPreviewStatus(string message) => previewHint.Text = message;

    internal void DisplayGlobalDelta(float? value, bool pending, bool canAdjust)
    {
        deltaRow.Visible = value.HasValue;
        apply.Text = pending ? "应用全局拟合残差" : "应用头部编辑";
        close.Text = pending ? "取消编辑" : "取消塑形";
        hint.Visible = !pending;
        if (value.HasValue)
            ShowBar(globalDeltaBar, (decimal)value.Value, canAdjust);
        resetParameters.Enabled |= !GestureActive && canAdjust && value is < 1;
        if (pending)
        {
            selection.Text = $"全局拟合残差  {value:0.00}";
            ShowBar(strengthBar, strength.Value, false);
            ShowBar(proportionBar, proportion.Value, false);
            resetParameters.Enabled = !GestureActive;
            alignNeck.Enabled = statistical.Enabled = false;
        }
    }

    internal void DisplayNeckAlignment(bool enabled, string message)
    {
        alignNeck.Enabled = enabled && !GestureActive;
        alignmentStatus.Text = message;
        alignmentStatus.Visible = message.Length != 0;
    }

    internal void DisplayStatistical(bool active, bool canSwitch, bool lockProportion, string message)
    {
        updating = true;
        statistical.Checked = active;
        updating = false;
        statistical.Visible = sculpt;
        statistical.Enabled = canSwitch && !GestureActive;
        statisticalStatus.Text = message;
        statisticalStatus.Visible = sculpt && message.Length != 0;
        ShowBar(proportionBar, proportion.Value, scaleAvailable && !lockProportion);
        radiusRow.Visible = sculpt && !active;
    }

    private void ChangeParameters()
    {
        if (!updating)
            ParametersChanged?.Invoke((float)strength.Value, (float)proportion.Value);
    }

    private void ChangePreview()
    {
        if (!updating && pose.SelectedIndex >= 0)
            PreviewChanged?.Invoke((HeadEditPreviewMode)pose.SelectedIndex, before.Checked);
    }

    private void SetAxisChoices()
    {
        int previous = axis.SelectedIndex;
        axis.Items.Clear();
        axis.Items.AddRange(Mode == HeadEditMode.AxisMove ? ["X", "Y", "Z", "XY", "XZ", "YZ"] : ["X", "Y", "Z"]);
        axis.SelectedIndex = previous >= 0 && previous < axis.Items.Count ? previous : 0;
        axisRow.Visible = !sculpt && Mode is HeadEditMode.AxisMove or HeadEditMode.Rotate;
        ModeChanged?.Invoke();
    }

    private NumericUpDown InitializeBar(BodyParameterValue bar, string name, decimal minimum, decimal maximum,
        decimal initial, string description, Action? changed = null, Action<bool, decimal>? finishDrag = null)
    {
        var input = bar.Input!;
        input.Name = name;
        input.AccessibleName = bar.Controls.Cast<Control>().Single(control => control != input).AccessibleName;
        bar.SetRange(minimum, maximum);
        ShowBar(bar, initial, true);
        foreach (Control control in bar.Controls)
            tips.SetToolTip(control, description);
        bar.Committed += Commit;
        bar.DragFinished += finishDrag ?? ((commit, amount) =>
        {
            if (commit)
                Commit(amount);
        });
        return input;

        void Commit(decimal amount)
        {
            ShowBar(bar, amount, true);
            changed?.Invoke();
        }
    }

    private static void ShowBar(BodyParameterValue bar, decimal value, bool editable) =>
        bar.Display(value, null, false, editable, $"{bar.Input?.AccessibleName} {value:0.00}");

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            tips.Dispose();
        base.Dispose(disposing);
    }

    private static RadioButton ModeButton(string text, string description, bool selected = false)
    {
        var choice = StudioStyle.Choice(text, selected);
        choice.AccessibleName = description;
        choice.AutoSize = false;
        choice.Size = new(49, 28);
        choice.Padding = Padding.Empty;
        choice.FlatAppearance.CheckedBackColor = BodyParameterStyle.Blue;
        void UpdateText() => choice.ForeColor = BodyParameterStyle.Text;
        choice.CheckedChanged += (_, _) => UpdateText();
        UpdateText();
        return choice;
    }

    private static FlowLayoutPanel Row(params Control[] items)
    {
        var row = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty };
        row.Controls.AddRange(items);
        return row;
    }

    private static Button ParameterAction(string label)
    {
        var button = StudioStyle.Button(label);
        button.AutoSize = false;
        button.Dock = DockStyle.Fill;
        button.Height = 26;
        button.Margin = new Padding(0, 0, 0, 4);
        button.Padding = Padding.Empty;
        return button;
    }

    private static TableLayoutPanel Property(string text, Control input)
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, Height = 25, ColumnCount = 3, RowCount = 1,
            Margin = Padding.Empty };
        row.ColumnStyles.Add(new(SizeType.Absolute, 112));
        row.ColumnStyles.Add(new(SizeType.Absolute, 130));
        row.ColumnStyles.Add(new(SizeType.Percent, 100));
        row.RowStyles.Add(new(SizeType.Percent, 100));
        row.Controls.Add(new Label { Text = text, ForeColor = BodyParameterStyle.Text, Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(2, 0, 3, 0), AutoEllipsis = true }, 0, 0);
        input.Margin = new Padding(0, 1, 0, 1);
        if (input is CheckBox box)
            box.Size = new(22, 23);
        row.Controls.Add(input, 1, 0);
        return row;
    }

    private static TableLayoutPanel Section(string id, string title, params Control[] items)
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, RowCount = 2, BackColor = BodyParameterStyle.Group };
        panel.ColumnStyles.Add(new(SizeType.Percent, 100));
        var toggle = new StudioDisclosure(title) { Name = "headEditSection" + id, Dock = DockStyle.Fill, Expanded = true };
        panel.RowStyles.Add(new(SizeType.Absolute, toggle.Height));
        panel.RowStyles.Add(new(SizeType.AutoSize));
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1,
            Padding = new Padding(5, 2, 5, 3), Margin = Padding.Empty };
        content.ColumnStyles.Add(new(SizeType.Percent, 100));
        bool expanded = true;
        toggle.Click += (_, _) =>
        {
            expanded = !expanded;
            content.Visible = expanded;
            panel.RowStyles[1].SizeType = expanded ? SizeType.AutoSize : SizeType.Absolute;
            panel.RowStyles[1].Height = 0;
            toggle.Expanded = expanded;
        };
        panel.Controls.Add(toggle, 0, 0);
        foreach (var item in items)
            content.Controls.Add(item, 0, content.RowCount++);
        panel.Controls.Add(content, 0, 1);
        return panel;
    }
}
