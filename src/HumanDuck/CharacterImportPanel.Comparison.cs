using System.Numerics;

namespace HumanDuck;

internal sealed partial class CharacterImportPanel
{
    private readonly RadioButton compareOverlay = StudioStyle.Choice("双层叠加", false);
    private readonly TableLayoutPanel overlaySettings = Rows();
    private readonly CheckBox sourceMatcap = FitOption("importSourceMatcap", "灰材质（Matcap）", false);
    private readonly CheckBox fittedMatcap = FitOption("importFittedMatcap", "灰材质（Matcap）", false);
    private readonly CheckBox fittedGuides = FitOption("importFittedGuides", "拓扑引导贴图", true);
    private readonly NumericUpDown sourceOpacity = OpacityInput("importSourceOpacity");
    private readonly NumericUpDown fittedOpacity = OpacityInput("importFittedOpacity");
    private readonly Button sourceColor = StudioStyle.Button("颜色"), fittedColor = StudioStyle.Button("颜色");
    private readonly ComboBox overlayOrder = new() { Name = "importOverlayOrder", DropDownStyle = ComboBoxStyle.DropDownList,
        Dock = DockStyle.Fill };
    private Vector3 sourceTint = ImportComparisonStyle.Default.Source.Color;
    private Vector3 fittedTint = ImportComparisonStyle.Default.Fitted.Color;

    internal event Action? OverlayRequested;
    internal event Action<ImportComparisonStyle>? OverlayStyleChanged;

    internal ImportComparisonStyle OverlayStyle => new(new(sourceMatcap.Checked, (float)sourceOpacity.Value / 100, sourceTint),
        new(fittedMatcap.Checked, (float)fittedOpacity.Value / 100, fittedTint), (ImportComparisonOrder)overlayOrder.SelectedIndex,
        fittedGuides.Checked);

    private Control BuildImportOverlaySettings()
    {
        compareOverlay.Name = "importCompareOverlay";
        overlaySettings.Name = "importOverlaySettings";
        overlaySettings.BackColor = StudioStyle.Raised;
        overlaySettings.Padding = new Padding(8, 5, 8, 7);
        overlaySettings.Margin = new Padding(0, 8, 0, 4);
        overlaySettings.Visible = false;
        sourceColor.Name = "importSourceColor";
        fittedColor.Name = "importFittedColor";
        AddLayer("原始网格", sourceMatcap, sourceOpacity, sourceColor);
        AddLayer("拟合结果", fittedMatcap, fittedOpacity, fittedColor);
        overlaySettings.Controls.Add(fittedGuides);
        fittedGuides.CheckedChanged += (_, _) => Changed();
        overlayOrder.Items.AddRange(["自然遮挡", "原始在前", "拟合在前"]);
        overlayOrder.SelectedIndex = 0;
        overlayOrder.AccessibleName = "叠放顺序";
        StudioStyle.Input(overlayOrder);
        overlaySettings.Controls.Add(StudioStyle.Label("叠放顺序", StudioStyle.Muted));
        overlaySettings.Controls.Add(overlayOrder);
        overlayOrder.SelectedIndexChanged += (_, _) => Changed();
        sourceColor.Click += (_, _) => PickColor(true);
        fittedColor.Click += (_, _) => PickColor(false);
        RefreshControls();
        return overlaySettings;

        void AddLayer(string label, CheckBox matcap, NumericUpDown opacity, Button color)
        {
            overlaySettings.Controls.Add(StudioStyle.Heading(label, 10));
            overlaySettings.Controls.Add(matcap);
            var row = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty };
            row.Controls.AddRange([StudioStyle.Label("不透明度 %", StudioStyle.Muted), opacity, color]);
            overlaySettings.Controls.Add(row);
            opacity.AccessibleName = label + "不透明度";
            color.AccessibleName = label + "灰材质颜色";
            matcap.CheckedChanged += (_, _) => Changed();
            opacity.ValueChanged += (_, _) => Changed();
        }
    }

    private void PickColor(bool source)
    {
        using var picker = new ColorDialog { FullOpen = true, Color = DisplayTint(source ? sourceTint : fittedTint) };
        if (picker.ShowDialog(this) != DialogResult.OK)
            return;
        var tint = new Vector3(ToLinear(picker.Color.R), ToLinear(picker.Color.G), ToLinear(picker.Color.B));
        if (source)
            sourceTint = tint;
        else
            fittedTint = tint;
        Changed();
    }

    private void Changed()
    {
        RefreshControls();
        if (compareOverlay.Checked)
            OverlayStyleChanged?.Invoke(OverlayStyle);
    }

    private void RefreshControls()
    {
        sourceOpacity.Enabled = sourceColor.Enabled = sourceMatcap.Checked;
        fittedOpacity.Enabled = fittedColor.Enabled = fittedMatcap.Checked;
        var guides = CreatorImportGuideSet.Availability;
        fittedGuides.Enabled = fittedMatcap.Checked && (guides.Head || guides.Body);
        fittedGuides.Text = guides switch
        {
            (true, true) => "拓扑引导贴图",
            (true, false) => "拓扑引导贴图（仅头部）",
            (false, true) => "拓扑引导贴图（仅身体）",
            _ => "拓扑引导贴图（本机缓存不可用）"
        };
        overlayOrder.Enabled = sourceMatcap.Checked && fittedMatcap.Checked;
        sourceColor.BackColor = DisplayTint(sourceTint);
        fittedColor.BackColor = DisplayTint(fittedTint);
        sourceColor.ForeColor = ViewportBackgroundPicker.ContrastFor(sourceColor.BackColor);
        fittedColor.ForeColor = ViewportBackgroundPicker.ContrastFor(fittedColor.BackColor);
    }

    private static NumericUpDown OpacityInput(string name)
    {
        var field = new NumericUpDown { Name = name, Minimum = 0, Maximum = 100, Value = 100, Width = 62 };
        StudioStyle.Input(field);
        return field;
    }

    private static Color DisplayTint(Vector3 tint) => Color.FromArgb(ToSrgb(tint.X), ToSrgb(tint.Y), ToSrgb(tint.Z));
    private static int ToSrgb(float value) => (int)MathF.Round(255 * (value <= .0031308f ? 12.92f * value : 1.055f * MathF.Pow(value, 1 / 2.4f) - .055f));
    private static float ToLinear(byte encoded)
    {
        float value = encoded / 255f;
        return value <= .04045f ? value / 12.92f : MathF.Pow((value + .055f) / 1.055f, 2.4f);
    }
}
