using System.Numerics;
using System.Drawing.Drawing2D;

namespace HumanDuck;

internal enum MouthPage { TeethShape, LashStyle, TeethMaterial, LashMaterial }

internal sealed record MouthEditState(TeethParameters Teeth, MouthAppearance Appearance, float Variation = 0)
{
    internal TeethParameters ResolvedTeeth => Teeth.WithVariation(Variation);
}

internal sealed class MouthEditPanel : UserControl
{
    private readonly RadioButton[] modes;
    private readonly Panel[] pages;
    private readonly ComboBox tooth = new() { DropDownStyle = ComboBoxStyle.DropDownList, Name = "toothMeasure" };
    private readonly NumericUpDown strength = new() { DecimalPlaces = 2, Increment = .05m, Name = "toothStrength" };
    private readonly NumericUpDown variation = Fraction("toothVariation");
    private readonly BodyParameterValue jaw = MaterialValue("previewJawValue", "张嘴预览");
    private readonly CheckBox blink = new StudioCheckBox() { Text = "闭眼预览", AutoSize = true, Name = "previewBlink" };
    private readonly DentalDiagram diagram = new() { Dock = DockStyle.Top, Height = 260, Name = "teethControlDiagram" };
    private readonly RadioButton[] styles;
    private readonly CheckBox showLashes = new StudioCheckBox() { Text = "显示睫毛", AutoSize = true, Name = "showLashes" };
    private readonly BodyParameterValue plaqueAmount = MaterialValue("plaqueAmount", "牙垢量");
    private readonly BodyParameterValue melanin = MaterialValue("lashMelanin", "睫毛黑色素");
    private readonly BodyParameterValue redness = MaterialValue("lashRedness", "睫毛红色素");
    private readonly BodyParameterValue roughness = MaterialValue("lashRoughness", "睫毛粗糙度");
    private readonly Button teethColor = StudioStyle.Button("牙釉质");
    private readonly Button gumColor = StudioStyle.Button("牙龈");
    private readonly Button plaqueColor = StudioStyle.Button("牙垢");
    private readonly Button lashColor = StudioStyle.Button("睫毛染色");
    private readonly Button undo = StudioStyle.Button("撤销");
    private readonly Button redo = StudioStyle.Button("重做");
    private readonly Button reset = StudioStyle.Button("重置本次");
    private readonly Button apply = StudioStyle.Button("应用牙齿与睫毛", primary: true);
    private readonly Button cancel = StudioStyle.Button("取消");
    private readonly Label status = StudioStyle.Label("", StudioStyle.Muted);
    private readonly Control jawRow;
    private readonly Panel modelTabs, materialTabs, blinkRow;
    private readonly TableLayoutPanel toothShapeFields, toothMaterialFields;
    private readonly MaterialSection toothShapeSection;
    private readonly Button strengthReset = ResetProperty("toothStrengthReset", "当前牙齿参数");
    private readonly Button variationReset = ResetProperty("toothVariationReset", "牙列变化");
    private readonly BodyParameterScroller scroll;
    private MouthAppearance originalAppearance = MouthAppearance.Default;
    private LashStyle authoredStyle;
    private bool updating;
    private decimal jawOpen = .55m, jawDragStart;
    private MouthEditState state = new(default, MouthAppearance.Default);

    internal event Action<ToothMeasure, float>? ToothChanged;
    internal event Action<ToothMeasure>? ToothDragStarted;
    internal event Action<ToothMeasure, float>? ToothDragged;
    internal event Action? AppearanceDragStarted;
    internal event Action<MouthAppearance>? AppearanceDragged;
    internal event Action<bool>? EditDragFinished;
    internal event Action<float>? VariationChanged;
    internal event Action<MouthAppearance>? AppearanceChanged;
    internal event Action<MouthPage>? PageChanged;
    internal event Action? PoseChanged, ResetRequested, ApplyRequested, CancelRequested;
    internal event Action<bool>? HistoryRequested;
    internal MouthPage Page { get; private set; }
    internal float Jaw => (float)jawOpen;
    internal bool Blink => blink.Checked;

    internal MouthEditPanel()
    {
        Dock = DockStyle.Fill;
        BackColor = StudioStyle.Surface;
        ForeColor = StudioStyle.Text;
        tooth.Items.AddRange(DentalDiagram.MeasureNames);
        StudioStyle.Input(tooth);
        tooth.DropDownWidth = LogicalToDeviceUnits(150);
        StudioStyle.Input(strength);
        StudioStyle.Input(variation);
        var modelModes = Grid(2);
        modelModes.AutoSize = false;
        modelModes.Height = 35;
        modelModes.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var materialModes = Grid(2);
        modes = new[] { "牙齿模型", "睫毛款式", "牙齿材质", "睫毛材质" }
            .Select((name, i) => Choice(i < 2 ? modelModes : materialModes, name, i % 2, () => SetPage((MouthPage)i))).ToArray();
        modelTabs = Stack(StudioStyle.Label("模型", StudioStyle.Muted), modelModes);
        materialTabs = materialModes;

        jaw.Name = "previewJaw";
        int captionWidth = LogicalToDeviceUnits(112);
        jawRow = MaterialPanelControls.Property("张嘴预览", jaw, captionWidth: captionWidth);
        toothShapeFields = MaterialPanelControls.Stack(diagram,
            MaterialPanelControls.Property(tooth, strength, strengthReset, captionWidth),
            MaterialPanelControls.Property("牙列变化", variation, variationReset, captionWidth));
        MaterialPanelControls.Add(toothShapeFields, jawRow);
        toothShapeSection = new MaterialSection("teethShapeParameters", "参数", toothShapeFields, expanded: true);
        var styleGrid = Grid(2);
        styles = new[] { "无睫毛", "短 · 稀疏", "短 · 细密", "短 · 轻盈", "长 · 微卷", "长 · 卷翘", "长 · 浓密" }
            .Select((name, i) => Choice(styleGrid, name, i,
                () => ChangeAppearance(state.Appearance with
                {
                    LashStyle = (LashStyle)i, LashesEnabled = i != 0, LashStyleOverride = true
                })))
            .ToArray();
        for (int i = 0; i < styles.Length; i++)
        {
            var image = DrawLashSample(i);
            styles[i].Name = "lashStyle" + i;
            styles[i].Image = image;
            styles[i].TextImageRelation = TextImageRelation.ImageAboveText;
            styles[i].MinimumSize = new(84, 64);
            styles[i].Disposed += (_, _) => image.Dispose();
        }
        var lashStyles = Stack(styleGrid, showLashes);
        teethColor.Name = "teethColor";
        gumColor.Name = "gumColor";
        plaqueColor.Name = "plaqueColor";
        lashColor.Name = "lashDyeColor";
        toothMaterialFields = Stack(new MaterialSection("toothMaterialSection", "牙齿与牙龈材质",
            MaterialPanelControls.Stack(
                MaterialProperty("牙釉质", teethColor, a => a with { TeethColor = originalAppearance.TeethColor }),
                MaterialProperty("牙龈", gumColor, a => a with { GumColor = originalAppearance.GumColor }),
                MaterialProperty("牙垢", plaqueColor, a => a with { PlaqueColor = originalAppearance.PlaqueColor }),
                MaterialProperty("牙垢量", plaqueAmount, a => a with { PlaqueAmount = originalAppearance.PlaqueAmount })),
            expanded: true));
        var lashMaterials = Stack(new MaterialSection("lashMaterialSection", "睫毛材质",
            MaterialPanelControls.Stack(
                MaterialProperty("睫毛染色", lashColor, a => a with { LashDyeColor = originalAppearance.LashDyeColor }),
                MaterialProperty("黑色素", melanin, a => a with { LashMelanin = originalAppearance.LashMelanin }),
                MaterialProperty("红色素", redness, a => a with { LashRedness = originalAppearance.LashRedness }),
                MaterialProperty("粗糙度", roughness, a => a with { LashRoughness = originalAppearance.LashRoughness })),
            expanded: true));
        pages = [toothShapeSection, lashStyles, toothMaterialFields, lashMaterials];
        blinkRow = Row(blink);
        status.AutoSize = false;
        status.AutoEllipsis = true;
        status.Height = 19;
        var content = Stack(paneWidth: true, [modelTabs, materialTabs, blinkRow, .. pages]);
        scroll = MaterialPanelControls.Scroll(content);
        var footer = MaterialPanelControls.Stack(Row(undo, redo, reset), status, StudioStyle.CommitRow(apply, cancel));
        footer.Dock = DockStyle.Bottom;
        footer.BackColor = BodyParameterStyle.Group;
        footer.Padding = new(8, 4, 4, 4);
        Controls.Add(scroll);
        Controls.Add(footer);
        scroll.SizeChanged += (_, _) => FitDiagram();
        content.SizeChanged += (_, _) => FitDiagram();
        toothShapeSection.ExpansionChanged += _ => FitDiagram();

        tooth.SelectedIndexChanged += (_, _) =>
        {
            if (tooth.SelectedIndex >= 0)
                SelectTooth((ToothMeasure)tooth.SelectedIndex);
        };
        strength.ValueChanged += (_, _) =>
        {
            if (!updating && tooth.SelectedIndex >= 0)
                ToothChanged?.Invoke((ToothMeasure)tooth.SelectedIndex, (float)strength.Value);
        };
        strengthReset.Click += (_, _) => strength.Value = 0;
        variationReset.Click += (_, _) => variation.Value = 0;
        diagram.MeasureSelected += SelectTooth;
        diagram.DragStarted += measure => ToothDragStarted?.Invoke(measure);
        diagram.MeasureDragged += (measure, delta) => ToothDragged?.Invoke(measure, delta);
        diagram.DragFinished += commit => EditDragFinished?.Invoke(commit);
        variation.ValueChanged += (_, _) =>
        {
            if (!updating)
                VariationChanged?.Invoke((float)variation.Value);
        };
        jaw.Committed += SetJaw;
        jaw.DragStarted += () => jawDragStart = jawOpen;
        jaw.Dragged += SetJaw;
        jaw.DragFinished += (commit, amount) => SetJaw(commit ? amount : jawDragStart);
        blink.CheckedChanged += (_, _) => { if (!updating) PoseChanged?.Invoke(); };
        showLashes.CheckedChanged += (_, _) => ChangeAppearance(state.Appearance with
        {
            LashesEnabled = showLashes.Checked, LashStyleOverride = true,
            LashStyle = showLashes.Checked && state.Appearance.LashStyle == LashStyle.None
                ? authoredStyle != LashStyle.None ? authoredStyle : LashStyle.ShortFine
                : state.Appearance.LashStyle
        });
        WireMaterialValue(plaqueAmount, (a, v) => a with { PlaqueAmount = v });
        WireMaterialValue(melanin, (a, v) => a with { LashMelanin = v });
        WireMaterialValue(redness, (a, v) => a with { LashRedness = v });
        WireMaterialValue(roughness, (a, v) => a with { LashRoughness = v });
        WireSwatch(teethColor, a => a.TeethColor, (a, color) => a with { TeethColor = color });
        WireSwatch(gumColor, a => a.GumColor, (a, color) => a with { GumColor = color });
        WireSwatch(plaqueColor, a => a.PlaqueColor, (a, color) => a with { PlaqueColor = color });
        WireSwatch(lashColor, a => a.LashDyeColor, (a, color) => a with { LashDyeColor = color });
        undo.Click += (_, _) => HistoryRequested?.Invoke(false);
        redo.Click += (_, _) => HistoryRequested?.Invoke(true);
        reset.Click += (_, _) => ResetRequested?.Invoke();
        apply.Click += (_, _) => ApplyRequested?.Invoke();
        cancel.Click += (_, _) => CancelRequested?.Invoke();
        SelectTooth(ToothMeasure.ToothLength);
        SetPage(MouthPage.TeethShape);
        DisplayJaw();

        void FitDiagram()
        {
            if (!toothShapeSection.Visible || !toothShapeSection.Expanded || content.Height < diagram.Height)
                return;
            int chromeHeight = content.Height - diagram.Height;
            int height = Math.Clamp(scroll.ClientSize.Height - chromeHeight,
                LogicalToDeviceUnits(140), LogicalToDeviceUnits(260));
            if (diagram.Height != height)
                diagram.Height = height;
        }
    }

    internal bool CancelDrag() => diagram.CancelDrag() || jaw.CancelDrag() || plaqueAmount.CancelDrag() ||
        melanin.CancelDrag() || redness.CancelDrag() || roughness.CancelDrag();

    internal void Begin(MouthPage page, MouthEditState original, LashStyle nativeStyle = LashStyle.None)
    {
        originalAppearance = original.Appearance;
        authoredStyle = nativeStyle;
        updating = true;
        jawOpen = .55m;
        DisplayJaw();
        blink.Checked = false;
        updating = false;
        SetPage(page, notify: false);
        toothShapeSection.SetExpanded(true);
        scroll.ScrollToStart();
        Display(original, false, false, false, false);
    }

    internal void SetPage(MouthPage page, bool notify = true)
    {
        if (updating)
            return;
        var previous = Page;
        bool changed = previous != page;
        Page = page;
        updating = true;
        for (int i = 0; i < pages.Length; i++)
        {
            pages[i].Visible = i == (int)page;
            modes[i].Checked = i == (int)page;
        }
        bool model = page is MouthPage.TeethShape or MouthPage.LashStyle;
        modelTabs.Visible = model;
        materialTabs.Visible = !model;
        bool showTeeth = page is MouthPage.TeethShape or MouthPage.TeethMaterial;
        if (showTeeth)
        {
            var destination = page == MouthPage.TeethShape ? toothShapeFields : toothMaterialFields;
            if (jawRow.Parent != destination)
                destination.Controls.Add(jawRow, 0, page == MouthPage.TeethShape ? 3 : 1);
        }
        blinkRow.Visible = !showTeeth;
        updating = false;
        if (changed)
            scroll.ScrollToStart();
        if (changed && notify)
            PageChanged?.Invoke(previous);
    }

    internal void Display(MouthEditState next, bool canUndo, bool canRedo, bool dirty, bool ready)
    {
        state = next;
        updating = true;
        var appearance = next.Appearance;
        strength.Value = (decimal)next.Teeth[(ToothMeasure)tooth.SelectedIndex];
        variation.Value = (decimal)next.Variation;
        strengthReset.Enabled = strength.Value != 0 && !diagram.Capture;
        variationReset.Enabled = variation.Value != 0 && !diagram.Capture;
        var visibleStyle = !appearance.LashesEnabled ? LashStyle.None :
            !appearance.LashStyleOverride && authoredStyle != LashStyle.None ? authoredStyle : appearance.LashStyle;
        for (int i = 0; i < styles.Length; i++)
            styles[i].Checked = i == (int)visibleStyle;
        showLashes.Checked = appearance.LashesEnabled;
        plaqueAmount.Display((decimal)appearance.PlaqueAmount, null, false, true, "拖动或单击输入牙垢量");
        melanin.Display((decimal)appearance.LashMelanin, null, false, true, "调整睫毛底色深浅");
        redness.Display((decimal)appearance.LashRedness, null, false, true, "调整有黑色素时的暖红色调");
        roughness.Display((decimal)appearance.LashRoughness, null, false, true, "拖动或单击输入粗糙度");
        Swatch(teethColor, appearance.TeethColor);
        Swatch(gumColor, appearance.GumColor);
        Swatch(plaqueColor, appearance.PlaqueColor);
        Swatch(lashColor, appearance.LashDyeColor);
        updating = false;
        undo.Enabled = canUndo;
        redo.Enabled = canRedo;
        reset.Enabled = dirty;
        apply.Enabled = dirty && ready;
    }

    internal void SetStatus(string message, bool error = false)
    {
        status.ForeColor = error ? StudioStyle.Second : StudioStyle.Muted;
        status.Text = message;
    }

    private void SelectTooth(ToothMeasure measure)
    {
        if (updating)
            return;
        updating = true;
        tooth.SelectedIndex = (int)measure;
        strength.Minimum = TeethParameters.Minimum(measure);
        strength.Maximum = 1;
        strength.Value = (decimal)state.Teeth[measure];
        strengthReset.Enabled = strength.Value != 0 && !diagram.Capture;
        diagram.Selected = measure;
        updating = false;
    }

    private void SetJaw(decimal amount)
    {
        if (updating || amount == jawOpen)
            return;
        jawOpen = amount;
        DisplayJaw();
        PoseChanged?.Invoke();
    }

    private void DisplayJaw() => jaw.Display(jawOpen, null, false, true, "拖动或输入张嘴程度");

    private void ChangeAppearance(MouthAppearance appearance)
    {
        if (!updating)
            AppearanceChanged?.Invoke(appearance);
    }

    private void PickColor(Vector3 initial, Func<Vector3, MouthAppearance> applyColor)
    {
        using var dialog = new ColorDialog { FullOpen = true, Color = DisplayColor(initial) };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            ChangeAppearance(applyColor(new(Linear(dialog.Color.R), Linear(dialog.Color.G), Linear(dialog.Color.B))));
    }

    private void WireSwatch(Button button, Func<MouthAppearance, Vector3> current,
        Func<MouthAppearance, Vector3, MouthAppearance> update)
    {
        button.EnabledChanged += (_, _) => Swatch(button, current(state.Appearance));
        button.Click += (_, _) => PickColor(current(state.Appearance), value => update(state.Appearance, value));
    }

    private Control MaterialProperty(string label, Control value, Func<MouthAppearance, MouthAppearance> reset)
    {
        var button = ResetProperty((value is BodyParameterValue field ? field.Input!.Name : value.Name) + "Reset", label);
        button.Click += (_, _) => ChangeAppearance(reset(state.Appearance));
        return MaterialPanelControls.Property(label, value, button);
    }

    private static Button ResetProperty(string name, string label)
    {
        var button = StudioStyle.Button("↶");
        button.Name = name;
        button.Padding = Padding.Empty;
        button.Margin = new Padding(2, 0, 0, 0);
        button.AccessibleName = "重置" + label;
        return button;
    }

    private static BodyParameterValue MaterialValue(string name, string label)
    {
        var value = new BodyParameterValue(name, label, .05m, showMeasurement: false, dragModifiers: true) { Height = 24 };
        value.Input!.Name = name;
        value.Input.AccessibleName = label + "数值";
        value.SetRange(0, 1);
        return value;
    }

    private void WireMaterialValue(BodyParameterValue value, Func<MouthAppearance, float, MouthAppearance> set)
    {
        value.Committed += amount => ChangeAppearance(set(state.Appearance, (float)amount));
        value.DragStarted += () => AppearanceDragStarted?.Invoke();
        value.Dragged += amount => AppearanceDragged?.Invoke(set(state.Appearance, (float)amount));
        value.DragFinished += (committed, amount) =>
        {
            if (committed)
                AppearanceDragged?.Invoke(set(state.Appearance, (float)amount));
            EditDragFinished?.Invoke(committed);
        };
    }

    private static float Linear(byte value)
    {
        float encoded = value / 255f;
        return encoded <= .04045f ? encoded / 12.92f : MathF.Pow((encoded + .055f) / 1.055f, 2.4f);
    }

    private static Color DisplayColor(Vector3 value) => Color.FromArgb(Channel(value.X), Channel(value.Y), Channel(value.Z));
    private static int Channel(float value) => Math.Clamp((int)MathF.Round(255 * (value <= .0031308f ? value * 12.92f :
        1.055f * MathF.Pow(value, 1 / 2.4f) - .055f)), 0, 255);

    private static void Swatch(Button button, Vector3 value)
    {
        button.BackColor = DisplayColor(value);
        button.ForeColor = button.BackColor.GetBrightness() > .55f ? StudioStyle.Surface : StudioStyle.Text;
    }

    internal static Bitmap DrawLashSample(int style)
    {
        var preview = new Bitmap(106, 37);
        using var g = Graphics.FromImage(preview);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var lid = new Pen(StudioStyle.Muted, 1.4f);
        using var hair = new Pen(StudioStyle.Text, style is 2 or 5 ? .8f : style == 6 ? 1.65f : 1.15f);
        g.DrawBezier(lid, 12, 28, 31, 9, 65, 10, 94, 24);
        int count = new[] { 0, 9, 18, 13, 13, 15, 22 }[style];
        float length = new[] { 0, 9f, 12f, 11f, 15f, 17f, 19f }[style];
        float curl = style >= 5 ? 4.5f : 1.8f;
        for (int i = 0; i < count; i++)
        {
            float t = (i + .5f) / count;
            float x = 13 + 80 * t;
            float y = 27.5f - 12 * MathF.Sin(t * MathF.PI * .93f) - 2 * t;
            float span = length * (.38f + .62f * MathF.Sin((t * .92f + .16f) * MathF.PI));
            float lean = (t - .30f) * curl;
            g.DrawBezier(hair, x, y, x + lean * .3f, y - span * .35f,
                x + lean, y - span * .83f, x + lean * 2.2f, Math.Max(1, y - span));
        }
        return preview;
    }

    private static NumericUpDown Fraction(string name) => new()
    { Name = name, Width = 60, Minimum = 0, Maximum = 1, Increment = .05m, DecimalPlaces = 2 };

    private static FlowLayoutPanel Row(params Control[] items)
    {
        var row = new FlowLayoutPanel { AutoSize = true, Margin = Padding.Empty, WrapContents = true };
        row.Controls.AddRange(items);
        return row;
    }

    private static TableLayoutPanel Stack(params Control[] items) => Stack(paneWidth: false, items);

    private static TableLayoutPanel Stack(bool paneWidth, params Control[] items)
    {
        var stack = Grid(1, paneWidth);
        foreach (var item in items)
        {
            item.Dock = DockStyle.Top;
            item.Margin = new Padding(0, 0, 0, 7);
            stack.Controls.Add(item, 0, stack.RowCount++);
        }
        return stack;
    }

    private static TableLayoutPanel Grid(int columns, bool paneWidth = false)
    {
        TableLayoutPanel grid = paneWidth ? new PaneWidthStack() : new();
        grid.Dock = DockStyle.Top;
        grid.AutoSize = true;
        grid.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        grid.ColumnCount = columns;
        for (int i = 0; i < columns; i++)
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / columns));
        return grid;
    }

    private static RadioButton Choice(TableLayoutPanel grid, string name, int index, Action select)
    {
        var button = StudioStyle.Choice(name, false);
        button.Dock = DockStyle.Fill;
        button.Margin = new Padding(0, 0, 4, 4);
        grid.RowCount = Math.Max(grid.RowCount, index / 2 + 1);
        grid.Controls.Add(button, index % 2, index / 2);
        button.CheckedChanged += (_, _) => { if (button.Checked) select(); };
        return button;
    }
}
