namespace HumanDuck;

internal readonly record struct CameraClipping
{
    internal float NearMeters { get; }
    internal float FarMeters { get; }
    internal bool IsAutomatic => NearMeters == 0;
    internal static CameraClipping UeDefault => new(.01f, 0);

    private CameraClipping(float near, float far) => (NearMeters, FarMeters) = (near, far);

    internal static CameraClipping Manual(float near, float far)
    {
        if (!float.IsFinite(near) || !float.IsFinite(far) || near <= 0 || (far != 0 && far <= near))
            throw new ArgumentOutOfRangeException(nameof(far), "近平面必须为正，远平面可为无限远或大于近平面。");
        return new(near, far);
    }
}

internal readonly record struct CameraLens
{
    // MetaHuman Creator's Super 35mm Academy filmback width.
    internal const float SensorWidthMm = 24.89f;
    internal const float UeDefaultHorizontalFovDegrees = 18.001738f;
    internal const float MinimumHorizontalFovDegrees = 5f, MaximumHorizontalFovDegrees = 170f;
    internal const float MinimumFocalLengthMm = 1f, MaximumFocalLengthMm = 1000f;
    private const float LegacyVerticalFovRadians = MathF.PI / 4;
    private const float RadiansPerDegree = MathF.PI / 180;
    private readonly float horizontalFovDegrees;
    internal CameraClipping Clipping { get; }

    private CameraLens(float horizontalFovDegrees, CameraClipping clipping = default) =>
        (this.horizontalFovDegrees, Clipping) = (horizontalFovDegrees, clipping);

    internal static CameraLens UeDefault => new(UeDefaultHorizontalFovDegrees, CameraClipping.UeDefault);
    internal bool IsAutomatic => horizontalFovDegrees == 0;
    internal CameraLens WithClipping(CameraClipping clipping) => new(horizontalFovDegrees, clipping);

    internal static CameraLens FromFocalLength(float millimeters)
    {
        if (!float.IsFinite(millimeters) || millimeters is < MinimumFocalLengthMm or > MaximumFocalLengthMm)
            throw new ArgumentOutOfRangeException(nameof(millimeters));
        return new(2 * MathF.Atan(SensorWidthMm / (2 * millimeters)) / RadiansPerDegree);
    }

    internal static CameraLens FromHorizontalFov(float degrees)
    {
        if (!float.IsFinite(degrees) || degrees is < MinimumHorizontalFovDegrees or > MaximumHorizontalFovDegrees)
            throw new ArgumentOutOfRangeException(nameof(degrees));
        return new(degrees);
    }

    internal float HorizontalFovDegrees(Size size) => IsAutomatic
        ? 2 * MathF.Atan(MathF.Tan(LegacyVerticalFovRadians / 2) * Aspect(size)) / RadiansPerDegree
        : horizontalFovDegrees;

    internal float FocalLengthMm(Size size) => SensorWidthMm /
        (2 * MathF.Tan(HorizontalFovDegrees(size) * RadiansPerDegree / 2));

    internal float VerticalFovRadians(Size size) => IsAutomatic ? LegacyVerticalFovRadians :
        2 * MathF.Atan(MathF.Tan(horizontalFovDegrees * RadiansPerDegree / 2) / Aspect(size));

    internal static float Aspect(Size size) => Math.Max(1, size.Width) / (float)Math.Max(1, size.Height);
}
