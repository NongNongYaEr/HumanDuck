using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed unsafe partial class DnaDocument
{
    internal void ValidateHandPoseCandidate(float headTop, float collarBottom, BodyMeasurements target,
        BodyHandWarp? hand, CancellationToken token, BodyChestWarp? chest = null, BodyThighWarp? thigh = null,
        BodyCalfWarp? calf = null, BodyForearmWarp? forearm = null, BodyBicepWarp? bicep = null,
        BodyWristWarp? wrist = null, BodyElbowWarp? elbow = null, BodyKneeWarp? knee = null,
        BodyUnderbustWarp? underbust = null, BodyBustSpanWarp? bustSpan = null, BodyFrontInterscyeWarp? front = null)
    {
        token.ThrowIfCancellationRequested();
        if (hand is not { } palm || palm.Scale is >= -.065f and <= .12f)
            return;

        var native = new NativeBodyMeasurements(target);
        var chestFrame = chest.GetValueOrDefault().Frame;
        var thighFrame = thigh.GetValueOrDefault().Frame;
        var calfFrame = calf.GetValueOrDefault().Frame;
        var forearmFrame = forearm.GetValueOrDefault().Frame;
        var bicepFrame = bicep.GetValueOrDefault().Frame;
        var wristFrame = wrist.GetValueOrDefault().Frame;
        var elbowFrame = elbow.GetValueOrDefault().Frame;
        var kneeFrame = knee.GetValueOrDefault().Frame;
        var underbustFrame = underbust.GetValueOrDefault().Frame;
        var bustSpanFrame = bustSpan.GetValueOrDefault().Frame;
        var frontFrame = front.GetValueOrDefault().Frame;
        FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
        byte* error = stackalloc byte[ErrorSize];
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            int result = HdDnaValidateBodyHandPose(handle, headTop, collarBottom, native,
                chest.HasValue ? &chestFrame : null, chest?.Scale ?? 0, thigh.HasValue ? &thighFrame : null, thigh?.Scale ?? 0,
                calf.HasValue ? &calfFrame : null, calf?.Scale ?? 0, forearm.HasValue ? &forearmFrame : null, forearm?.Scale ?? 0,
                bicep.HasValue ? &bicepFrame : null, bicep?.Scale ?? 0, wrist.HasValue ? &wristFrame : null, wrist?.Scale ?? 0,
                elbow.HasValue ? &elbowFrame : null, elbow?.Scale ?? 0, knee.HasValue ? &kneeFrame : null, knee?.Scale ?? 0,
                palm.Frame, palm.Scale, underbust.HasValue ? &underbustFrame : null, underbust?.Scale ?? 0,
                bustSpan.HasValue ? &bustSpanFrame : null, bustSpan?.OffsetCm ?? 0,
                front.HasValue ? &frontFrame : null, front?.OffsetCm ?? 0, callback, error, ErrorSize);
            token.ThrowIfCancellationRequested();
            if (result == 0)
                throw new ExactBodyCandidateRejectedException(Failure("手围未通过身体和手指动作校验", error).Message);
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaValidateBodyHandPose(nint body, float headTop, float collarBottom,
        in NativeBodyMeasurements targets, BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale,
        BodyCalfFrame* calf, float calfScale, BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale,
        BodyArmFrame* wrist, float wristScale, BodyElbowFrame* elbow, float elbowScale, BodyKneeFrame* knee, float kneeScale,
        in BodyHandFrame hand, float handScale, BodyUnderbustFrame* underbust, float underbustScale,
        BodyBustSpanFrame* bustSpan, float bustSpanOffset, BodyFrontInterscyeFrame* front, float frontInterscyeOffset,
        FitProgress progress, byte* error, uint capacity);
}
