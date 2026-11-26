namespace HumanDuck;

internal sealed partial class SurfaceSculptPanel
{
    internal event Action? ShelfChanged;
    internal bool ShelfToolsEnabled => brushSettings.Enabled;
    internal bool CanSelectLipBrush => supportsLipSculpt && Area != SculptArea.Body;
    internal SculptBrush ShelfBrush => MouthRegion == SculptMouthRegion.WholeMouth ? SculptBrush.MouthDepth : brush;

    internal bool CanSelectShelfBrush(SculptBrush type) => ShelfToolsEnabled &&
        (type is not (SculptBrush.Roll or SculptBrush.MouthDepth) || CanSelectLipBrush);

    internal bool SelectShelfBrush(SculptBrush type, SculptMouthRegion lip = SculptMouthRegion.Auto)
    {
        if (!CanSelectShelfBrush(type))
            return false;
        if (type == SculptBrush.MouthDepth)
        {
            mouthRegion.SelectedIndex = (int)SculptMouthRegion.WholeMouth;
            return true;
        }
        if (type == SculptBrush.Roll && lip is SculptMouthRegion.UpperLip or SculptMouthRegion.LowerLip)
            mouthRegion.SelectedIndex = (int)lip;
        else if (MouthRegion == SculptMouthRegion.WholeMouth && type != SculptBrush.Roll)
            mouthRegion.SelectedIndex = (int)SculptMouthRegion.Auto;
        return SelectBrush(type);
    }

    internal bool ShelfParameterEnabled(SculptCommand command) => ShelfToolsEnabled &&
        (MouthRegion != SculptMouthRegion.WholeMouth ||
            command is SculptCommand.StrengthValue or SculptCommand.ShowMask);

    internal Control? ShelfParameterControl(SculptCommand command) => command switch
    {
        SculptCommand.RadiusValue => radius,
        SculptCommand.StrengthValue => strength,
        SculptCommand.Hardness => hardness,
        SculptCommand.ScreenRadius => screenRadius,
        SculptCommand.Symmetry => mirror,
        SculptCommand.FrontOnly => frontOnly,
        SculptCommand.ShowMask => mask,
        SculptCommand.ProtectRig => protectRig,
        SculptCommand.BrushFalloff => falloff,
        SculptCommand.FalloffCurve => falloffCurve,
        SculptCommand.StrokeSettings => strokeMethod,
        SculptCommand.StrokeAxis => strokeDirection,
        SculptCommand.BrushSpacing => spacing,
        SculptCommand.StabilizerDistance => stabilizer,
        SculptCommand.PreserveVolume => preserveVolume,
        SculptCommand.FaceSetOnly => faceSetOnly,
        SculptCommand.IgnoreOcclusion => ignoreOcclusion,
        SculptCommand.PenRadius => penRadius,
        SculptCommand.PenStrength => penStrength,
        SculptCommand.PressureCurve => pressureCurve,
        SculptCommand.FullPressure => fullPressure,
        SculptCommand.PressureDeadZone => pressureDeadZone,
        _ => null
    };

    internal string ShelfParameterValue(SculptCommand command) => command switch
    {
        SculptCommand.RadiusValue => $"{CurrentRadius:0.#} {(screenRadius.Checked ? "px" : "mm")}",
        SculptCommand.StrengthValue => $"{CurrentStrength:0.00}",
        SculptCommand.Hardness => $"{Values.Hardness:0.00}",
        SculptCommand.BrushSpacing => $"{spacing.Value:0}%",
        SculptCommand.StabilizerDistance => $"{stabilizer.Value:0} px",
        SculptCommand.FullPressure => $"{fullPressure.Value:0}%",
        SculptCommand.PressureDeadZone => $"{pressureDeadZone.Value:0}%",
        _ => ShelfParameterControl(command) switch
        {
            ComboBox choices => choices.Text,
            CheckBox toggle => toggle.Checked ? "开启" : "关闭",
            NumericUpDown number => $"{number.Value:0.##}",
            _ => ""
        }
    };

    internal void RunShelfPresetCommand(SculptCommand command)
    {
        switch (command)
        {
            case SculptCommand.ResetBrush: ApplyPreset(new(brush)); break;
            case SculptCommand.SaveBrushPreset: ExchangePreset(import: false); break;
            case SculptCommand.LoadBrushPreset: ExchangePreset(import: true); break;
        }
    }

    private void WireShelfParameters()
    {
        foreach (var parameter in SculptShelfCatalog.Parameters)
            switch (ShelfParameterControl(parameter.Command))
            {
                case CheckBox toggle: toggle.CheckedChanged += (_, _) => ShelfChanged?.Invoke(); break;
                case ComboBox choices: choices.SelectedIndexChanged += (_, _) => ShelfChanged?.Invoke(); break;
                case NumericUpDown number: number.ValueChanged += (_, _) => ShelfChanged?.Invoke(); break;
            }
    }
}
