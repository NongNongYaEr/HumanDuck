namespace HumanDuck;

internal sealed class BodyMeasurementReadout : Panel
{
    private static readonly (string Id, string Group, bool Expanded, BodyMeasure[] Measures)[] Groups =
    [
        ("Global", "全局", true, [BodyMeasure.Height]),
        ("UpperTorso", "上半身", true, [BodyMeasure.Shoulder, BodyMeasure.ShoulderApex, BodyMeasure.FrontInterscye,
            BodyMeasure.Chest, BodyMeasure.BustSpan, BodyMeasure.Underbust, BodyMeasure.NeckToWaist]),
        ("LowerTorso", "下半身", true, [BodyMeasure.Waist, BodyMeasure.HighHip, BodyMeasure.Hip]),
        ("Neck", "颈部", false, [BodyMeasure.Neck, BodyMeasure.NeckBase, BodyMeasure.NeckLength]),
        ("Arms", "手臂", false, [BodyMeasure.UpperArm, BodyMeasure.LowerArm, BodyMeasure.Forearm,
            BodyMeasure.Bicep, BodyMeasure.Elbow, BodyMeasure.Wrist, BodyMeasure.Hand]),
        ("Legs", "腿部", false, [BodyMeasure.Inseam, BodyMeasure.Thigh, BodyMeasure.Knee, BodyMeasure.Calf]),
        ("Diagnostics", "诊断", false, [])
    ];

    private sealed record Parameter(string Label, BodyMeasure? Measure, BodyParameterValue Value, BodyParameterToggle Guide, BodyParameterToggle? Pin);
    private readonly Dictionary<string, Parameter> fields = new(StringComparer.Ordinal);
    private readonly HashSet<string> availableGuides = new(StringComparer.Ordinal);
    private readonly List<(BodyMeasure[] Measures, BodyParameterToggle Toggle)> groupPins = [];
    private readonly Label note = StudioStyle.Label("", StudioStyle.Muted);
    private readonly TableLayoutPanel global = Stack();
    private readonly BodyParameterScroller scroller;
    private readonly ToolTip tips = new();
    private readonly string rangePreferencesPath;
    private readonly CheckBox scaleByHeight = RangeCheck("参考滑轨随身高变化", "bodyRangeScaleByHeight");
    private readonly CheckBox unlockRanges = RangeCheck("调整参考滑轨", "bodyRangeUnlock");
    private readonly NumericUpDown rangeMultiplier = new() { Name = "bodyRangeMultiplier", AccessibleName = "滑轨倍率",
        Minimum = BodyRangePreferences.MinimumMultiplier, Maximum = BodyRangePreferences.MaximumMultiplier,
        DecimalPlaces = 1, Increment = .1m, Width = 64, Anchor = AnchorStyles.Left };
    private readonly Label rangeStatus = StudioStyle.Label("", StudioStyle.Muted);
    private BodyRangePreferences rangePreferences;
    private ExactBodyMeasurement? rangeMeasurement;
    private float? rangeHeightTarget;
    private string? inspectedRange;
    private bool updating, rangeFrozen;

    internal event Action<BodyMeasure, float>? TargetChanged, GestureChanged;
    internal event Action<BodyMeasure, bool>? PinChanged;
    internal event Action<BodyMeasure[], bool>? GroupPinChanged;
    internal event Action? GestureStarted, GuidesChanged;
    internal event Action<bool>? GestureFinished;
    internal IEnumerable<string> SelectedGuides => fields.Where(row => availableGuides.Contains(row.Key) &&
        (row.Value.Guide.Checked || row.Value.Pin?.Checked == true)).Select(row => row.Key);

    internal BodyMeasurementReadout(string? rangePreferencesPath = null)
    {
        this.rangePreferencesPath = Path.GetFullPath(rangePreferencesPath ?? BodyRangePreferences.DefaultPath);
        rangePreferences = BodyRangePreferences.Read(this.rangePreferencesPath);
        Name = "bodyMeasurementReadout";
        Dock = DockStyle.Fill;
        BackColor = BodyParameterStyle.Panel;
        var content = Stack();
        content.Dock = DockStyle.None;
        content.Padding = new Padding(8, 4, 3, 6);
        note.MaximumSize = new Size(300, 0);
        note.Margin = new Padding(0, 3, 0, 6);
        Add(content, note);
        scroller = new(content, constrainContentWidth: true) { Name = "bodyParameterScroll" };
        Controls.Add(scroller);
        foreach (var (id, label, expanded, members) in Groups)
        {
            var group = Stack();
            group.Margin = new Padding(0, 0, 0, 6);
            group.BackColor = BodyParameterStyle.Group;
            var heading = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1,
                Margin = Padding.Empty, BackColor = BodyParameterStyle.Heading, Height = 25 };
            heading.ColumnStyles.Add(new(SizeType.Percent, 100));
            heading.ColumnStyles.Add(new(SizeType.Absolute, 24));
            var toggle = new StudioDisclosure(label) { Name = "bodyParameterGroup" + id, Dock = DockStyle.Fill };
            heading.Height = toggle.Height;
            var body = Stack();
            body.Padding = new Padding(6, 1, 3, 3);
            body.Visible = expanded;
            bool open = expanded;
            toggle.Expanded = open;
            toggle.Click += (_, _) =>
            {
                open = !open;
                body.Visible = open;
                toggle.Expanded = open;
                scroller.Reveal(toggle);
            };
            toggle.Enter += (_, _) => scroller.Reveal(toggle);
            heading.Controls.Add(toggle, 0, 0);
            if (members.Length != 0)
            {
                var all = new BodyParameterToggle("bodyParameterGroup" + id + "Pin", "固定" + label + "的可编辑尺寸")
                {
                    Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = BodyParameterStyle.Heading, AutoCheck = false
                };
                tips.SetToolTip(all, "固定或解除本组全部可编辑尺寸");
                all.Click += (_, _) => GroupPinChanged?.Invoke(members, all.CheckState != CheckState.Checked);
                all.Enter += (_, _) => scroller.Reveal(all);
                heading.Controls.Add(all, 1, 0);
                groupPins.Add((members, all));
            }
            Add(group, heading);
            if (id == "Global")
                Add(body, global);
            var rows = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
            rows.ColumnStyles.Add(new(SizeType.Percent, 34));
            rows.ColumnStyles.Add(new(SizeType.Percent, 66));
            rows.ColumnStyles.Add(new(SizeType.Absolute, 23));
            rows.ColumnStyles.Add(new(SizeType.Absolute, 21));
            foreach (var measure in members)
                AddMeasure(rows, ExactBodyTargetSolver.Name(measure), ExactBodyTargetSolver.Label(measure), measure);
            if (id == "Diagnostics")
            {
                AddMeasure(rows, "Shoulder Height", "肩高", null);
                AddMeasure(rows, "Rise", "裆高", null);
            }
            Add(body, rows);
            Add(group, body);
            Add(content, group);

        }
        AddRangeOptions(content);
        RefreshRanges();
    }

    private void AddRangeOptions(TableLayoutPanel content)
    {
        var options = Stack();
        options.Name = "bodyRangeOptions";
        options.AccessibleName = "参考滑轨";
        options.BackColor = BodyParameterStyle.Group;
        options.Margin = new Padding(0, 0, 0, 6);
        var heading = new Label { Text = "参考滑轨", BackColor = BodyParameterStyle.Heading, ForeColor = BodyParameterStyle.Text,
            Margin = Padding.Empty, Padding = new Padding(5, 0, 0, 0), TextAlign = ContentAlignment.MiddleLeft, Height = 25, Dock = DockStyle.Fill };
        Add(options, heading);
        var controls = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty, Padding = new Padding(6, 3, 5, 5) };
        controls.ColumnStyles.Add(new(SizeType.Percent, 100));
        controls.ColumnStyles.Add(new(SizeType.AutoSize));
        controls.Controls.Add(scaleByHeight, 0, controls.RowCount++);
        controls.SetColumnSpan(scaleByHeight, 2);
        controls.Controls.Add(unlockRanges, 0, controls.RowCount++);
        controls.SetColumnSpan(unlockRanges, 2);
        var multiplierLabel = StudioStyle.Label("滑轨倍率", BodyParameterStyle.Text);
        multiplierLabel.Anchor = AnchorStyles.Left;
        controls.Controls.Add(multiplierLabel, 0, controls.RowCount);
        controls.Controls.Add(rangeMultiplier, 1, controls.RowCount++);
        StudioStyle.Input(rangeMultiplier);
        rangeStatus.Name = "bodyRangeStatus";
        rangeStatus.Margin = new Padding(0, 4, 0, 1);
        controls.Controls.Add(rangeStatus, 0, controls.RowCount++);
        controls.SetColumnSpan(rangeStatus, 2);
        options.SizeChanged += (_, _) => rangeStatus.MaximumSize = new Size(Math.Max(1, options.ClientSize.Width - 11), 0);
        Add(options, controls);
        Add(content, options);

        scaleByHeight.Checked = rangePreferences.ScaleByHeight;
        unlockRanges.Checked = rangePreferences.Unlocked;
        rangeMultiplier.Value = rangePreferences.Multiplier;
        scaleByHeight.CheckedChanged += (_, _) => UpdateRangePreferences();
        unlockRanges.CheckedChanged += (_, _) => UpdateRangePreferences();
        rangeMultiplier.ValueChanged += (_, _) => UpdateRangePreferences();
        foreach (Control option in new Control[] { scaleByHeight, unlockRanges, rangeMultiplier })
            option.Enter += (_, _) => scroller.Reveal(option);
        tips.SetToolTip(scaleByHeight, "用已固定的身高目标或当前人物实测身高计算 Creator 滑轨。");
        tips.SetToolTip(unlockRanges, "以 Creator 滑轨区间中点为中心，按倍率扩大区间。");
        tips.SetToolTip(rangeMultiplier, "启用「调整参考滑轨」时生效，1.0–5.0 倍。");
    }

    private static CheckBox RangeCheck(string caption, string name) => new StudioCheckBox() { Text = caption, Name = name,
        AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = BodyParameterStyle.Text, BackColor = BodyParameterStyle.Group,
        Margin = new Padding(0, 1, 0, 1) };

    private void UpdateRangePreferences()
    {
        rangePreferences = new(scaleByHeight.Checked, unlockRanges.Checked, rangeMultiplier.Value);
        rangePreferences.Save(rangePreferencesPath);
        RefreshRanges();
    }

    private void RefreshRanges()
    {
        if (rangeFrozen)
            return;
        var ranges = rangeMeasurement?.CreatorRanges(rangeHeightTarget, rangePreferences.ScaleByHeight);
        scaleByHeight.Enabled = unlockRanges.Enabled = ranges is not null;
        rangeMultiplier.Enabled = ranges is not null && rangePreferences.Unlocked;
        foreach (var (name, row) in fields)
        {
            (decimal Minimum, decimal Maximum)? range = null;
            if (ranges?.TryGetValue(name, out var interval) == true)
            {
                var track = rangePreferences.Track(interval);
                range = ((decimal)track.Minimum, (decimal)track.Maximum);
            }
            row.Value.SetCreatorRange(range);
            string interaction = row.Measure.HasValue
                ? "单击输入厘米。按住 Shift 拖动加快，按住 Ctrl 拖动微调。"
                : "只读测量。";
            string description = row.Value.RangeDescription is { } limits ? limits + "。" + interaction : interaction;
            foreach (Control control in row.Value.Controls)
                tips.SetToolTip(control, description);
        }
        UpdateRangeStatus();
    }

    private void UpdateRangeStatus()
    {
        if (inspectedRange is { } name && fields.TryGetValue(name, out var row) && row.Value.RangeDescription is { } limits)
            rangeStatus.Text = $"{row.Label} · {limits}";
        else
            rangeStatus.Text = scaleByHeight.Enabled ? "Creator 区间用于滑轨显示和拖动灵敏度。" :
                "当前人物的 Creator 参考区间不可用。";
    }

    private void AddMeasure(TableLayoutPanel rows, string name, string caption, BodyMeasure? measure)
    {
        string prefix = "bodyExact" + name.Replace(" ", "", StringComparison.Ordinal);
        int row = rows.RowCount++;
        rows.RowStyles.Add(new(SizeType.Absolute, 24));
        var label = new Label { Text = caption, Name = prefix, Dock = DockStyle.Fill, Margin = new Padding(1, 0, 3, 0),
            ForeColor = measure.HasValue ? BodyParameterStyle.Text : BodyParameterStyle.Muted,
            TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
        decimal? step = measure switch
        {
            BodyMeasure.ShoulderApex or BodyMeasure.NeckLength => .01m,
            BodyMeasure.Shoulder or BodyMeasure.BustSpan or BodyMeasure.FrontInterscye or BodyMeasure.NeckToWaist or BodyMeasure.NeckBase => .05m,
            null => null,
            _ => .25m
        };
        bool fineDrag = measure is { } dimension && !ExactBodyTargetSolver.Measures.Contains(dimension);
        var value = new BodyParameterValue(prefix, caption, step, measurementTarget: measure.HasValue, fineDrag: fineDrag);
        var guide = new BodyParameterToggle(prefix + "Guide", "显示" + caption + "测量线", guide: true)
        {
            Dock = DockStyle.Fill, BackColor = BodyParameterStyle.Group, Margin = Padding.Empty
        };
        BodyParameterToggle? pin = null;
        if (measure is { } axis)
        {
            value.Margin = new Padding(0, 1, 0, 0);
            var rowPin = new BodyParameterToggle(prefix + "Pin", "固定" + caption)
            {
                Dock = DockStyle.Fill, BackColor = BodyParameterStyle.Group, Margin = Padding.Empty
            };
            rowPin.CheckedChanged += (_, _) =>
            {
                if (!updating)
                    PinChanged?.Invoke(axis, rowPin.Checked);
            };
            rowPin.Enter += (_, _) => scroller.Reveal(rowPin);
            tips.SetToolTip(rowPin, "固定当前尺寸或解除固定");
            value.Committed += amount => TargetChanged?.Invoke(axis, (float)amount);
            value.DragStarted += () =>
            {
                rangeFrozen = true;
                GestureStarted?.Invoke();
            };
            value.Dragged += amount => GestureChanged?.Invoke(axis, (float)amount);
            value.DragFinished += (commit, amount) =>
            {
                rangeFrozen = false;
                if (GestureFinished is not null)
                    GestureFinished.Invoke(commit);
                else if (commit)
                    TargetChanged?.Invoke(axis, (float)amount);
                RefreshRanges();
            };
            rows.Controls.Add(rowPin, 2, row);
            pin = rowPin;
        }
        guide.CheckedChanged += (_, _) =>
        {
            if (!updating)
                GuidesChanged?.Invoke();
        };
        guide.Enter += (_, _) => scroller.Reveal(guide);
        tips.SetToolTip(guide, "单独显示这条测量线");
        rows.Controls.Add(label, 0, row);
        rows.Controls.Add(value, 1, row);
        rows.Controls.Add(guide, 3, row);
        fields.Add(name, new(caption, measure, value, guide, pin));
        foreach (Control control in value.Controls)
        {
            control.MouseEnter += (_, _) => InspectRange();
            control.Enter += (_, _) =>
            {
                scroller.Reveal(control);
                InspectRange();
            };
        }

        void InspectRange()
        {
            inspectedRange = name;
            UpdateRangeStatus();
        }
    }

    internal void MountGlobalControls(Control control)
    {
        if (control.Parent != global)
        {
            global.RowCount = 1;
            global.Controls.Add(control, 0, 0);
        }
    }

    internal void CancelGesture()
    {
        foreach (var row in fields.Values)
            if (row.Value.CancelDrag())
                break;
    }

    internal void Begin(ExactBodyMeasurement measurements)
    {
        rangeFrozen = false;
        inspectedRange = null;
        availableGuides.Clear();
        updating = true;
        try
        {
            foreach (var (name, row) in fields)
            {
                row.Guide.Checked = name == "Height";
                if (measurements.Contours?.ContainsKey(name) == true)
                    availableGuides.Add(name);
                row.Guide.Enabled = availableGuides.Contains(name);
                if (row.Measure is not { } measure || measurements.Values?.TryGetValue(name, out float original) != true)
                    continue;
                float range = BodyParametersPanel.ExactDragRange(measure, original);
                var bounds = BodyParametersPanel.ExactInputBounds;
                row.Value.SetRange(bounds.Minimum, bounds.Maximum);
                row.Value.SetFallbackTrack(Cm(original - range), Cm(original + range));
            }
        }
        finally { updating = false; }
        scroller.ScrollToStart();
        Display(measurements, measurements, measurements, null);
    }

    internal void Display(ExactBodyMeasurement baseline, ExactBodyMeasurement shown, ExactBodyMeasurement draft,
        BodyMeasurements? target, IReadOnlyCollection<BodyMeasure>? pinned = null, BodyMeasurements neckReference = default,
        BodyMeasure? unmet = null)
    {
        rangeMeasurement = draft;
        rangeHeightTarget = target is { Height: > 0 } height && (pinned?.Contains(BodyMeasure.Height) ?? true) ? height.Height : null;
        RefreshRanges();
        bool canEdit = draft.Values is not null;
        note.Visible = shown.Values is null;
        note.Text = shown.Unavailable ?? "";
        note.ForeColor = StudioStyle.Second;
        updating = true;
        try
        {
            foreach (var (name, row) in fields)
            {
                bool isPinned = row.Measure is { } axis && pinned?.Contains(axis) == true;
                float current = 0;
                bool available = shown.Values?.TryGetValue(name, out current) == true;
                decimal? wanted = row.Measure is { } editable && target is { } request && request[editable] > 0
                    ? Cm(request[editable]) : null;
                string description = available ? $"{name} {current:0.000000} cm" : name;
                if (available && baseline.Values?.TryGetValue(name, out float original) == true)
                    description += $"，变化 {current - original:+0.00;-0.00;0.00} cm";
                bool canEditRow = available && row.Measure.HasValue && CanEditMeasurement(name);
                if (!rangeFrozen && row.Measure is { } neck && ExactBodyTargetSolver.NeckDimensions.Contains(neck) &&
                    neckReference[neck] > 0)
                {
                    float reference = neckReference[neck];
                    float range = BodyParametersPanel.ExactDragRange(neck, reference);
                    row.Value.SetFallbackTrack(Cm(reference - range), Cm(reference + range));
                }
                row.Value.Display(available ? Cm(current) : null, wanted, isPinned || wanted.HasValue && pinned is null,
                    canEditRow, description, unmet.HasValue && row.Measure == unmet);
                if (row.Pin is { } pin)
                {
                    pin.Enabled = canEditRow;
                    pin.Checked = isPinned;
                }
            }
            foreach (var (measures, toggle) in groupPins)
            {
                var available = measures.Where(measure => CanEditMeasurement(ExactBodyTargetSolver.Name(measure))).ToArray();
                toggle.Enabled = available.Length != 0;
                int count = available.Count(measure => pinned?.Contains(measure) == true);
                toggle.CheckState = count == 0 ? CheckState.Unchecked :
                    count == available.Length ? CheckState.Checked : CheckState.Indeterminate;
            }
        }
        finally { updating = false; }

        bool CanEditMeasurement(string name) => canEdit && baseline.Values?.ContainsKey(name) == true &&
            draft.Values!.ContainsKey(name);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            tips.Dispose();
        base.Dispose(disposing);
    }

    private static decimal Cm(float value) => value >= (float)decimal.MaxValue ? decimal.MaxValue :
        value <= (float)decimal.MinValue ? decimal.MinValue : decimal.Round((decimal)value, 2);

    private static TableLayoutPanel Stack()
    {
        var stack = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty };
        stack.ColumnStyles.Add(new(SizeType.Percent, 100));
        return stack;
    }

    private static void Add(TableLayoutPanel parent, Control control) => parent.Controls.Add(control, 0, parent.RowCount++);
}
