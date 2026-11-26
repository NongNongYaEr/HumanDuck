using System.Runtime.InteropServices;

namespace HumanDuck;

internal enum ToothMeasure
{
    ToothLength, ToothSpacing, UpperShift, LowerShift, Overbite, Overjet,
    WornDown, Polycanine, RecedingGums, Narrowness
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct TeethParameters(float ToothLength, float ToothSpacing, float UpperShift,
    float LowerShift, float Overbite, float Overjet, float WornDown, float Polycanine, float RecedingGums, float Narrowness)
{
    private static readonly ToothMeasure[] Measures = Enum.GetValues<ToothMeasure>();
    private static readonly TeethParameters RoundedArch = new(.25f, -.24f, 0, 0, .12f, 0, .18f, .06f, 0, .28f);
    private static readonly TeethParameters OpenArch = new(.46f, .35f, .05f, -.07f, 0, .13f, 0, .42f, .06f, .06f);

    internal TeethParameters WithVariation(float value)
    {
        if (value == 0)
            return this;
        var from = value <= .5f ? default : RoundedArch;
        var to = value <= .5f ? RoundedArch : OpenArch;
        float weight = value <= .5f ? value * 2 : (value - .5f) * 2;
        var result = this;
        foreach (var measure in Measures)
        {
            float offset = from[measure] + (to[measure] - from[measure]) * weight;
            result = result.With(measure, Math.Clamp(this[measure] + offset, Minimum(measure), 1));
        }
        return result;
    }

    internal static int Minimum(ToothMeasure measure) => (int)measure <= (int)ToothMeasure.Overjet ? -1 : 0;

    internal float this[ToothMeasure measure] => measure switch
    {
        ToothMeasure.ToothLength => ToothLength,
        ToothMeasure.ToothSpacing => ToothSpacing,
        ToothMeasure.UpperShift => UpperShift,
        ToothMeasure.LowerShift => LowerShift,
        ToothMeasure.Overbite => Overbite,
        ToothMeasure.Overjet => Overjet,
        ToothMeasure.WornDown => WornDown,
        ToothMeasure.Polycanine => Polycanine,
        ToothMeasure.RecedingGums => RecedingGums,
        ToothMeasure.Narrowness => Narrowness,
        _ => throw new ArgumentOutOfRangeException(nameof(measure))
    };

    internal TeethParameters With(ToothMeasure measure, float value) => measure switch
    {
        ToothMeasure.ToothLength => this with { ToothLength = value },
        ToothMeasure.ToothSpacing => this with { ToothSpacing = value },
        ToothMeasure.UpperShift => this with { UpperShift = value },
        ToothMeasure.LowerShift => this with { LowerShift = value },
        ToothMeasure.Overbite => this with { Overbite = value },
        ToothMeasure.Overjet => this with { Overjet = value },
        ToothMeasure.WornDown => this with { WornDown = value },
        ToothMeasure.Polycanine => this with { Polycanine = value },
        ToothMeasure.RecedingGums => this with { RecedingGums = value },
        ToothMeasure.Narrowness => this with { Narrowness = value },
        _ => throw new ArgumentOutOfRangeException(nameof(measure))
    };
}
