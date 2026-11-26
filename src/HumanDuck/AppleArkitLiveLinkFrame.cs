using System.Buffers.Binary;
using System.Text;

namespace HumanDuck;

internal sealed class AppleArkitLiveLinkFrame
{
    // UE 5.8 AppleARKitLiveLinkSource uses network byte order and FQualifiedFrameTime.
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal const int MaximumBytes = 1286, FacialChannelCount = 52, RotationCount = 9;
    private const int ChannelCount = FacialChannelCount + RotationCount;
    private const int TimingBytes = 16, PayloadBytes = 1 + sizeof(float) * ChannelCount;
    private static readonly string[] Channels =
    [
        "EyeBlinkLeft", "EyeLookDownLeft", "EyeLookInLeft", "EyeLookOutLeft", "EyeLookUpLeft",
        "EyeSquintLeft", "EyeWideLeft", "EyeBlinkRight", "EyeLookDownRight", "EyeLookInRight",
        "EyeLookOutRight", "EyeLookUpRight", "EyeSquintRight", "EyeWideRight",
        "JawForward", "JawLeft", "JawRight", "JawOpen", "MouthClose", "MouthFunnel", "MouthPucker",
        "MouthLeft", "MouthRight", "MouthSmileLeft", "MouthSmileRight", "MouthFrownLeft", "MouthFrownRight",
        "MouthDimpleLeft", "MouthDimpleRight", "MouthStretchLeft", "MouthStretchRight", "MouthRollLower",
        "MouthRollUpper", "MouthShrugLower", "MouthShrugUpper", "MouthPressLeft", "MouthPressRight",
        "MouthLowerDownLeft", "MouthLowerDownRight", "MouthUpperUpLeft", "MouthUpperUpRight",
        "BrowDownLeft", "BrowDownRight", "BrowInnerUp", "BrowOuterUpLeft", "BrowOuterUpRight",
        "CheekPuff", "CheekSquintLeft", "CheekSquintRight", "NoseSneerLeft", "NoseSneerRight", "TongueOut",
        "HeadYaw", "HeadPitch", "HeadRoll", "LeftEyeYaw", "LeftEyePitch", "LeftEyeRoll",
        "RightEyeYaw", "RightEyePitch", "RightEyeRoll"
    ];
    private readonly float[] values;

    private AppleArkitLiveLinkFrame(string device, string subject, int frameNumber, float subFrame,
        int rateNumerator, int rateDenominator, float[] values)
    {
        Device = device;
        Subject = subject;
        FrameNumber = frameNumber;
        SubFrame = subFrame;
        RateNumerator = rateNumerator;
        RateDenominator = rateDenominator;
        this.values = values;
    }

    internal static ReadOnlySpan<string> ShapeNames => Channels.AsSpan(0, FacialChannelCount);
    internal static ReadOnlySpan<string> RotationNames => Channels.AsSpan(FacialChannelCount);
    internal string Device { get; }
    internal string Subject { get; }
    internal int FrameNumber { get; }
    internal float SubFrame { get; }
    internal int RateNumerator { get; }
    internal int RateDenominator { get; }
    internal double CaptureSeconds => (FrameNumber + (double)SubFrame) * RateDenominator / RateNumerator;
    internal ReadOnlySpan<float> Shapes => values.AsSpan(0, FacialChannelCount);
    internal ReadOnlySpan<float> Rotations => values.AsSpan(FacialChannelCount);
    // UE's ARKit v6 sender has already applied its mirror convention and divided degrees by 180.
    internal float HeadYawDegrees => Rotations[0] * 180f;

    internal static AppleArkitLiveLinkFrame? Decode(ReadOnlySpan<byte> data)
    {
        const int minimumBytes = 1 + 2 * (sizeof(int) + 1) + TimingBytes + PayloadBytes;
        if (data.Length is < minimumBytes or > MaximumBytes || data[0] != 6)
            return null;
        data = data[1..];
        if (!TryReadName(ref data, out string device) || !TryReadName(ref data, out string subject) ||
            data.Length != TimingBytes + PayloadBytes || data[TimingBytes] != ChannelCount)
            return null;
        int frameNumber = BinaryPrimitives.ReadInt32BigEndian(data);
        float subFrame = BinaryPrimitives.ReadSingleBigEndian(data[4..]);
        int numerator = BinaryPrimitives.ReadInt32BigEndian(data[8..]);
        int denominator = BinaryPrimitives.ReadInt32BigEndian(data[12..]);
        if (!float.IsFinite(subFrame) || subFrame is < 0 or >= 1 || numerator <= 0 || denominator <= 0)
            return null;
        data = data[(TimingBytes + 1)..];
        var values = new float[ChannelCount];
        for (int i = 0; i < values.Length; i++)
        {
            float value = BinaryPrimitives.ReadSingleBigEndian(data[(i * sizeof(float))..]);
            if (!float.IsFinite(value) || value > 1 || value < (i < FacialChannelCount ? 0 : -1))
                return null;
            values[i] = value;
        }
        return new(device, subject, frameNumber, subFrame, numerator, denominator, values);
    }

    private static bool TryReadName(ref ReadOnlySpan<byte> data, out string name)
    {
        name = string.Empty;
        if (data.Length < sizeof(int))
            return false;
        int length = BinaryPrimitives.ReadInt32BigEndian(data);
        data = data[sizeof(int)..];
        if (length <= 0 || length > data.Length)
            return false;
        try { name = Utf8.GetString(data[..length]); }
        catch (DecoderFallbackException) { return false; }
        data = data[length..];
        return !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsControl);
    }
}
