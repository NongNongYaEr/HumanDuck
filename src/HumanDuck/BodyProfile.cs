using System.Numerics;
using System.Runtime.InteropServices;

namespace HumanDuck;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct BodyFrame(float CenterX, float CenterZ, float Floor, float Crotch, float Shoulder,
    float Neck, float ShoulderWidth, float HipWidth, Vector2 LeftHand, Vector2 RightHand)
{
    internal BodyDimensions Dimensions => new(ShoulderWidth * 1000, (Shoulder - Crotch) * 1000,
        Vector2.Distance(LeftHand, new(CenterX - ShoulderWidth / 2, Shoulder)) * 1000,
        Vector2.Distance(RightHand, new(CenterX + ShoulderWidth / 2, Shoulder)) * 1000, (Crotch - Floor) * 1000);

    internal BodyFrame Translate(Vector3 offset) => this with
    {
        CenterX = CenterX + offset.X, CenterZ = CenterZ + offset.Z, Floor = Floor + offset.Y,
        Crotch = Crotch + offset.Y, Shoulder = Shoulder + offset.Y, Neck = Neck + offset.Y,
        LeftHand = LeftHand + new Vector2(offset.X, offset.Y), RightHand = RightHand + new Vector2(offset.X, offset.Y)
    };
}

internal readonly record struct BodyDimensions(float ShoulderMm, float TorsoMm, float LeftArmMm, float RightArmMm, float LegMm);

internal static class BodyProfile
{
    // Sample horizontal mesh intersections, so the landmarks do not depend on the input vertex density.
    internal static BodyFrame Measure(Scene scene, CancellationToken token)
    {
        const int rows = 192;
        const int intersectionBudget = 2_000_000;
        float floor = scene.Minimum.Y, height = scene.Maximum.Y - floor;
        float center = (scene.Minimum.X + scene.Maximum.X) * .5f;
        float width = scene.Maximum.X - scene.Minimum.X;
        if (!float.IsFinite(height) || height is < .8f or > 2.7f || width < height * .38f || width > height * 1.3f)
            throw InvalidPose();
        float step = height / rows;
        var spans = Enumerable.Range(0, rows).Select(_ => new List<Vector2>()).ToArray();
        int intersections = 0;
        for (int i = 0; i < scene.Indices.Length; i += 3)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            var a = scene.Vertices[scene.Indices[i]].Position;
            var b = scene.Vertices[scene.Indices[i + 1]].Position;
            var c = scene.Vertices[scene.Indices[i + 2]].Position;
            int first = Math.Max(0, (int)MathF.Ceiling((MathF.Min(a.Y, MathF.Min(b.Y, c.Y)) - floor) / step - .5f));
            int last = Math.Min(rows - 1, (int)MathF.Floor((MathF.Max(a.Y, MathF.Max(b.Y, c.Y)) - floor) / step - .5f));
            intersections += Math.Max(0, last - first + 1);
            if (intersections > intersectionBudget)
                throw new InvalidDataException("整身截面超出计算预算，请减少三角面后重试。");
            for (int row = first; row <= last; row++)
            {
                float y = HeightAt(row), min = float.PositiveInfinity, max = float.NegativeInfinity;
                Intersect(a, b);
                Intersect(b, c);
                Intersect(c, a);
                if (min < max)
                    spans[row].Add(new(min, max));

                void Intersect(Vector3 start, Vector3 end)
                {
                    if ((start.Y > y) == (end.Y > y))
                        return;
                    float x = start.X + (end.X - start.X) * ((y - start.Y) / (end.Y - start.Y));
                    min = MathF.Min(min, x);
                    max = MathF.Max(max, x);
                }
            }
        }
        var slices = spans.Select(row => Merge(row, height * .0025f)).ToArray();
        Vector2 Core(int row) => slices[row].FirstOrDefault(s => s.X < center && s.Y > center);
        float CoreWidth(int row) => Core(row).Y - Core(row).X;
        int crotch = -1, armpit = -1, neck = -1;
        float narrowest = float.PositiveInfinity;
        for (int i = (int)(rows * .40f); i < rows * .61f; i++)
            if (CoreWidth(i) > height * .12f && CoreWidth(i + 1) > height * .12f)
            {
                crotch = i;
                break;
            }
        for (int i = (int)(rows * .77f); i < rows * .90f; i++)
        {
            float measured = (CoreWidth(i - 1) + CoreWidth(i) + CoreWidth(i + 1)) / 3;
            if (CoreWidth(i) > height * .055f && measured < narrowest)
                (neck, narrowest) = (i, measured);
        }
        if (crotch < 0 || neck < 0 || narrowest > height * .17f)
            throw InvalidPose();
        for (int i = crotch + (int)(rows * .10f); i < neck - rows * .055f; i++)
        {
            var core = Core(i);
            if (core != default && slices[i].Any(s => s.Y < core.X - height * .006f) &&
                slices[i].Any(s => s.X > core.Y + height * .006f))
                armpit = i;
        }
        int shoulder = armpit + 5;
        if (armpit < 0 || shoulder >= neck || CoreWidth(shoulder) < height * .18f)
            throw InvalidPose();
        float shoulderWidth = CoreWidth(shoulder), hipWidth = CoreWidth(crotch + 5);
        if (hipWidth < height * .13f || shoulderWidth > height * .42f)
            throw InvalidPose();
        var (left, right) = Hands(scene, center, HeightAt(crotch), HeightAt(shoulder), height, token);
        if (center - left.X < shoulderWidth * .65f || right.X - center < shoulderWidth * .65f)
            throw InvalidPose();
        return new(center, (scene.Maximum.Z + scene.Minimum.Z) * .5f, floor, HeightAt(crotch),
            HeightAt(shoulder), HeightAt(neck), shoulderWidth, hipWidth, left, right);

        float HeightAt(int row) => floor + (row + .5f) * step;
    }

    internal static Scene Head(Scene scene, BodyFrame frame, Scene templateHead, BodyFrame template,
        CancellationToken token, out string method)
    {
        float height = scene.Maximum.Y - frame.Floor;
        var selection = new List<uint>();
        // A separate mesh reaching the crown and staying above the shoulder is a stronger signal than its name.
        foreach (var part in scene.Parts)
        {
            token.ThrowIfCancellationRequested();
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            for (int i = part.FirstIndex; i < part.FirstIndex + part.IndexCount; i++)
            {
                if ((i & 4095) == 0)
                    token.ThrowIfCancellationRequested();
                var p = scene.Vertices[scene.Indices[i]].Position;
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
            if (min.Y > frame.Shoulder - height * .025f && max.Y > scene.Maximum.Y - height * .02f &&
                max.X - min.X < frame.ShoulderWidth * .9f && max.Y - min.Y > height * .11f)
                for (int i = part.FirstIndex; i < part.FirstIndex + part.IndexCount; i++)
                    selection.Add(scene.Indices[i]);
        }
        method = "独立头部网格";
        if (selection.Count < 900)
        {
            selection.Clear();
            method = "单网格颈部截面";
            float crownSpan = templateHead.Maximum.Y - template.Neck;
            float scale = (scene.Maximum.Y - frame.Neck) / crownSpan;
            if (!float.IsFinite(scale) || scale is < .60f or > 1.60f)
                throw new InvalidDataException("单网格头颈比例超出可识别范围。");
            float cut = frame.Neck + (templateHead.Minimum.Y - template.Neck) * scale - height * .0015f;
            float halfWidth = (templateHead.Maximum.X - templateHead.Minimum.X) * .5f * scale * 1.035f;
            for (int i = 0; i < scene.Indices.Length; i += 3)
            {
                if ((i & 4095) == 0)
                    token.ThrowIfCancellationRequested();
                uint a = scene.Indices[i], b = scene.Indices[i + 1], c = scene.Indices[i + 2];
                if (Inside(a) && Inside(b) && Inside(c))
                {
                    selection.Add(a);
                    selection.Add(b);
                    selection.Add(c);
                }
            }

            bool Inside(uint vertex)
            {
                var position = scene.Vertices[vertex].Position;
                return position.Y >= cut && MathF.Abs(position.X - frame.CenterX) <= halfWidth;
            }
        }
        if (selection.Count < 900)
            throw new InvalidDataException("颈部以上可用于拟合的头部三角面不足。");
        var vertices = new List<Vertex>();
        var remap = new Dictionary<uint, uint>();
        var minimum = new Vector3(float.PositiveInfinity);
        var maximum = new Vector3(float.NegativeInfinity);
        var indices = new uint[selection.Count];
        for (int i = 0; i < selection.Count; i++)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            uint original = selection[i];
            if (!remap.TryGetValue(original, out uint index))
            {
                remap.Add(original, index = (uint)vertices.Count);
                var vertex = scene.Vertices[original];
                vertices.Add(vertex);
                minimum = Vector3.Min(minimum, vertex.Position);
                maximum = Vector3.Max(maximum, vertex.Position);
            }
            indices[i] = index;
        }
        return new(vertices.ToArray(), indices, [new("识别头部", "GLB", 0, indices.Length)], minimum, maximum, []);
    }

    private static (Vector2 Left, Vector2 Right) Hands(Scene scene, float center, float crotch, float shoulder,
        float height, CancellationToken token)
    {
        float left = float.PositiveInfinity, right = float.NegativeInfinity;
        float leftY = 0, rightY = 0;
        for (int i = 0; i < scene.Vertices.Length; i++)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            var p = scene.Vertices[i].Position;
            if (p.Y < crotch - height * .10f || p.Y > shoulder + height * .035f)
                continue;
            if (p.X < left)
                (left, leftY) = (p.X, p.Y);
            if (p.X > right)
                (right, rightY) = (p.X, p.Y);
        }
        if (!(left < center && right > center))
            throw InvalidPose();
        return (new(left, leftY), new(right, rightY));
    }

    private static Vector2[] Merge(List<Vector2> row, float tolerance)
    {
        row.Sort((a, b) => a.X.CompareTo(b.X));
        var merged = new List<Vector2>();
        foreach (var span in row)
        {
            if (merged.Count == 0 || span.X > merged[^1].Y + tolerance)
                merged.Add(span);
            else if (span.Y > merged[^1].Y)
                merged[^1] = new(merged[^1].X, span.Y);
        }
        return merged.ToArray();
    }

    private static InvalidDataException InvalidPose() =>
        new("无法识别站立人形。请使用 Y 向上、面向 +Z、双臂离开躯干且双腿分开的中性 A 姿势静态 GLB。");
}
