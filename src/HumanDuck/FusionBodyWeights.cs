namespace HumanDuck;

internal enum FusionBodyRegion
{
    Pelvis, SpineLower, SpineUpper, Back, Shoulders, Neck,
    UpperArmLeft, UpperArmRight, ElbowLeft, ElbowRight, ForearmLeft, ForearmRight,
    HandLeft, HandRight, ThighLeft, ThighRight, KneeLeft, KneeRight, CalfLeft, CalfRight,
    FootLeft, FootRight, Gluteus, Groin, WristLeft, WristRight
}

internal readonly record struct FusionBodyPair(FusionMix? Left, FusionMix? Right)
{
    internal FusionMix? At(bool left) => left ? Left : Right;
    internal FusionBodyPair Set(bool left, FusionMix? value) => left ? this with { Left = value } : this with { Right = value };
}

internal readonly record struct FusionBodyWeights(
    FusionMix? Pelvis = null, FusionMix? SpineLower = null, FusionMix? SpineUpper = null,
    FusionMix? Back = null, FusionMix? Shoulders = null, FusionMix? Neck = null,
    FusionMix? Gluteus = null, FusionMix? Groin = null,
    FusionBodyPair UpperArm = default, FusionBodyPair Elbow = default, FusionBodyPair Forearm = default,
    FusionBodyPair Hand = default, FusionBodyPair Thigh = default, FusionBodyPair Knee = default,
    FusionBodyPair Calf = default, FusionBodyPair Foot = default, FusionBodyPair Wrist = default)
{
    internal FusionMix? At(FusionBodyRegion region) => region switch
    {
        FusionBodyRegion.Pelvis => Pelvis,
        FusionBodyRegion.SpineLower => SpineLower,
        FusionBodyRegion.SpineUpper => SpineUpper,
        FusionBodyRegion.Back => Back,
        FusionBodyRegion.Shoulders => Shoulders,
        FusionBodyRegion.Neck => Neck,
        FusionBodyRegion.Gluteus => Gluteus,
        FusionBodyRegion.Groin => Groin,
        FusionBodyRegion.UpperArmLeft or FusionBodyRegion.UpperArmRight => UpperArm.At(region == FusionBodyRegion.UpperArmLeft),
        FusionBodyRegion.ElbowLeft or FusionBodyRegion.ElbowRight => Elbow.At(region == FusionBodyRegion.ElbowLeft),
        FusionBodyRegion.ForearmLeft or FusionBodyRegion.ForearmRight => Forearm.At(region == FusionBodyRegion.ForearmLeft),
        FusionBodyRegion.HandLeft or FusionBodyRegion.HandRight => Hand.At(region == FusionBodyRegion.HandLeft),
        FusionBodyRegion.ThighLeft or FusionBodyRegion.ThighRight => Thigh.At(region == FusionBodyRegion.ThighLeft),
        FusionBodyRegion.KneeLeft or FusionBodyRegion.KneeRight => Knee.At(region == FusionBodyRegion.KneeLeft),
        FusionBodyRegion.CalfLeft or FusionBodyRegion.CalfRight => Calf.At(region == FusionBodyRegion.CalfLeft),
        FusionBodyRegion.FootLeft or FusionBodyRegion.FootRight => Foot.At(region == FusionBodyRegion.FootLeft),
        FusionBodyRegion.WristLeft or FusionBodyRegion.WristRight => Wrist.At(region == FusionBodyRegion.WristLeft),
        _ => throw new ArgumentOutOfRangeException(nameof(region))
    };

    internal FusionBodyWeights Set(FusionBodyRegion region, FusionMix? value) => region switch
    {
        FusionBodyRegion.Pelvis => this with { Pelvis = value },
        FusionBodyRegion.SpineLower => this with { SpineLower = value },
        FusionBodyRegion.SpineUpper => this with { SpineUpper = value },
        FusionBodyRegion.Back => this with { Back = value },
        FusionBodyRegion.Shoulders => this with { Shoulders = value },
        FusionBodyRegion.Neck => this with { Neck = value },
        FusionBodyRegion.Gluteus => this with { Gluteus = value },
        FusionBodyRegion.Groin => this with { Groin = value },
        FusionBodyRegion.UpperArmLeft or FusionBodyRegion.UpperArmRight =>
            this with { UpperArm = UpperArm.Set(region == FusionBodyRegion.UpperArmLeft, value) },
        FusionBodyRegion.ElbowLeft or FusionBodyRegion.ElbowRight =>
            this with { Elbow = Elbow.Set(region == FusionBodyRegion.ElbowLeft, value) },
        FusionBodyRegion.ForearmLeft or FusionBodyRegion.ForearmRight =>
            this with { Forearm = Forearm.Set(region == FusionBodyRegion.ForearmLeft, value) },
        FusionBodyRegion.HandLeft or FusionBodyRegion.HandRight =>
            this with { Hand = Hand.Set(region == FusionBodyRegion.HandLeft, value) },
        FusionBodyRegion.ThighLeft or FusionBodyRegion.ThighRight =>
            this with { Thigh = Thigh.Set(region == FusionBodyRegion.ThighLeft, value) },
        FusionBodyRegion.KneeLeft or FusionBodyRegion.KneeRight =>
            this with { Knee = Knee.Set(region == FusionBodyRegion.KneeLeft, value) },
        FusionBodyRegion.CalfLeft or FusionBodyRegion.CalfRight =>
            this with { Calf = Calf.Set(region == FusionBodyRegion.CalfLeft, value) },
        FusionBodyRegion.FootLeft or FusionBodyRegion.FootRight =>
            this with { Foot = Foot.Set(region == FusionBodyRegion.FootLeft, value) },
        FusionBodyRegion.WristLeft or FusionBodyRegion.WristRight =>
            this with { Wrist = Wrist.Set(region == FusionBodyRegion.WristLeft, value) },
        _ => throw new ArgumentOutOfRangeException(nameof(region))
    };
}
