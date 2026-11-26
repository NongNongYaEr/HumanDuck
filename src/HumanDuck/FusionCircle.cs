using System.Numerics;

namespace HumanDuck;

internal static class FusionCircle
{
    private static readonly Vector2[] Directions = [new(0, -1), new(-.8660254f, .5f), new(.8660254f, .5f)];

    internal static Point Slot(Point center, int radius, int index) => ToPoint(center, Directions[index] * radius);

    internal static Point Slot(Point center, int radius, int index, int count)
    {
        float angle = MathF.Tau * index / count;
        return ToPoint(center, new Vector2(-MathF.Sin(angle), -MathF.Cos(angle)) * radius);
    }

    private static readonly string[] Compass = ["上方", "左上", "左侧", "左下", "下方", "右下", "右侧", "右上"];
    internal static string SlotName(int index, int count) => Compass[(int)Math.Round(index * 8.0 / count) % 8];

    internal static (float[] Shares, float Strength) Influence(Point pointer, Point current, int radius,
        int[] directions, int count)
    {
        var shares = new float[count];
        var offset = Offset(pointer, current);
        float distance = offset.Length();
        if (distance < 2 || directions.Length == 0)
            return (shares, 0);
        float angle = MathF.Atan2(-offset.Y, offset.X) - MathF.PI / 2;
        if (angle < 0)
            angle += MathF.Tau;
        float sector = angle / MathF.Tau * directions.Length;
        int slot = Math.Min(directions.Length - 1, (int)sector);
        float next = sector - slot;
        shares[directions[slot]] += 1 - next;
        shares[directions[(slot + 1) % directions.Length]] += next;
        return (shares, Math.Min(distance / radius, 1));
    }

    internal static Point Grip(Point center, Point pointer, Point current, int radius)
    {
        Vector2 offset = Offset(pointer, current);
        float length = offset.Length();
        return ToPoint(center, length > radius ? offset * (radius / length) : offset);
    }

    internal static (Vector3 Presets, float Strength) Influence(Point pointer, Point current, int radius, bool hasThird)
    {
        Vector2 offset = Offset(pointer, current);
        float distance = offset.Length();
        if (distance < 2)
            return default;
        float strength = Math.Min(distance / radius, 1);
        // Angle chooses the two adjacent slots. Radius controls how much of the starting shape they replace.
        float angle = MathF.Atan2(-offset.Y, offset.X) - MathF.PI / 2;
        if (angle < 0)
            angle += MathF.Tau;
        float sector = angle / MathF.Tau * 3;
        int slot = Math.Min(2, (int)sector);
        float next = sector - slot;
        Span<float> weights = stackalloc float[3];
        weights.Clear();
        weights[slot] = 1 - next;
        weights[(slot + 1) % 3] = next;
        if (!hasThird)
            weights[2] = 0;
        float total = weights[0] + weights[1] + weights[2];
        return total <= .0001f ? default : (new Vector3(weights[0], weights[1], weights[2]) / total, strength * total);
    }

    private static Vector2 Offset(Point start, Point end) => new(end.X - start.X, end.Y - start.Y);
    private static Point ToPoint(Point center, Vector2 offset) =>
        new(center.X + (int)MathF.Round(offset.X), center.Y + (int)MathF.Round(offset.Y));
}
