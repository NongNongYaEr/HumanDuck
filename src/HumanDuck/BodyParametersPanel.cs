namespace HumanDuck;

internal sealed class BodyParametersPanel : UserControl
{
    private const string TypeTendencyLabel = "体型倾向 · 本次增量";
    private const string MuscularityLabel = "肌肉感 · 本次增量";
    private const string FatLabel = "脂肪量 · 本次增量";

    private static readonly (BodyMeasure Measure, string Group, string Label, float Range)[] Specs =
    [
        (BodyMeasure.Height, "全身", "身高", .08f),
        (BodyMeasure.Shoulder, "上躯干", "肩宽", .10f),
        (BodyMeasure.Waist, "下躯干", "腰围", .12f),
        (BodyMeasure.HighHip, "下躯干", "高臀围", .12f),
        (BodyMeasure.Hip, "下躯干", "臀围", .12f),
        (BodyMeasure.UpperArm, "手臂", "上臂长", .10f),
        (BodyMeasure.LowerArm, "手臂", "前臂长", .10f),
        (BodyMeasure.Inseam, "腿部", "内腿长", .08f)
    ];

    private readonly Dictionary<BodyMeasure, (NumericUpDown Target, Label Measured, CheckBox Pin)> fields = [];
    private readonly Label notice = StudioStyle.Label("", StudioStyle.Muted);
    private readonly ToolTip noticeTip = new();
    private readonly ProgressBar work = new() { Height = 5, Dock = DockStyle.Bottom, Visible = false };
    private readonly Button undo = Action("撤销", "Undo");
    private readonly Button redo = Action("重做", "Redo");
    private readonly Button reset = Action("重置", "Reset");
    private readonly Button apply = Action("应用身形", "Apply", primary: true);
    private readonly Button close = Action("取消", "Cancel");
    private readonly CheckBox compare = BodyParameterStyle.Toggle("编辑前", "bodyParametersCompare");
    private readonly CheckBox guides = BodyParameterStyle.Toggle("测量线", "bodyMeasurementGuides", selected: true);
    private readonly RadioButton editMode = Mode("兼容尺寸", false);
    private readonly RadioButton exactMode = Mode("参数", true);
    private readonly BodyMeasurementReadout exact;
    private readonly BodyParameterValue typeTendencyBar = new("bodyTypeTendency", TypeTendencyLabel, .05m, showMeasurement: false);
    private readonly BodyParameterValue muscularityBar = new("bodyMuscularity", MuscularityLabel, .05m, showMeasurement: false);
    private readonly BodyParameterValue fatBar = new("bodyFat", FatLabel, .05m, showMeasurement: false);
    private readonly CheckBox waistPinned = BodyParameterStyle.Toggle("固定腰围", "bodyWaistPinned");
    private readonly NumericUpDown pinnedWaist = new() { DecimalPlaces = 2, Increment = .25m,
        Width = 80, Name = "bodyPinnedWaist", AccessibleName = "固定腰围目标厘米" };
    private readonly Label waistActual = StudioStyle.Label("", StudioStyle.Muted);
    private readonly CheckBox hipPinned = BodyParameterStyle.Toggle("固定臀围", "bodyHipPinned");
    private readonly NumericUpDown pinnedHip = new() { DecimalPlaces = 2, Increment = .25m,
        Width = 80, Name = "bodyPinnedHip", AccessibleName = "固定臀围目标厘米" };
    private readonly Label hipActual = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Dictionary<BodyMeasure, (CheckBox Pin, NumericUpDown Target, Label Actual)> shapePins;
    private readonly Label shapeNote = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Button shapeToggle = Action("围度约束 ▸", "ShapeConstraints");
    private readonly TableLayoutPanel shapeDetails = Stack();
    private readonly HashSet<BodyMeasure> availableShapePins = [];
    private bool dimensionsEnabled = true;
    private bool updating, shapeDetailsOpen, measurementGuidesAvailable;

    internal static string BodySemanticModelDirectory => Path.Combine(AppContext.BaseDirectory, "BodySemanticAtlas");
    internal static bool HasBodySemanticModel => File.Exists(Path.Combine(BodySemanticModelDirectory, "index.json"));

    internal event Action<BodyMeasure, float>? TargetChanged;
    internal event Action? CompatibleGestureStarted;
    internal event Action<BodyMeasure, float>? CompatibleGestureChanged;
    internal event Action<bool>? CompatibleGestureFinished;
    internal event Action<BodyMeasure, float>? ExactTargetChanged;
    internal event Action<BodyMeasure, bool>? ExactPinChanged;
    internal event Action<BodyMeasure[], bool>? ExactGroupPinChanged;
    internal event Action? ExactGestureStarted;
    internal event Action<BodyMeasure, float>? ExactGestureChanged;
    internal event Action<bool>? ExactGestureFinished;
    internal event Action? ShapeGestureStarted;
    internal event Action<int, float>? ShapeGestureChanged;
    internal event Action<bool>? ShapeGestureFinished;
    internal event Action<float>? TypeTendencyChanged, MuscularityChanged, FatChanged;
    internal event Action<bool>? HistoryRequested, CompareChanged;
    internal event Action? ApplyRequested, CancelRequested, ResetRequested;
    internal event Action? GuidesChanged;
    internal IEnumerable<string> SelectedGuides => exactMode.Checked && guides.Checked && measurementGuidesAvailable ? exact.SelectedGuides : [];

    internal BodyParametersPanel(string? rangePreferencesPath = null)
    {
        exact = new(rangePreferencesPath);
        Name = "bodyParameters";
        Dock = DockStyle.Fill;
        BackColor = BodyParameterStyle.Panel;
        ForeColor = BodyParameterStyle.Text;
        var stack = new TableLayoutPanel { AutoSize = true, ColumnCount = 4, Padding = new Padding(8, 4, 4, 6) };
        stack.ColumnStyles.Add(new(SizeType.Percent, 100));
        stack.ColumnStyles.Add(new(SizeType.Absolute, 70));
        stack.ColumnStyles.Add(new(SizeType.Absolute, 61));
        stack.ColumnStyles.Add(new(SizeType.Absolute, 38));
        var legacyShapeHost = new Panel { Dock = DockStyle.Fill, Height = 0, Margin = Padding.Empty };
        AddWide(legacyShapeHost);
        AddWide(StudioStyle.Label("兼容尺寸 · 拖动名称或输入目标值（cm）", StudioStyle.Muted));
        stack.Controls.Add(StudioStyle.Label("尺寸", StudioStyle.Muted), 0, stack.RowCount);
        stack.Controls.Add(StudioStyle.Label("目标 cm", StudioStyle.Muted), 1, stack.RowCount);
        stack.Controls.Add(StudioStyle.Label("实测 cm", StudioStyle.Muted), 2, stack.RowCount);
        stack.Controls.Add(StudioStyle.Label("固定", StudioStyle.Muted), 3, stack.RowCount++);

        string? group = null;
        foreach (var spec in Specs)
        {
            if (group != spec.Group)
            {
                group = spec.Group;
                var heading = StudioStyle.Heading(group, 9);
                heading.Margin = new Padding(0, 9, 0, 2);
                AddWide(heading);
            }
            var value = new NumericUpDown { DecimalPlaces = 2, Increment = .25m, Dock = DockStyle.Fill,
                Name = $"target{spec.Measure}", AccessibleName = $"{spec.Label}目标厘米" };
            StudioStyle.Input(value);
            var actual = new Label { TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill,
                ForeColor = StudioStyle.Accent, Name = $"actual{spec.Measure}" };
            var pin = new StudioCheckBox { Dock = DockStyle.Fill, Name = $"pin{spec.Measure}",
                AccessibleName = $"固定{spec.Label}", CheckAlign = ContentAlignment.MiddleCenter };
            fields.Add(spec.Measure, (value, actual, pin));
            var label = new Label { Text = spec.Label, Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft, Cursor = Cursors.SizeWE };
            stack.Controls.Add(label, 0, stack.RowCount);
            stack.Controls.Add(value, 1, stack.RowCount);
            stack.Controls.Add(actual, 2, stack.RowCount);
            stack.Controls.Add(pin, 3, stack.RowCount++);
            value.ValueChanged += (_, _) =>
            {
                if (!updating && !pin.Checked)
                    TargetChanged?.Invoke(spec.Measure, (float)value.Value);
            };
            pin.CheckedChanged += (_, _) =>
            {
                value.Enabled = dimensionsEnabled && !pin.Checked;
                label.Cursor = pin.Checked ? Cursors.Default : Cursors.SizeWE;
            };
            WireScrub(label, value, spec.Measure);
        }
        notice.Name = "bodyParametersNotice";
        notice.Dock = DockStyle.Fill;
        notice.MinimumSize = new Size(0, 18);
        editMode.Name = "bodyParametersEditMode";
        exactMode.Name = "bodyParametersExactMode";
        var header = Stack();
        header.Dock = DockStyle.Top;
        header.Padding = new Padding(8, 4, 6, 4);
        header.BackColor = BodyParameterStyle.Panel;
        var model = StudioStyle.Label("模型", BodyParameterStyle.Muted);
        model.Margin = new Padding(0, 5, 7, 0);
        var units = StudioStyle.Label("厘米  ·  拖动调值／单击输入", BodyParameterStyle.Muted);
        units.Margin = new Padding(2, 5, 0, 0);
        header.Controls.Add(Row(model, exactMode, editMode, units));
        WireShapeBar(typeTendencyBar, "bodyTypeTendency", TypeTendencyLabel, 0, amount => TypeTendencyChanged?.Invoke(amount));
        WireShapeBar(muscularityBar, "bodyMuscularity", MuscularityLabel, 1, amount => MuscularityChanged?.Invoke(amount));
        WireShapeBar(fatBar, "bodyFat", FatLabel, 2, amount => FatChanged?.Invoke(amount));
        waistActual.Name = "bodyWaistActual";
        hipActual.Name = "bodyHipActual";
        shapePins = new()
        {
            [BodyMeasure.Waist] = (waistPinned, pinnedWaist, waistActual),
            [BodyMeasure.Hip] = (hipPinned, pinnedHip, hipActual)
        };
        var shape = Stack();
        shape.Dock = DockStyle.Top;
        shape.SizeChanged += (_, _) =>
        {
            // Panel AutoSize misses the extra height when the status text wraps.
            if (shape.Parent == legacyShapeHost)
                legacyShapeHost.Height = shape.Height;
        };
        const int shapeRowHeight = 25;
        var shapeRows = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 2,
            Margin = Padding.Empty };
        shapeRows.ColumnStyles.Add(new(SizeType.Percent, 46));
        shapeRows.ColumnStyles.Add(new(SizeType.Percent, 54));
        AddShapeRow(0, TypeTendencyLabel, typeTendencyBar);
        AddShapeRow(1, MuscularityLabel, muscularityBar);
        AddShapeRow(2, FatLabel, fatBar);
        var shapeOptions = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 1, ColumnCount = 2,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 3, 0, 3) };
        shapeOptions.ColumnStyles.Add(new(SizeType.Percent, 100));
        shapeOptions.ColumnStyles.Add(new(SizeType.AutoSize));
        shapeNote.Name = "bodySemanticStatus";
        shapeNote.MaximumSize = new Size(245, 0);
        shapeNote.Anchor = AnchorStyles.Left;
        shapeToggle.AccessibleDescription = "展开或收起腰臀围约束";
        shapeToggle.Anchor = AnchorStyles.Right;
        shapeToggle.Margin = new Padding(3, 0, 0, 0);
        shapeToggle.Click += (_, _) => SetShapeDetails(!shapeDetailsOpen);
        shapeOptions.Controls.Add(shapeNote, 0, 0);
        shapeOptions.Controls.Add(shapeToggle, 1, 0);
        shape.RowCount = 3;
        shape.RowStyles.Add(new(SizeType.Absolute, shapeRows.RowCount * shapeRowHeight));
        shape.RowStyles.Add(new(SizeType.AutoSize));
        shape.RowStyles.Add(new(SizeType.Absolute, 0));
        shape.Controls.Add(shapeRows, 0, 0);
        shape.Controls.Add(shapeOptions, 0, 1);
        shape.Controls.Add(shapeDetails, 0, 2);
        SetShapeDetails(false);
        foreach (var (measure, (pin, value, actual)) in shapePins)
        {
            StudioStyle.Input(value);
            actual.Margin = new Padding(3, 5, 0, 0);
            var row = Row(pin, value, actual);
            row.WrapContents = false;
            shapeDetails.RowStyles.Add(new(SizeType.AutoSize));
            shapeDetails.Controls.Add(row, 0, shapeDetails.RowCount++);
            pin.CheckedChanged += (_, _) =>
            {
                if (!updating)
                    ExactPinChanged?.Invoke(measure, pin.Checked);
            };
            value.ValueChanged += (_, _) =>
            {
                if (!updating && pin.Checked)
                    ExactTargetChanged?.Invoke(measure, (float)value.Value);
            };
        }
        var editor = new BodyParameterScroller(stack);
        var pages = new Panel { Dock = DockStyle.Fill, Controls = { editor, exact } };
        var footer = Stack();
        footer.Dock = DockStyle.Bottom;
        footer.Padding = new Padding(8, 5, 5, 5);
        footer.BackColor = BodyParameterStyle.Group;
        footer.ClientSizeChanged += (_, _) =>
        {
            int width = Math.Max(1, footer.ClientSize.Width - footer.Padding.Horizontal);
            if (notice.MaximumSize.Width != width)
                notice.MaximumSize = new Size(width, 0);
        };
        footer.Controls.Add(Row(compare, guides, undo, redo, reset));
        footer.Controls.Add(notice);
        footer.Controls.Add(StudioStyle.CommitRow(apply, close));
        Controls.Add(pages);
        Controls.Add(work);
        Controls.Add(footer);
        Controls.Add(header);
        exactMode.CheckedChanged += (_, _) =>
        {
            UpdateMode();
            if (!updating)
                GuidesChanged?.Invoke();
        };
        UpdateMode();

        undo.Click += (_, _) => HistoryRequested?.Invoke(false);
        redo.Click += (_, _) => HistoryRequested?.Invoke(true);
        reset.Click += (_, _) => ResetRequested?.Invoke();
        apply.Click += (_, _) => ApplyRequested?.Invoke();
        close.Click += (_, _) => CancelRequested?.Invoke();
        exact.TargetChanged += (measure, cm) => ExactTargetChanged?.Invoke(measure, cm);
        exact.PinChanged += (measure, pinned) => ExactPinChanged?.Invoke(measure, pinned);
        exact.GroupPinChanged += (measures, pinned) => ExactGroupPinChanged?.Invoke(measures, pinned);
        exact.GestureStarted += () => ExactGestureStarted?.Invoke();
        exact.GestureChanged += (measure, cm) => ExactGestureChanged?.Invoke(measure, cm);
        exact.GestureFinished += committed => ExactGestureFinished?.Invoke(committed);
        exact.GuidesChanged += () => GuidesChanged?.Invoke();
        guides.CheckedChanged += (_, _) =>
        {
            if (!updating)
                GuidesChanged?.Invoke();
        };
        compare.CheckedChanged += (_, _) =>
        {
            if (!updating)
                CompareChanged?.Invoke(compare.Checked);
        };

        void AddWide(Control control)
        {
            stack.Controls.Add(control, 0, stack.RowCount++);
            stack.SetColumnSpan(control, 4);
        }

        void UpdateMode()
        {
            typeTendencyBar.CancelDrag();
            muscularityBar.CancelDrag();
            fatBar.CancelDrag();
            if (!exactMode.Checked)
                exact.CancelGesture();
            editor.Visible = !exactMode.Checked;
            exact.Visible = exactMode.Checked;
            guides.Visible = exactMode.Checked && measurementGuidesAvailable;
            UpdateShapeConstraintVisibility();
            if (exactMode.Checked)
                exact.MountGlobalControls(shape);
            else
            {
                legacyShapeHost.Controls.Add(shape);
                legacyShapeHost.Height = shape.Height;
            }
        }

        void AddShapeRow(int row, string caption, BodyParameterValue bar)
        {
            shapeRows.RowStyles.Add(new(SizeType.Absolute, shapeRowHeight));
            shapeRows.Controls.Add(new Label { Text = caption, ForeColor = BodyParameterStyle.Text, Dock = DockStyle.Fill,
                Margin = new Padding(1, 0, 3, 0), TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true }, 0, row);
            shapeRows.Controls.Add(bar, 1, row);
        }
    }

    internal void Begin(BodyMeasurements baseline, ExactBodyMeasurement measurements)
    {
        availableShapePins.Clear();
        updating = true;
        try
        {
            foreach (var spec in Specs)
            {
                var (value, _, pin) = fields[spec.Measure];
                float measured = baseline[spec.Measure];
                (value.Minimum, value.Maximum) = ExactInputBounds;
                value.Value = DecimalCm(measured);
                pin.Checked = false;
            }
            compare.Checked = false;
            foreach (var (measure, (_, target, _)) in shapePins)
            {
                if (measurements.Values?.ContainsKey(ExactBodyTargetSolver.Name(measure)) != true)
                    continue;
                availableShapePins.Add(measure);
                (target.Minimum, target.Maximum) = ExactInputBounds;
            }
            measurementGuidesAvailable = measurements.Contours is not null;
            guides.Enabled = measurementGuidesAvailable;
            guides.Checked = true;
            if (measurements.Values is not null)
                exactMode.Checked = true;
            else
                editMode.Checked = true;
            guides.Visible = exactMode.Checked && measurementGuidesAvailable;
        }
        finally { updating = false; }
        Display(baseline, baseline, false, false, false, false);
        exact.Begin(measurements);
        DisplayShapeControls(0, 0, 0, default, measurements.Values, true);
        SetProgress(measurements.Unavailable ?? "中性身形 · 尺寸以厘米显示");
    }

    internal void DisplayExact(ExactBodyMeasurement baseline, ExactBodyMeasurement shown, ExactBodyMeasurement draft,
        BodyMeasurements? target, IReadOnlyCollection<BodyMeasure>? pinned = null, BodyMeasurements neckReference = default,
        BodyMeasure? unmet = null) => exact.Display(baseline, shown, draft, target, pinned, neckReference, unmet);

    internal void DisplayShapeControls(float typeTendency, float muscularity, float fat, BodyCircumferenceLocks locks,
        IReadOnlyDictionary<string, float>? measurements, bool canEdit, float? requestedType = null,
        float? requestedMuscle = null, float? requestedFat = null)
    {
        UpdateShapeConstraintVisibility();
        updating = true;
        try
        {
            foreach (var (measure, (pin, target, actual)) in shapePins)
            {
                float measured = 0;
                bool available = measurements?.TryGetValue(ExactBodyTargetSolver.Name(measure), out measured) == true;
                pin.Checked = locks[measure].HasValue;
                pin.Enabled = availableShapePins.Contains(measure);
                target.Enabled = pin.Enabled && pin.Checked;
                if ((locks[measure] ?? (available ? measured : null)) is { } cm)
                    target.Value = Math.Clamp(DecimalCm(cm), target.Minimum, target.Maximum);
                actual.Text = available ? $"实测 {measured:0.00} cm" : "UE 实测不可用";
            }
        }
        finally { updating = false; }
        bool hasModel = HasBodySemanticModel;
        bool canEditSemantic = canEdit && hasModel;
        ShowAxis(typeTendencyBar, typeTendency, requestedType, "体型倾向相对本次起点");
        ShowAxis(muscularityBar, muscularity, requestedMuscle, "肌肉感相对本次起点");
        ShowAxis(fatBar, fat, requestedFat, "脂肪量相对本次起点");
        bool hasSemanticChange = typeTendency != 0 || muscularity != 0 || fat != 0;
        dimensionsEnabled = !hasSemanticChange && !locks.Any;
        foreach (var (_, (value, _, pin)) in fields)
        {
            value.Enabled = dimensionsEnabled && !pin.Checked;
            pin.Enabled = dimensionsEnabled;
        }
        shapeNote.Text = !hasModel ? "当前安装缺少本地体型模型。" :
            !canEdit ? "应用或重置尺寸后可调体型增量。" :
            hasSemanticChange ? "体型与精确尺寸可同时调整。" :
            "三项可组合。";

        void ShowAxis(BodyParameterValue bar, float actual, float? requested, string description) =>
            bar.Display(DecimalCm(actual), requested.HasValue ? DecimalCm(requested.Value) : null, false, canEditSemantic,
                description, requested.HasValue);
    }

    internal static float AdjustmentRange(BodyMeasure measure) => Specs.First(spec => spec.Measure == measure).Range;

    internal static (decimal Minimum, decimal Maximum) ExactInputBounds { get; } = (.01m, decimal.MaxValue);

    internal static float ExactDragRange(BodyMeasure measure, float original) => measure switch
    {
        BodyMeasure.Shoulder => ExactBodyTargetSolver.AcrossShoulderRangeCm,
        BodyMeasure.Chest => ExactBodyTargetSolver.ChestRangeCm,
        BodyMeasure.Thigh => ExactBodyTargetSolver.ThighRangeCm,
        BodyMeasure.Neck => ExactBodyTargetSolver.NeckRangeCm,
        BodyMeasure.Calf => ExactBodyTargetSolver.CalfRangeCm,
        BodyMeasure.Forearm => MathF.Min(ExactBodyTargetSolver.ForearmRangeCm, original * .095f),
        BodyMeasure.Bicep => MathF.Min(ExactBodyTargetSolver.BicepRangeCm, original * .090f),
        BodyMeasure.Wrist => MathF.Min(ExactBodyTargetSolver.WristRangeCm, original * .085f),
        BodyMeasure.Elbow => ExactBodyTargetSolver.ElbowRangeCm,
        BodyMeasure.Knee => ExactBodyTargetSolver.KneeRangeCm,
        BodyMeasure.Hand => ExactBodyTargetSolver.HandRangeCm,
        BodyMeasure.Underbust => ExactBodyTargetSolver.UnderbustRangeCm,
        BodyMeasure.BustSpan => ExactBodyTargetSolver.BustSpanRangeCm,
        BodyMeasure.FrontInterscye => ExactBodyTargetSolver.FrontInterscyeRangeCm,
        BodyMeasure.ShoulderApex => ExactBodyTargetSolver.ShoulderApexRangeCm,
        BodyMeasure.NeckToWaist => ExactBodyTargetSolver.NeckToWaistRangeCm,
        BodyMeasure.NeckBase => ExactBodyTargetSolver.NeckBaseRangeCm,
        BodyMeasure.NeckLength => ExactBodyTargetSolver.NeckLengthRangeCm,
        _ => original * AdjustmentRange(measure)
    };

    internal float Limit(BodyMeasure measure, float value)
    {
        var target = fields[measure].Target;
        return Math.Clamp(value, (float)target.Minimum, (float)target.Maximum);
    }

    internal bool IsPinned(BodyMeasure measure) => fields[measure].Pin.Checked;

    internal void Display(BodyMeasurements target, BodyMeasurements measured, bool canUndo, bool canRedo,
        bool dirty, bool ready, bool? canReset = null, bool? compareShown = null)
    {
        updating = true;
        try
        {
            foreach (var (measure, (value, actual, _)) in fields)
            {
                value.Value = DecimalCm(Limit(measure, target[measure]));
                actual.Text = $"{measured[measure]:0.00}";
            }
            if (compareShown is { } comparing)
                compare.Checked = comparing;
        }
        finally { updating = false; }
        undo.Enabled = canUndo;
        redo.Enabled = canRedo;
        reset.Enabled = canReset ?? dirty;
        apply.Enabled = ready && dirty;
        compare.Enabled = dirty;
    }

    internal void SetProgress(string message, int? percent = null, bool error = false)
    {
        notice.ForeColor = error ? StudioStyle.Second : StudioStyle.Muted;
        notice.Text = message;
        noticeTip.SetToolTip(notice, error ? message : null);
        work.Visible = percent.HasValue;
        if (percent is { } value)
            work.Value = Math.Clamp(value, 0, 100);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            noticeTip.Dispose();
        base.Dispose(disposing);
    }

    private void WireScrub(Label label, NumericUpDown value, BodyMeasure measure)
    {
        int start = 0;
        decimal initial = 0;
        bool dragging = false, moved = false;
        label.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || !value.Enabled)
                return;
            value.Focus();
            start = label.PointToScreen(e.Location).X;
            initial = value.Value;
            moved = false;
            dragging = label.Capture = true;
        };
        label.MouseMove += (_, e) =>
        {
            if (!dragging || !label.Capture)
                return;
            int pixels = label.PointToScreen(e.Location).X - start;
            decimal next = Math.Clamp(initial + pixels * .04m * 96 / DeviceDpi, value.Minimum, value.Maximum);
            if (!moved && next != initial)
            {
                moved = true;
                CompatibleGestureStarted?.Invoke();
            }
            if (moved)
            {
                SetValue(next);
                CompatibleGestureChanged?.Invoke(measure, (float)next);
            }
        };
        label.MouseUp += (_, e) =>
        {
            if (!dragging || e.Button != MouseButtons.Left)
                return;
            dragging = false;
            label.Capture = false;
            if (moved)
                CompatibleGestureFinished?.Invoke(true);
        };
        label.MouseCaptureChanged += (_, _) =>
        {
            if (!dragging || label.Capture)
                return;
            dragging = false;
            SetValue(initial);
            if (moved)
                CompatibleGestureFinished?.Invoke(false);
        };

        void SetValue(decimal cm)
        {
            updating = true;
            try { value.Value = decimal.Round(cm, 2); }
            finally { updating = false; }
        }
    }

    private static decimal DecimalCm(float value) => value >= (float)decimal.MaxValue ? decimal.MaxValue :
        value <= (float)decimal.MinValue ? decimal.MinValue : decimal.Round((decimal)value, 2);

    private void WireShapeBar(BodyParameterValue bar, string name, string label, int axis, Action<float> changed)
    {
        var input = bar.Input!;
        input.Name = name;
        input.AccessibleName = label;
        decimal range = (decimal)DnaDocument.BodySemanticTrack;
        bar.SetRange(decimal.MinValue, decimal.MaxValue);
        bar.SetFallbackTrack(-range, range);
        bar.Committed += SetAmount;
        bar.DragStarted += () => ShapeGestureStarted?.Invoke();
        bar.Dragged += amount => ShapeGestureChanged?.Invoke(axis, (float)amount);
        bar.DragFinished += (committed, amount) =>
        {
            if (committed)
                ShapeGestureChanged?.Invoke(axis, (float)amount);
            ShapeGestureFinished?.Invoke(committed);
        };

        void SetAmount(decimal amount)
        {
            if (!updating)
                changed((float)amount);
        }
    }

    private void SetShapeDetails(bool expanded)
    {
        shapeDetailsOpen = expanded;
        UpdateShapeConstraintVisibility();
        shapeToggle.Text = expanded ? "围度约束 ▾" : "围度约束 ▸";
    }

    private void UpdateShapeConstraintVisibility()
    {
        bool showConstraints = !exactMode.Checked;
        shapeToggle.Visible = showConstraints;
        bool expanded = showConstraints && shapeDetailsOpen;
        shapeDetails.Visible = expanded;
        if (shapeDetails.Parent is TableLayoutPanel shape)
        {
            var row = shape.RowStyles[shape.GetRow(shapeDetails)];
            row.SizeType = expanded ? SizeType.AutoSize : SizeType.Absolute;
            row.Height = 0;
        }
    }

    private static Button Action(string text, string id, bool primary = false)
    {
        var button = StudioStyle.Button(text, primary);
        button.Name = "bodyParameters" + id;
        button.Padding = new Padding(6, 1, 6, 1);
        button.Margin = new Padding(0, 0, 4, 1);
        return button;
    }

    private static RadioButton Mode(string text, bool selected)
    {
        var radio = StudioStyle.Choice(text, selected);
        radio.Padding = new Padding(7, 1, 7, 1);
        radio.FlatAppearance.CheckedBackColor = BodyParameterStyle.Blue;
        void Tint() => radio.ForeColor = BodyParameterStyle.Text;
        radio.CheckedChanged += (_, _) => Tint();
        Tint();
        return radio;
    }

    private static TableLayoutPanel Stack()
    {
        var panel = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1,
            Dock = DockStyle.Fill, Margin = Padding.Empty };
        panel.ColumnStyles.Add(new(SizeType.Percent, 100));
        return panel;
    }

    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty };
        row.Controls.AddRange(controls);
        return row;
    }
}
