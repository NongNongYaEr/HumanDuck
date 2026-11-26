using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal enum BodyMeasure
{
    Height, Shoulder, Waist, HighHip, Hip, UpperArm, LowerArm, Inseam, Chest, Thigh, Neck, Calf, Forearm,
    Bicep, Wrist, Elbow, Knee, Hand, Underbust, BustSpan, FrontInterscye, ShoulderApex, NeckToWaist, NeckBase, NeckLength
}

internal readonly record struct BodyMeasurements(float Height, float Shoulder, float Waist, float HighHip,
    float Hip, float UpperArm, float LowerArm, float Inseam, float Chest = 0, float Thigh = 0, float Neck = 0, float Calf = 0,
    float Forearm = 0, float Bicep = 0, float Wrist = 0, float Elbow = 0, float Knee = 0, float Hand = 0, float Underbust = 0,
    float BustSpan = 0, float FrontInterscye = 0, float ShoulderApex = 0,
    float NeckToWaist = 0, float NeckBase = 0, float NeckLength = 0)
{
    internal float this[BodyMeasure measure] => measure switch
    {
        BodyMeasure.Height => Height,
        BodyMeasure.Shoulder => Shoulder,
        BodyMeasure.Waist => Waist,
        BodyMeasure.HighHip => HighHip,
        BodyMeasure.Hip => Hip,
        BodyMeasure.UpperArm => UpperArm,
        BodyMeasure.LowerArm => LowerArm,
        BodyMeasure.Inseam => Inseam,
        BodyMeasure.Chest => Chest,
        BodyMeasure.Thigh => Thigh,
        BodyMeasure.Neck => Neck,
        BodyMeasure.Calf => Calf,
        BodyMeasure.Forearm => Forearm,
        BodyMeasure.Bicep => Bicep,
        BodyMeasure.Wrist => Wrist,
        BodyMeasure.Elbow => Elbow,
        BodyMeasure.Knee => Knee,
        BodyMeasure.Hand => Hand,
        BodyMeasure.Underbust => Underbust,
        BodyMeasure.BustSpan => BustSpan,
        BodyMeasure.FrontInterscye => FrontInterscye,
        BodyMeasure.ShoulderApex => ShoulderApex,
        BodyMeasure.NeckToWaist => NeckToWaist,
        BodyMeasure.NeckBase => NeckBase,
        BodyMeasure.NeckLength => NeckLength,
        _ => throw new ArgumentOutOfRangeException(nameof(measure))
    };

    internal BodyMeasurements With(BodyMeasure measure, float value) => measure switch
    {
        BodyMeasure.Height => this with { Height = value },
        BodyMeasure.Shoulder => this with { Shoulder = value },
        BodyMeasure.Waist => this with { Waist = value },
        BodyMeasure.HighHip => this with { HighHip = value },
        BodyMeasure.Hip => this with { Hip = value },
        BodyMeasure.UpperArm => this with { UpperArm = value },
        BodyMeasure.LowerArm => this with { LowerArm = value },
        BodyMeasure.Inseam => this with { Inseam = value },
        BodyMeasure.Chest => this with { Chest = value },
        BodyMeasure.Thigh => this with { Thigh = value },
        BodyMeasure.Neck => this with { Neck = value },
        BodyMeasure.Calf => this with { Calf = value },
        BodyMeasure.Forearm => this with { Forearm = value },
        BodyMeasure.Bicep => this with { Bicep = value },
        BodyMeasure.Wrist => this with { Wrist = value },
        BodyMeasure.Elbow => this with { Elbow = value },
        BodyMeasure.Knee => this with { Knee = value },
        BodyMeasure.Hand => this with { Hand = value },
        BodyMeasure.Underbust => this with { Underbust = value },
        BodyMeasure.BustSpan => this with { BustSpan = value },
        BodyMeasure.FrontInterscye => this with { FrontInterscye = value },
        BodyMeasure.ShoulderApex => this with { ShoulderApex = value },
        BodyMeasure.NeckToWaist => this with { NeckToWaist = value },
        BodyMeasure.NeckBase => this with { NeckBase = value },
        BodyMeasure.NeckLength => this with { NeckLength = value },
        _ => throw new ArgumentOutOfRangeException(nameof(measure))
    };
}

// Keep the existing eight-float native profile separate from exact measurement targets.
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct NativeBodyMeasurements(float Height, float Shoulder, float Waist, float HighHip,
    float Hip, float UpperArm, float LowerArm, float Inseam)
{
    internal NativeBodyMeasurements(BodyMeasurements values) : this(values.Height, values.Shoulder, values.Waist,
        values.HighHip, values.Hip, values.UpperArm, values.LowerArm, values.Inseam) { }

    internal BodyMeasurements ToManaged() => new(Height, Shoulder, Waist, HighHip, Hip, UpperArm, LowerArm, Inseam);
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyChestFrame(float CenterX, float CenterZ, float WaistY, float ChestY,
    float ShoulderY, float WaistHalfWidth, float ChestHalfWidth);

internal readonly record struct BodyChestWarp(BodyChestFrame Frame, float Scale);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyUnderbustFrame(float CenterX, float CenterZ, float PlaneY, float InnerX, float OuterX,
    float InnerZ, float OuterZ, float ChestY, float WaistY, Vector3 ProtectedPoint);
internal readonly record struct BodyUnderbustWarp(BodyUnderbustFrame Frame, float Scale);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyBustSpanFrame(Vector3 NegativeX, Vector3 PositiveX);
internal readonly record struct BodyBustSpanWarp(BodyBustSpanFrame Frame, float OffsetCm);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyFrontInterscyeFrame(Vector3 NegativeX, Vector3 PositiveX);
internal readonly record struct BodyFrontInterscyeWarp(BodyFrontInterscyeFrame Frame, float OffsetCm);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyShoulderApexFrame(Vector3 First, Vector3 Second);
internal readonly record struct BodyShoulderApexWarp(BodyShoulderApexFrame Frame, Vector2 OffsetCm);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyLegSection(float LeftX, float LeftZ, float RightX, float RightZ);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyThighFrame(float LowerY, float ThighY, float UpperY, float MidX,
    BodyLegSection Lower, BodyLegSection Middle, BodyLegSection Upper);

internal readonly record struct BodyThighWarp(BodyThighFrame Frame, float Scale);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyCalfFrame(float LowerY, float CalfY, float UpperY, float MidX,
    BodyLegSection Lower, BodyLegSection Middle, BodyLegSection Upper);

internal readonly record struct BodyCalfWarp(BodyCalfFrame Frame, float Scale);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyKneeBand(Vector3 Lower, Vector3 Tape, Vector3 Upper);
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyKneeFrame(BodyKneeBand Left, BodyKneeBand Right, float MidX, float CalfUpperY, float ThighLowerY);
internal readonly record struct BodyKneeWarp(BodyKneeFrame Frame, float Scale);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyArmBand(Vector3 Normal, Vector3 Proximal, Vector3 Tape, Vector3 Distal, float FullRadius,
    Vector3 ProtectedProximal, Vector3 ProtectedTape, Vector3 ProtectedDistal);
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyArmFrame(BodyArmBand Left, BodyArmBand Right);
internal readonly record struct BodyForearmWarp(BodyArmFrame Frame, float Scale);
internal readonly record struct BodyBicepWarp(BodyArmFrame Frame, float Scale);
internal readonly record struct BodyWristWarp(BodyArmFrame Frame, float Scale);

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct BodyElbowBand
{
    private const int MaximumLengthAnchors = 64;
    internal Vector3 Normal, Proximal, Tape, Distal, Front;
    internal Vector3 BicepNormal, BicepEnd, ForearmNormal, ForearmStart, WristStart;
    internal float FullRadius;
    private int lengthAnchorCount;
    private fixed float lengthAnchors[MaximumLengthAnchors * 3];

    internal void ProtectLength(ReadOnlySpan<Vector3> anchors)
    {
        if (anchors.IsEmpty || anchors.Length > MaximumLengthAnchors)
            throw new InvalidDataException("肘围形变需要兼容的上臂长与前臂长测量线。");
        lengthAnchorCount = anchors.Length;
        fixed (float* points = lengthAnchors)
            anchors.CopyTo(new Span<Vector3>(points, lengthAnchorCount));
    }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyElbowFrame(BodyElbowBand Left, BodyElbowBand Right);
internal readonly record struct BodyElbowWarp(BodyElbowFrame Frame, float Scale);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyHandBand(Vector3 Center, Vector3 Axis, Vector3 Across, Vector3 Thickness,
    float MinAcross, float MaxAcross, float MinThickness, float MaxThickness, Vector3 ThumbBase, Vector3 ThumbJoint,
    Vector3 ThumbEnd, Vector3 ThumbTip, float VolarSign);
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyHandFrame(BodyHandBand Left, BodyHandBand Right);
internal readonly record struct BodyHandWarp(BodyHandFrame Frame, float Scale);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyNeckFrame(float CenterX, float CenterY, float CenterZ,
    float NormalX, float NormalY, float NormalZ, float UpperFadeStartY, float UpperY);

internal readonly record struct BodyNeckWarp(BodyNeckFrame Frame, float Scale);
