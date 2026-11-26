using System.Runtime.InteropServices;

namespace HumanDuck;

internal sealed unsafe partial class DnaDocument
{
    internal DnaDocument CreateBodyCoreCandidate(float headTop, float collarBottom, BodyMeasurements target,
        CancellationToken token, BodyChestWarp? chest = null, BodyThighWarp? thigh = null, BodyCalfWarp? calf = null,
        BodyForearmWarp? forearm = null, BodyBicepWarp? bicep = null, BodyWristWarp? wrist = null,
        BodyElbowWarp? elbow = null, BodyKneeWarp? knee = null, BodyHandWarp? hand = null,
        BodyUnderbustWarp? underbust = null, BodyBustSpanWarp? bustSpan = null, BodyFrontInterscyeWarp? front = null,
        BodyShoulderApexWarp? apex = null)
    {
        var native = new NativeBodyMeasurements(target);
        var chestFrame = chest.GetValueOrDefault().Frame;
        var thighFrame = thigh.GetValueOrDefault().Frame;
        var calfFrame = calf.GetValueOrDefault().Frame;
        var forearmFrame = forearm.GetValueOrDefault().Frame;
        var bicepFrame = bicep.GetValueOrDefault().Frame;
        var wristFrame = wrist.GetValueOrDefault().Frame;
        var elbowFrame = elbow.GetValueOrDefault().Frame;
        var kneeFrame = knee.GetValueOrDefault().Frame;
        var handFrame = hand.GetValueOrDefault().Frame;
        var underbustFrame = underbust.GetValueOrDefault().Frame;
        var bustSpanFrame = bustSpan.GetValueOrDefault().Frame;
        var frontFrame = front.GetValueOrDefault().Frame;
        var apexFrame = apex.GetValueOrDefault().Frame;
        FitProgress callback = _ => token.IsCancellationRequested ? 1 : 0;
        byte* error = stackalloc byte[ErrorSize];
        nint candidate;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            token.ThrowIfCancellationRequested();
            int result = HdDnaCreateBodyCoreCandidate(handle, headTop, collarBottom, native,
                chest.HasValue ? &chestFrame : null, chest?.Scale ?? 0, thigh.HasValue ? &thighFrame : null, thigh?.Scale ?? 0,
                calf.HasValue ? &calfFrame : null, calf?.Scale ?? 0, forearm.HasValue ? &forearmFrame : null, forearm?.Scale ?? 0,
                bicep.HasValue ? &bicepFrame : null, bicep?.Scale ?? 0, wrist.HasValue ? &wristFrame : null, wrist?.Scale ?? 0,
                elbow.HasValue ? &elbowFrame : null, elbow?.Scale ?? 0, knee.HasValue ? &kneeFrame : null, knee?.Scale ?? 0,
                hand.HasValue ? &handFrame : null, hand?.Scale ?? 0, underbust.HasValue ? &underbustFrame : null, underbust?.Scale ?? 0,
                bustSpan.HasValue ? &bustSpanFrame : null, bustSpan?.OffsetCm ?? 0,
                front.HasValue ? &frontFrame : null, front?.OffsetCm ?? 0, apex.HasValue ? &apexFrame : null,
                apex?.OffsetCm.X ?? 0, apex?.OffsetCm.Y ?? 0, out candidate, callback, error, ErrorSize);
            if (result == 0)
            {
                token.ThrowIfCancellationRequested();
                throw new ExactBodyCandidateRejectedException(Failure("身体尺寸未通过完整网格与绑定检查", error).Message);
            }
        }
        try
        {
            token.ThrowIfCancellationRequested();
            return new(Source, candidate, ownsSource: false, [Source, .. protectedInputs], body: true);
        }
        catch
        {
            HdDnaClose(candidate);
            throw;
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int HdDnaCreateBodyCoreCandidate(nint body, float headTop, float collarBottom,
        in NativeBodyMeasurements targets, BodyChestFrame* chest, float chestScale, BodyThighFrame* thigh, float thighScale,
        BodyCalfFrame* calf, float calfScale, BodyArmFrame* forearm, float forearmScale, BodyArmFrame* bicep, float bicepScale,
        BodyArmFrame* wrist, float wristScale, BodyElbowFrame* elbow, float elbowScale, BodyKneeFrame* knee, float kneeScale,
        BodyHandFrame* hand, float handScale, BodyUnderbustFrame* underbust, float underbustScale,
        BodyBustSpanFrame* bustSpan, float bustSpanOffset, BodyFrontInterscyeFrame* front, float frontOffset,
        BodyShoulderApexFrame* apex, float apexUp, float apexForward, out nint output, FitProgress progress, byte* error, uint capacity);
}
