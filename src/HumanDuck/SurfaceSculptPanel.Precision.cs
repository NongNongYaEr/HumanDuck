using System.Text.Json;

namespace HumanDuck;

internal sealed partial class SurfaceSculptPanel
{
    internal static readonly SculptBrush[] BrushLibrary =
    [
        SculptBrush.Grab, SculptBrush.Smooth, SculptBrush.Inflate, SculptBrush.Mask,
        SculptBrush.Draw, SculptBrush.DrawSharp, SculptBrush.ClayStrips, SculptBrush.Pinch, SculptBrush.Crease,
        SculptBrush.ScrapeFill, SculptBrush.Flatten, SculptBrush.ElasticGrab, SculptBrush.ContourGrab,
        SculptBrush.Relax, SculptBrush.Scale, SculptBrush.Rotate, SculptBrush.Roll,
        SculptBrush.Nudge, SculptBrush.FineCrease, SculptBrush.Restore
    ];

    private readonly Button brushShelfButton = StudioStyle.Button("笔刷架 ▾");
    private readonly Button scopeMenuButton = StudioStyle.Button("分区 ▾");
    private readonly Button precisionButton = StudioStyle.Button("笔刷细节 ▾");
    private readonly CheckBox poseGrab = BodyParameterStyle.Toggle("在姿态下抓取中性形状", "surfaceSculptPoseGrab");
    private readonly CheckBox screenRadius = BodyParameterStyle.Toggle("像素半径", "surfaceSculptScreenRadius");
    private readonly CheckBox preserveVolume = BodyParameterStyle.Toggle("保体积平滑", "surfaceSculptPreserveVolume");
    private readonly CheckBox faceSetOnly = BodyParameterStyle.Toggle("起笔分区", "surfaceSculptFaceSetOnly");
    private readonly CheckBox ignoreOcclusion = BodyParameterStyle.Toggle("穿透遮挡", "surfaceSculptIgnoreOcclusion");
    private readonly CheckBox penRadius = BodyParameterStyle.Toggle("压感半径", "surfaceSculptPressureRadius");
    private readonly CheckBox penStrength = BodyParameterStyle.Toggle("压感强度", "surfaceSculptPressureStrength", selected: true);
    private readonly ComboBox falloffCurve = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "衰减曲线" };
    private readonly ComboBox strokeMethod = new() { Name = "surfaceSculptStrokeMethod",
        DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "笔迹方式" };
    private readonly ComboBox strokeDirection = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "雕刻轴向" };
    private readonly NumericUpDown spacing = new() { Minimum = 2, Maximum = 100, Value = 16, AccessibleName = "笔迹间距百分比" };
    private readonly NumericUpDown stabilizer = new() { Maximum = 120, Increment = 2, AccessibleName = "稳笔距离像素" };
    private readonly NumericUpDown pressureCurve = new()
        { Minimum = .25m, Maximum = 4, DecimalPlaces = 2, Increment = .1m, Value = 1, AccessibleName = "笔压曲线指数" };
    private readonly NumericUpDown fullPressure = new()
        { Minimum = 10, Maximum = 100, Value = 100, AccessibleName = "满压阈值百分比" };
    private readonly NumericUpDown pressureDeadZone = new()
        { Minimum = 0, Maximum = 40, Value = 0, AccessibleName = "笔压死区百分比" };
    private Control? precisionOptions;
    private decimal faceScreenRadius = 45, bodyScreenRadius = 65;

    internal event Action<Control>? SculptScopeMenuRequested, BrushShelfRequested;
    internal event Action? PoseGrabRequested;
    internal bool PoseGrab => poseGrab.Checked;
    internal SculptBrush SelectedBrush => brush;
    internal bool FaceSetOnly { get => faceSetOnly.Checked; set => faceSetOnly.Checked = value; }
    internal bool IgnoreOcclusion { get => ignoreOcclusion.Checked; set => ignoreOcclusion.Checked = value; }
    internal bool PenPressureActive => penStrength.Checked || penRadius.Checked;
    private decimal ScreenRadius
    {
        get => bodySelected ? bodyScreenRadius : faceScreenRadius;
        set { if (bodySelected) bodyScreenRadius = value; else faceScreenRadius = value; }
    }
    internal decimal CurrentRadius => screenRadius.Checked ? ScreenRadius : Values.Radius;
    internal decimal CurrentStrength => Values.Strength;
    internal bool CanAdjustRadius => brushSettings.Enabled && MouthRegion != SculptMouthRegion.WholeMouth;
    internal bool CanAdjustStrength => brushSettings.Enabled;

    private Control BuildPrecisionSettings()
    {
        foreach (var field in new Control[] { falloffCurve, strokeMethod, strokeDirection, spacing, stabilizer,
            pressureCurve, fullPressure, pressureDeadZone })
            StudioStyle.Input(field);
        falloffCurve.Items.AddRange(["笔刷默认", "平滑", "尖锐", "线性", "球形", "硬边"]);
        strokeMethod.Items.AddRange(["等距笔迹", "单点印章", "空气笔", "三点曲线"]);
        strokeDirection.Items.AddRange(["自由", "X 左右", "Y 上下", "Z 前后", "表面法线"]);
        falloffCurve.SelectedIndex = strokeMethod.SelectedIndex = strokeDirection.SelectedIndex = 0;
        var reset = StudioStyle.Button("恢复笔刷设置");
        var save = StudioStyle.Button("保存预设…");
        var open = StudioStyle.Button("读取预设…");
        reset.Click += (_, _) => ApplyPreset(new(brush));
        save.Click += (_, _) => ExchangePreset(import: false);
        open.Click += (_, _) => ExchangePreset(import: true);
        var options = Column(Row(screenRadius, preserveVolume), Row(faceSetOnly, ignoreOcclusion),
            Field(StudioStyle.Label("衰减曲线", StudioStyle.Text), falloffCurve),
            Field(StudioStyle.Label("笔迹方式", StudioStyle.Text), strokeMethod),
            Field(StudioStyle.Label("间距 %", StudioStyle.Text), spacing),
            Field(StudioStyle.Label("稳笔 px", StudioStyle.Text), stabilizer),
            Field(StudioStyle.Label("作用轴", StudioStyle.Text), strokeDirection),
            Row(penRadius, penStrength),
            Field(StudioStyle.Label("笔压曲线", StudioStyle.Text), pressureCurve),
            Field(StudioStyle.Label("满压 %", StudioStyle.Text), fullPressure),
            Field(StudioStyle.Label("笔压死区 %", StudioStyle.Text), pressureDeadZone),
            Row(reset, save, open));
        precisionOptions = options;
        options.Visible = false;
        brushShelfButton.Click += (_, _) => BrushShelfRequested?.Invoke(brushShelfButton);
        scopeMenuButton.Click += (_, _) => SculptScopeMenuRequested?.Invoke(scopeMenuButton);
        precisionButton.Click += (_, _) => TogglePrecision();
        screenRadius.CheckedChanged += (_, _) =>
        {
            radius.SetFallbackTrack(1, screenRadius.Checked ? 200 : bodySelected ? 180 : 85);
            ShowValues();
            BrushCursorChanged?.Invoke();
        };
        falloffCurve.SelectedIndexChanged += (_, _) => BrushCursorChanged?.Invoke();
        return Column(Row(brushShelfButton, scopeMenuButton, precisionButton), options);
    }

    private SculptSettings ApplyPrecisionSettings(SculptSettings settings, bool onBody) => settings with
    {
        RadiusPixels = screenRadius.Checked ? (float)(onBody ? bodyScreenRadius : faceScreenRadius) : 0,
        Curve = (SculptFalloffCurve)falloffCurve.SelectedIndex,
        StrokeMethod = (SculptStrokeMethod)strokeMethod.SelectedIndex,
        Spacing = (float)spacing.Value / 100f,
        StabilizePixels = (float)stabilizer.Value,
        Direction = (SculptDirection)strokeDirection.SelectedIndex,
        PressureRadius = penRadius.Checked,
        PressureStrength = penStrength.Checked,
        PreserveVolume = preserveVolume.Checked,
        FaceSetOnly = FaceSetOnly,
        IgnoreOcclusion = IgnoreOcclusion
    };

    internal float PenPressure(float pressure)
    {
        float min = (float)pressureDeadZone.Value / 100f;
        float max = MathF.Max(min + .01f, (float)fullPressure.Value / 100f);
        return MathF.Pow(Math.Clamp((pressure - min) / (max - min), 0f, 1f), (float)pressureCurve.Value);
    }

    internal void SetCurrentRadius(decimal value)
    {
        value = Math.Clamp(value, 1m, 600m);
        if (!screenRadius.Checked)
        {
            SetRadius(value);
            return;
        }
        ScreenRadius = value;
        ShowValues();
        BrushCursorChanged?.Invoke();
    }

    internal void SetCurrentStrength(decimal value)
    {
        Values = Values with { Strength = Math.Clamp(value, .01m, 1m) };
        ShowValues();
        BrushCursorChanged?.Invoke();
    }

    internal void SetTextBrushToolsVisible(bool visible)
    {
        textBrushTools.Visible = brushShelfButton.Visible = precisionButton.Visible = visible;
        if (!visible)
            HidePrecisionOptions();
    }

    private void HidePrecisionOptions()
    {
        if (precisionOptions is { } options)
            options.Visible = false;
        precisionButton.Text = "笔刷细节 ▾";
    }

    private void TogglePrecision()
    {
        if (precisionOptions is not { } options)
            return;
        options.Visible = !options.Visible;
        precisionButton.Text = options.Visible ? "笔刷细节 ▴" : "笔刷细节 ▾";
    }

    internal void ToggleStabilizer() => stabilizer.Value = stabilizer.Value == 0 ? 12 : 0;
    internal void ToggleQuickClay() => quickClay.Checked = !quickClay.Checked;
    internal bool SelectBrush(SculptBrush type)
    {
        if (MouthRegion == SculptMouthRegion.WholeMouth || type == SculptBrush.Roll && SelectedLip is null)
            return false;
        foreach ((var candidate, var control) in brushButtonsByType)
            control.Checked = candidate == type;
        brush = type;
        brushShelfButton.Text = brushButtonsByType.ContainsKey(type) ? "笔刷架 ▾" : $"{BrushLabel(type)} ▾";
        ShowBrushHelp();
        BrushCursorChanged?.Invoke();
        return true;
    }

    internal static string BrushLabel(SculptBrush type) => type switch
    {
        SculptBrush.Grab => "抓取", SculptBrush.Smooth => "平滑", SculptBrush.Inflate => "鼓起",
        SculptBrush.Mask => "遮罩", SculptBrush.Draw => "绘制", SculptBrush.DrawSharp => "锐线",
        SculptBrush.ClayStrips => "条状黏土", SculptBrush.Pinch => "夹捏", SculptBrush.Crease => "褶皱",
        SculptBrush.ScrapeFill => "刮平／填充", SculptBrush.Flatten => "平面修整",
        SculptBrush.ElasticGrab => "弹性抓取", SculptBrush.ContourGrab => "轮廓抓取", SculptBrush.Relax => "松弛",
        SculptBrush.Scale => "局部缩放", SculptBrush.Rotate => "局部旋转", SculptBrush.Roll => "唇翻卷",
        SculptBrush.Nudge => "沿面推移", SculptBrush.FineCrease => "细褶皱", SculptBrush.Restore => "局部还原",
        SculptBrush.MouthDepth => "整嘴前后推拉", _ => type.ToString()
    };

    private sealed record BrushPreset(SculptBrush Brush, decimal Radius = 0, decimal Strength = .65m,
        decimal Hardness = .35m, bool Screen = false, SculptFalloffCurve Curve = SculptFalloffCurve.Existing,
        SculptStrokeMethod Stroke = SculptStrokeMethod.Spacing, decimal Spacing = 16, decimal Stabilizer = 0,
        SculptDirection Direction = SculptDirection.Free, bool PressureRadius = false, bool PressureStrength = true,
        bool PreserveVolume = false, decimal PressureCurve = 1, decimal FullPressure = 100, decimal DeadZone = 0);

    private void ApplyPreset(BrushPreset preset)
    {
        if (!BrushLibrary.Contains(preset.Brush) || !Enum.IsDefined(preset.Curve) ||
            !Enum.IsDefined(preset.Stroke) || !Enum.IsDefined(preset.Direction) || !SelectBrush(preset.Brush))
            throw new InvalidDataException("笔刷预设与当前雕刻范围不兼容。");
        screenRadius.Checked = preset.Screen;
        SetCurrentRadius(preset.Radius > 0 ? preset.Radius : bodySelected ? 65 : 30);
        Values = Values with { Hardness = Math.Clamp(preset.Hardness, 0, 1) };
        SetCurrentStrength(preset.Strength);
        falloffCurve.SelectedIndex = (int)preset.Curve;
        strokeMethod.SelectedIndex = (int)preset.Stroke;
        strokeDirection.SelectedIndex = (int)preset.Direction;
        spacing.Value = Math.Clamp(preset.Spacing, spacing.Minimum, spacing.Maximum);
        stabilizer.Value = Math.Clamp(preset.Stabilizer, stabilizer.Minimum, stabilizer.Maximum);
        penRadius.Checked = preset.PressureRadius;
        penStrength.Checked = preset.PressureStrength;
        preserveVolume.Checked = preset.PreserveVolume;
        pressureCurve.Value = Math.Clamp(preset.PressureCurve, pressureCurve.Minimum, pressureCurve.Maximum);
        fullPressure.Value = Math.Clamp(preset.FullPressure, fullPressure.Minimum, fullPressure.Maximum);
        pressureDeadZone.Value = Math.Clamp(preset.DeadZone, pressureDeadZone.Minimum, pressureDeadZone.Maximum);
    }

    private void ExchangePreset(bool import)
    {
        using FileDialog dialog = import ? new OpenFileDialog() : new SaveFileDialog();
        dialog.Filter = "Human鸭 笔刷预设 (*.hdbrush)|*.hdbrush";
        dialog.DefaultExt = "hdbrush";
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;
        try
        {
            if (import)
            {
                var preset = JsonSerializer.Deserialize<BrushPreset>(File.ReadAllText(dialog.FileName))
                    ?? throw new InvalidDataException("笔刷预设为空。");
                ApplyPreset(preset);
            }
            else
            {
                var preset = new BrushPreset(brush, CurrentRadius, CurrentStrength, Values.Hardness, screenRadius.Checked,
                    (SculptFalloffCurve)falloffCurve.SelectedIndex, (SculptStrokeMethod)strokeMethod.SelectedIndex,
                    spacing.Value, stabilizer.Value, (SculptDirection)strokeDirection.SelectedIndex, penRadius.Checked,
                    penStrength.Checked, preserveVolume.Checked, pressureCurve.Value, fullPressure.Value, pressureDeadZone.Value);
                File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(preset, new JsonSerializerOptions { WriteIndented = true }));
            }
            SetMessage(import ? "已读取笔刷预设。" : "已保存笔刷预设。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            SetMessage(error.Message, error: true);
        }
    }
}
