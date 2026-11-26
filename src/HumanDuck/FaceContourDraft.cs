using System.Numerics;

namespace HumanDuck;

internal sealed class ContourDraft
{
    internal const float MinimumPixelOffset = .01f;
    internal sealed record Knot(float At, Vector2 Offset);
    internal sealed record Edit(string Name, bool Visible, Knot[] Knots);
    internal sealed record Snapshot(Edit[] Curves, Dictionary<string, Vector2> Shared);

    internal sealed class Curve
    {
        private readonly Vector2[] source;
        private readonly float[] lengths;
        internal string Name { get; }
        internal string? Start { get; }
        internal string? End { get; }
        internal bool Visible { get; set; } = true;
        internal List<Knot> Knots { get; private set; }
        internal float Length => lengths[^1];

        internal Curve(string name, string? start, string? end, Vector2[] points)
        {
            Name = name;
            Start = start;
            End = end;
            source = points;
            lengths = new float[points.Length];
            for (int i = 1; i < points.Length; i++)
                lengths[i] = lengths[i - 1] + Vector2.Distance(points[i - 1], points[i]);
            if (Length < .01f)
                throw new InvalidDataException("A tracked contour is degenerate.");
            Knots = [new(0, Vector2.Zero), new(Length / 3, Vector2.Zero),
                new(2 * Length / 3, Vector2.Zero), new(Length, Vector2.Zero)];
        }

        internal void Restore(Edit edit)
        {
            Visible = edit.Visible;
            Knots = edit.Knots.ToList();
        }

        internal string? Shared(int index) => index == 0 ? Start : index == Knots.Count - 1 ? End : null;

        internal Vector2 Source(float at)
        {
            int upper = Array.BinarySearch(lengths, at);
            if (upper >= 0)
                return source[upper];
            upper = Math.Clamp(~upper, 1, source.Length - 1);
            float interval = lengths[upper] - lengths[upper - 1];
            return interval <= 0 ? source[upper] : Vector2.Lerp(source[upper - 1], source[upper],
                (at - lengths[upper - 1]) / interval);
        }

        internal Vector2 Offset(int index, IReadOnlyDictionary<string, Vector2> shared) =>
            Shared(index) is { Length: > 0 } name && shared.TryGetValue(name, out var linked)
                ? linked : Knots[index].Offset;

        internal Vector2 At(float at, IReadOnlyDictionary<string, Vector2> shared)
        {
            int next = 1;
            while (next < Knots.Count - 1 && Knots[next].At < at)
                next++;
            var first = Knots[next - 1];
            var second = Knots[next];
            float fraction = (at - first.At) / (second.At - first.At);
            return Source(at) + Vector2.Lerp(Offset(next - 1, shared), Offset(next, shared), fraction);
        }

        internal float[] Sampling() => lengths.Concat(Knots.Select(point => point.At)).Distinct().Order().ToArray();
    }

    private const int HistoryLimit = 64;
    private readonly List<Snapshot> undo = [], redo = [];
    internal Curve[] Curves { get; }
    internal Dictionary<string, Vector2> SharedOffsets { get; private set; } = new(StringComparer.Ordinal);
    internal bool CanUndo => undo.Count > 0;
    internal bool CanRedo => redo.Count > 0;

    internal static bool HasGeometryChange(Curve current, IReadOnlyDictionary<string, Vector2> currentShared,
        Curve previous, IReadOnlyDictionary<string, Vector2> previousShared) =>
        current.Knots.Concat(previous.Knots).Any(knot => Vector2.DistanceSquared(
            current.At(knot.At, currentShared), previous.At(knot.At, previousShared)) >= MinimumPixelOffset * MinimumPixelOffset);

    internal ContourDraft(FaceTrackingCurve[] shapes)
    {
        if (shapes is null || shapes.Length != FaceTrackingLayout.Curves.Length)
            throw new InvalidDataException("面部追踪曲线数量无效。");
        Curves = new Curve[shapes.Length];
        for (int i = 0; i < shapes.Length; i++)
        {
            var shape = shapes[i];
            var spec = FaceTrackingLayout.Curves[i];
            if (shape is null || shape.Name != spec.Name || shape.Points?.Length != spec.Count ||
                shape.Points.Any(point => !FaceTrackingFrame.InImage(point)))
                throw new InvalidDataException("面部追踪曲线或源图坐标无效。");
            Curves[i] = new Curve(shape.Name, spec.Start, spec.End, shape.Points);
        }
    }

    internal Snapshot Capture() => new(Curves.Select(curve => new Edit(curve.Name, curve.Visible, curve.Knots.ToArray())).ToArray(),
        new(SharedOffsets, StringComparer.Ordinal));

    internal void Restore(Snapshot state)
    {
        if (state.Curves is null || state.Shared is null ||
            !Curves.Select(curve => curve.Name).SequenceEqual(state.Curves.Select(curve => curve?.Name)))
            throw new InvalidDataException("草稿与源面部曲线不匹配。");
        for (int i = 0; i < Curves.Length; i++)
        {
            var edit = state.Curves[i];
            var knots = edit.Knots;
            if (knots is not { Length: >= 2 and <= 256 } ||
                knots.Any(knot => knot is null || !float.IsFinite(knot.At) || !ValidOffset(knot.Offset)) ||
                knots[0].At != 0 || knots[^1].At != Curves[i].Length ||
                knots.Zip(knots.Skip(1)).Any(pair => pair.First.At >= pair.Second.At))
                throw new InvalidDataException("面部曲线草稿的控制点无效。");
        }
        var sharedNames = Curves.SelectMany(curve => new[] { curve.Start, curve.End }).OfType<string>().ToHashSet();
        if (state.Shared.Any(pair => !sharedNames.Contains(pair.Key) || !ValidOffset(pair.Value)))
            throw new InvalidDataException("面部曲线草稿的共享端点无效。");
        for (int i = 0; i < Curves.Length; i++)
            Curves[i].Restore(state.Curves[i]);
        SharedOffsets = new(state.Shared, StringComparer.Ordinal);

        static bool ValidOffset(Vector2 value) => MathF.Abs(value.X) < FaceTrackingFrame.Edge &&
            MathF.Abs(value.Y) < FaceTrackingFrame.Edge;
    }

    internal void Commit(Snapshot before)
    {
        if (undo.Count == HistoryLimit)
            undo.RemoveAt(0);
        undo.Add(before);
        redo.Clear();
    }

    internal bool Undo() => MoveHistory(undo, redo);
    internal bool Redo() => MoveHistory(redo, undo);

    private bool MoveHistory(List<Snapshot> from, List<Snapshot> to)
    {
        if (from.Count == 0)
            return false;
        var state = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(Capture());
        Restore(state);
        return true;
    }

    internal void SetKnot(Curve curve, int index, Vector2 offset)
    {
        if (curve.Shared(index) is { Length: > 0 } name)
            SharedOffsets[name] = offset;
        else
            curve.Knots[index] = curve.Knots[index] with { Offset = offset };
    }

    internal bool AddKnot(Curve curve, float at)
    {
        if (curve.Knots.Count >= 256 || curve.Knots.Any(point => MathF.Abs(point.At - at) < .5f))
            return false;
        var before = Capture();
        var offset = curve.At(at, SharedOffsets) - curve.Source(at);
        curve.Knots.Insert(curve.Knots.FindIndex(point => point.At > at), new(at, offset));
        Commit(before);
        return true;
    }

    internal bool RemoveKnot(Curve curve, int index)
    {
        if (index == 0 || index == curve.Knots.Count - 1)
            return false;
        var before = Capture();
        curve.Knots.RemoveAt(index);
        Commit(before);
        return true;
    }

    internal bool SetVisible(Curve curve, bool visible)
    {
        if (curve.Visible == visible)
            return false;
        var before = Capture();
        curve.Visible = visible;
        Commit(before);
        return true;
    }
}
