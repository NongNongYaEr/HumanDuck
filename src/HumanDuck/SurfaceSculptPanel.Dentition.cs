namespace HumanDuck;

internal sealed partial class SurfaceSculptPanel
{
    private readonly CheckBox dentalPlacement = BodyParameterStyle.Toggle("牙列位置", "surfaceSculptDentalPlacement");
    private readonly BodyParameterValue dentalUpper = new("surfaceSculptUpperTeeth", "上牙列前后", .1m, showMeasurement: false);
    private readonly BodyParameterValue dentalLower = new("surfaceSculptLowerTeeth", "下牙列前后", .1m, showMeasurement: false);
    private Control dentalSettings = null!;
    private bool dentalAvailable;

    internal event Action? DentalDragStarted;
    internal event Action<bool>? DentalDragFinished;
    internal event Action<bool, decimal>? DentalValueChanged;

    private Control BuildDentalPlacement()
    {
        dentalSettings = Column(
            Field(StudioStyle.Label("上牙前后 mm", StudioStyle.Text), dentalUpper),
            Field(StudioStyle.Label("下牙前后 mm", StudioStyle.Text), dentalLower));
        dentalPlacement.CheckedChanged += (_, _) => ShowDentalPlacement();
        tips.SetToolTip(dentalPlacement, "牙列前后位置。负数向里，正数向外，可在张嘴预览下调整。");
        Bind(dentalUpper, upper: true);
        Bind(dentalLower, upper: false);
        return dentalSettings;

        void Bind(BodyParameterValue field, bool upper)
        {
            field.SetRange(-SculptDentalPlacement.RangeMm, SculptDentalPlacement.RangeMm);
            field.SetFallbackTrack(-15, 15);
            field.Committed += value => DentalValueChanged?.Invoke(upper, value);
            field.DragStarted += () => DentalDragStarted?.Invoke();
            field.Dragged += value => DentalValueChanged?.Invoke(upper, value);
            field.DragFinished += (commit, value) =>
            {
                if (commit)
                    DentalValueChanged?.Invoke(upper, value);
                DentalDragFinished?.Invoke(commit);
            };
        }
    }

    internal void BeginDentalPlacement(bool available, SculptDentalPlacement placement)
    {
        dentalAvailable = available;
        dentalPlacement.Checked = available && !placement.IsEmpty;
        DisplayDentalPlacement(placement);
        ShowDentalPlacement();
    }

    internal void DisplayDentalPlacement(SculptDentalPlacement placement)
    {
        dentalUpper.Display((decimal)placement.Upper * 1000, null, false, true, "上牙列前后（mm）");
        dentalLower.Display((decimal)placement.Lower * 1000, null, false, true, "下牙列前后（mm）");
    }

    private void ShowDentalPlacement()
    {
        bool visible = dentalAvailable && Area != SculptArea.Body;
        dentalPlacement.Visible = visible;
        dentalSettings.Visible = visible && dentalPlacement.Checked;
    }
}
