using System.Numerics;

namespace HumanDuck;

internal static partial class SurfaceRendering
{
    // The quick UE mesh accepts vertex colors. Use the face landmarks and matte shapes of Viewport.hlsl.
    private static Vector3 PreviewMakeupColor(Vector3 color, Vector3 p, Vector3[] points, MakeupAppearance makeup)
    {
        var foundation = makeup.Foundation;
        if (foundation.Style != 0)
        {
            float front = Smooth(-.72f, -.12f, p.Z) * Smooth(points[7].Y - .11f, points[7].Y + .33f, p.Y);
            color = Vector3.Lerp(color, foundation.Color, foundation.Amount * front);
            var offset = new Vector3(0, .19f, 0);
            var radius = new Vector3(.36f, .28f, .42f);
            float distance = Math.Min(((p - points[1] + offset) / radius).Length(), ((p - points[2] + offset) / radius).Length());
            color = Vector3.Lerp(color, Vector3.Lerp(foundation.Color, Vector3.One, .13f),
                foundation.Concealer * .67f * (1 - Smooth(.2f, 1, distance)));
        }
        var eyes = makeup.Eyes;
        if (eyes.Style != 0)
        {
            Vector2 mask = Vector2.Max(EyeMask(p, points[1], eyes.Style), EyeMask(p, points[2], eyes.Style));
            color = Vector3.Lerp(color, eyes.Color, eyes.Amount * mask.X);
            color = Vector3.Lerp(color, eyes.Secondary, eyes.Amount * mask.Y);
        }
        var blush = makeup.Blush;
        if (blush.Style != 0)
        {
            float mask = Math.Max(CheekMask(p, points[5], blush.Style), CheekMask(p, points[6], blush.Style));
            color = Vector3.Lerp(color, blush.Color, blush.Amount * mask * .75f);
        }
        var lips = makeup.Lips;
        if (lips.Style != 0)
        {
            var q = p - points[4];
            float width = lips.Style switch { 1 => .36f, 2 => .43f, _ => .38f };
            float cupid = lips.Style == 3 ? .026f * MathF.Exp(-MathF.Abs(q.X) * 23) : 0;
            float mask = Ellipse(q.X, q.Y + .018f + cupid, width, lips.Style == 1 ? .098f : .115f, .73f);
            color = Vector3.Lerp(color, lips.Color, lips.Amount * mask * Smooth(-.24f, -.045f, q.Z));
        }
        return color;
    }

    private static Vector2 EyeMask(Vector3 p, Vector3 center, int style)
    {
        var q = p - center;
        float x = q.X * MathF.Sign(center.X), t = Math.Min(1, MathF.Abs(x) / .27f);
        float arch = .095f * (1 - t * t) - .022f * t;
        float wing = style switch { 4 => .13f, 7 or 8 => .08f, _ => .022f };
        float outer = Smooth(.20f, .28f, x) * wing;
        float span = 1 - Smooth(.25f + outer, .30f + outer, MathF.Abs(x));
        float line = arch + outer * .56f;
        float width = style switch { 8 => .043f, 5 or 6 => .030f, _ => .018f };
        float upper = 1 - Smooth(width * .36f, width, MathF.Abs(q.Y - line));
        if (style == 7)
            upper = Math.Max(upper, .8f * (1 - Smooth(.004f, .015f, MathF.Abs(q.Y - line - .058f))));
        float lower = style is 3 or 5 or 6 or 7 ? 1 - Smooth(.008f, width, MathF.Abs(q.Y + arch * .72f + .028f)) : 0;
        float shadowWidth = style switch { 2 or 6 => .21f, 5 => .15f, _ => .085f };
        float shadow = Ellipse(x - .020f, q.Y - .12f, .36f, shadowWidth, .20f);
        return new Vector2(shadow * .85f, Math.Max(upper, lower) * span) * Smooth(-.22f, -.07f, q.Z);
    }

    private static float CheekMask(Vector3 p, Vector3 center, int style)
    {
        var q = p - center;
        float x = q.X * MathF.Sign(center.X) - .045f;
        float lift = style switch { 3 => -.085f, 4 => .14f, _ => .015f };
        float slope = style switch { 1 => .47f, 4 => .23f, _ => -.08f };
        return Ellipse(x, q.Y - lift - slope * x, style == 2 ? .35f : .43f, style == 2 ? .23f : .19f, .10f) *
            Smooth(-.26f, -.065f, q.Z);
    }

    private static float Ellipse(float x, float y, float width, float height, float inner) =>
        1 - Smooth(inner, 1, new Vector2(x / width, y / height).Length());

    private static float Smooth(float low, float high, float value)
    {
        float t = Math.Clamp((value - low) / (high - low), 0, 1);
        return t * t * (3 - 2 * t);
    }
}
