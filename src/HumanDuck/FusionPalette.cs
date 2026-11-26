using System.Text.Json.Serialization;

namespace HumanDuck;

internal sealed class FusionPercentages : IEquatable<FusionPercentages>
{
    private readonly int[] values;
    public int[] Values => (int[])values.Clone();
    internal int Count => values.Length;
    internal int this[int index] => values[index];
    internal bool IsBase => Count > 0 && values[0] == 100;

    [JsonConstructor]
    public FusionPercentages(int[] values) => this.values = values is null ? [] : (int[])values.Clone();

    internal bool IsValid(int count) => Count == count && values.All(value => value is >= 0 and <= 100) &&
        values.Sum() == 100;

    internal static FusionPercentages FromLegacy(FusionMix mix, int count)
    {
        var next = new int[count];
        next[0] = mix.First;
        next[1] = mix.Second;
        if (count > 2)
            next[2] = mix.Third;
        return new(next);
    }

    internal FusionMix ToLegacy() => new(values[1], Count > 2 ? values[2] : 0);

    internal FusionPercentages Remap(int[] priorIndices)
    {
        var next = priorIndices.Select(index => index < 0 ? 0 : values[index]).ToArray();
        next[0] += 100 - next.Sum();
        return new(next);
    }

    internal FusionPercentages Set(int source, int value, bool[] available, IReadOnlySet<int>? locked = null)
    {
        bool Editable(int index) => available[index] && locked?.Contains(index) != true;
        if (!Editable(source))
            return this;
        var other = Enumerable.Range(0, Count).Where(index => index != source && Editable(index)).ToArray();
        if (other.Length == 0)
            return this;
        int fixedShare = Enumerable.Range(0, Count).Where(index => !Editable(index)).Sum(index => values[index]);
        int budget = 100 - fixedShare;
        int requested = Math.Clamp(value, 0, budget);
        int prior = other.Sum(index => values[index]);
        var next = values.Select(value => (double)value).ToArray();
        next[source] = requested;
        foreach (int index in other)
            next[index] = prior > 0 ? (budget - requested) * (double)values[index] / prior : 0;
        if (prior == 0)
            next[other[0]] = budget - requested;
        return Rounded(next);
    }

    internal FusionPercentages Toward(float[] target, float amount, bool[] available, IReadOnlySet<int>? locked = null)
    {
        var eligible = Enumerable.Range(0, Count).Where(index => available[index] && locked?.Contains(index) != true).ToArray();
        float targetMass = eligible.Sum(index => target[index]);
        if (amount <= 0 || targetMass <= 0)
            return this;
        int budget = eligible.Sum(index => values[index]);
        var next = values.Select(value => (double)value).ToArray();
        foreach (int index in eligible)
            next[index] = (1 - (double)amount) * values[index] + amount * budget * (double)target[index] / targetMass;
        return Rounded(next);
    }

    private static FusionPercentages Rounded(double[] targets)
    {
        int[] rounded = targets.Select(value => (int)Math.Floor(value)).ToArray();
        int remainder = 100 - rounded.Sum();
        foreach (int index in Enumerable.Range(0, rounded.Length)
            .OrderByDescending(index => targets[index] - rounded[index]).Take(remainder))
            rounded[index]++;
        return new(rounded);
    }

    public bool Equals(FusionPercentages? other) => other is not null && values.AsSpan().SequenceEqual(other.values);
    public override bool Equals(object? obj) => obj is FusionPercentages other && Equals(other);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (int value in values)
            hash.Add(value);
        return hash.ToHashCode();
    }
}

internal sealed class FusionPaletteTrack : IEquatable<FusionPaletteTrack>
{
    internal static readonly FusionRegion[] HeadRegions = Enum.GetValues<FusionRegion>();
    internal static readonly FusionBodyRegion[] BodyRegions = Enum.GetValues<FusionBodyRegion>();
    private static readonly int RegionCount = HeadRegions.Length + BodyRegions.Length;
    private readonly FusionPercentages?[] regions;
    public FusionPercentages Head { get; }
    public FusionPercentages Body { get; }
    public FusionPercentages?[] Regions => (FusionPercentages?[])regions.Clone();

    [JsonConstructor]
    public FusionPaletteTrack(FusionPercentages head, FusionPercentages body, FusionPercentages?[] regions)
    {
        Head = head;
        Body = body;
        this.regions = regions is null ? [] : (FusionPercentages?[])regions.Clone();
    }

    internal bool IsValid(int count) =>
        Head is not null && Head.IsValid(count) && Body is not null && Body.IsValid(count) &&
        regions.Length == RegionCount && regions.All(item => item is null || item.IsValid(count));

    internal bool IsBase => Head.IsBase && Body.IsBase && regions.All(item => item is null || item.IsBase);

    internal FusionPercentages Default(bool body) => body ? Body : Head;
    internal FusionPercentages At(FusionHandle handle) => regions[Index(handle)] ?? Default(handle.Body.HasValue);
    internal bool HasOverride(FusionHandle handle) => regions[Index(handle)] is not null;

    internal static FusionPaletteTrack FromLegacy(FusionRatios ratios, int count)
    {
        var head = FusionPercentages.FromLegacy(ratios.FaceMix, count);
        var body = FusionPercentages.FromLegacy(ratios.BodyMix, count);
        var entries = new FusionPercentages?[RegionCount];
        foreach (var region in HeadRegions)
        {
            var row = FusionPercentages.FromLegacy(ratios.MixAt(region), count);
            if (!row.Equals(head))
                entries[Index(new FusionHandle(region))] = row;
        }
        foreach (var region in BodyRegions)
        {
            var row = FusionPercentages.FromLegacy(ratios.MixAt(region), count);
            if (!row.Equals(body))
                entries[Index(new FusionHandle(region))] = row;
        }
        return new(head, body, entries);
    }

    internal FusionRatios ToLegacy()
    {
        var face = Head.ToLegacy();
        var body = Body.ToLegacy();
        var result = new FusionRatios(face.Second, body.Second, ThirdFace: face.Third, ThirdBody: body.Third);
        foreach (var region in HeadRegions)
            result = result.WithRegion(region, At(new FusionHandle(region)).ToLegacy());
        foreach (var region in BodyRegions)
            result = result.WithRegion(region, At(new FusionHandle(region)).ToLegacy());
        return result;
    }

    internal FusionPaletteTrack Edit(FusionHandle? handle, bool body, bool symmetric, Func<FusionPercentages, FusionPercentages> edit)
    {
        var next = Regions;
        var headMix = Head;
        var bodyMix = Body;
        if (handle is { } point)
        {
            Set(point, edit(At(point)), Default(body), next);
            var mirrored = Mirror(point);
            if (symmetric && mirrored != point)
                Set(mirrored, edit(At(mirrored)), Default(body), next);
        }
        else if (body)
        {
            bodyMix = edit(Body);
            foreach (var region in BodyRegions)
            {
                var part = new FusionHandle(region);
                if (HasOverride(part))
                    Set(part, edit(At(part)), bodyMix, next);
            }
        }
        else
        {
            headMix = edit(Head);
            foreach (var region in HeadRegions)
            {
                var part = new FusionHandle(region);
                if (HasOverride(part))
                    Set(part, edit(At(part)), headMix, next);
            }
        }
        return new(headMix, bodyMix, next);
    }

    internal FusionPaletteTrack Reset(FusionHandle? handle, bool body, bool symmetric, FusionPercentages? baseline = null)
    {
        var next = Regions;
        baseline ??= FusionPercentages.FromLegacy(default, Head.Count);
        if (handle is { } point)
        {
            next[Index(point)] = null;
            if (symmetric)
                next[Index(Mirror(point))] = null;
            return new(Head, Body, next);
        }
        if (body)
        {
            Array.Clear(next, HeadRegions.Length, BodyRegions.Length);
            return new(Head, baseline, next);
        }
        Array.Clear(next, 0, HeadRegions.Length);
        return new(baseline, Body, next);
    }

    internal FusionPaletteTrack Remap(int[] priorIndices)
    {
        var head = Head.Remap(priorIndices);
        var body = Body.Remap(priorIndices);
        var next = new FusionPercentages?[regions.Length];
        for (int index = 0; index < regions.Length; index++)
            if (regions[index]?.Remap(priorIndices) is { } row && !row.Equals(index < HeadRegions.Length ? head : body))
                next[index] = row;
        return new(head, body, next);
    }

    internal bool Uses(int index, bool body)
    {
        if (Default(body)[index] != 0)
            return true;
        return body
            ? BodyRegions.Any(region => At(new FusionHandle(region))[index] != 0)
            : HeadRegions.Any(region => At(new FusionHandle(region))[index] != 0);
    }

    private static int Index(FusionHandle handle) => handle.Body is { } body
        ? HeadRegions.Length + Array.IndexOf(BodyRegions, body)
        : Array.IndexOf(HeadRegions, handle.Face!.Value);

    private static FusionHandle Mirror(FusionHandle handle) => handle.Body is { } body
        ? new(FusionBody.Mirror(body)) : new(FusionFace.Mirror(handle.Face!.Value));

    private static void Set(FusionHandle handle, FusionPercentages mix, FusionPercentages baseline, FusionPercentages?[] destination) =>
        destination[Index(handle)] = mix.Equals(baseline) ? null : mix;

    public bool Equals(FusionPaletteTrack? other) => other is not null && Equals(Head, other.Head) &&
        Equals(Body, other.Body) && regions.SequenceEqual(other.regions);
    public override bool Equals(object? obj) => obj is FusionPaletteTrack other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Head, Body);
}

internal sealed record FusionPalette(FusionPaletteTrack Shape, FusionPaletteTrack? Skeleton = null)
{
    internal int Count => Shape.Head.Count;
    internal bool IsValid(int count) => count >= 2 && Shape is not null && Shape.IsValid(count) &&
        (Skeleton is null || Skeleton.IsValid(count));
    internal bool IsBase => Shape.IsBase && (Skeleton is null || Skeleton.IsBase);

    internal static FusionPalette Read(FusionRatios ratios, int count) => ratios.Palette ??
        new(FusionPaletteTrack.FromLegacy(ratios.ForMode(FusionBlendMode.Shape), count),
            ratios.HasIndependentTracks ? FusionPaletteTrack.FromLegacy(ratios.ForMode(FusionBlendMode.Skeleton), count) : null);

    internal FusionPaletteTrack ForMode(FusionBlendMode mode) =>
        mode == FusionBlendMode.Skeleton ? Skeleton ?? Shape : Shape;

    internal FusionPalette Edit(FusionBlendMode mode, Func<FusionPaletteTrack, FusionPaletteTrack> edit)
    {
        var shape = mode == FusionBlendMode.Skeleton ? Shape : edit(Shape);
        var joints = Skeleton ?? Shape;
        if (mode != FusionBlendMode.Shape)
            joints = mode == FusionBlendMode.Both && ReferenceEquals(joints, Shape) ? shape : edit(joints);
        return new(shape, shape.Equals(joints) ? null : joints);
    }

    internal FusionPalette Remap(int[] priorIndices) =>
        new(Shape.Remap(priorIndices), Skeleton?.Remap(priorIndices));

    internal FusionRatios ToRatios()
    {
        if (Count > 3)
            return new(0, 0, Palette: this);
        return ToLegacy();
    }

    internal FusionRatios ToLegacy()
    {
        var ratios = Shape.ToLegacy();
        return Skeleton is null ? ratios : ratios with { Skeleton = FusionSkeletonWeights.FromRatios(Skeleton.ToLegacy()) };
    }

    internal bool Uses(int index, bool body) => Shape.Uses(index, body) || Skeleton?.Uses(index, body) == true;
}
