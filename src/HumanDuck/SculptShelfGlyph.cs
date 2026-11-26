using System.Drawing.Drawing2D;

namespace HumanDuck;

internal static class SculptShelfGlyph
{
    internal static void Draw(Graphics g, SculptCommand command, Color color)
    {
        using var pen = new Pen(color, 1.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var ink = new SolidBrush(color);
        switch (command)
        {
            case SculptCommand.Grab:
                Path((8, 20), (4, 13), (5, 11), (8, 14), (8, 5), (11, 5), (11, 12), (11, 3), (14, 3),
                    (14, 12), (14, 6), (17, 6), (17, 13), (17, 9), (20, 10), (20, 16), (17, 21), (8, 21));
                break;
            case SculptCommand.ElasticGrab:
                Path((2, 15), (6, 15), (8, 10), (10, 18), (13, 6), (16, 14), (19, 14));
                Arrow(16, 14, 22, 14);
                break;
            case SculptCommand.ContourGrab:
                Curve((3, 17), (10, 9), (17, 18), (22, 6));
                Dot(12, 12);
                Arrow(12, 11, 12, 3);
                break;
            case SculptCommand.Nudge:
                Curve((2, 19), (7, 10), (16, 18), (22, 14));
                Arrow(6, 8, 19, 8);
                break;
            case SculptCommand.Scale:
                g.DrawRectangle(pen, 8, 8, 8, 8);
                Arrow(7, 7, 3, 3);
                Arrow(17, 17, 21, 21);
                break;
            case SculptCommand.Rotate:
                Arc(4, 4, 16, 16, -45, 305);
                Path((7, 20), (11, 20), (10, 16));
                Dot(12, 12);
                break;
            case SculptCommand.Inflate:
                Curve((2, 20), (6, 20), (8, 10), (12, 10), (16, 10), (18, 20), (22, 20));
                Arrow(12, 10, 12, 3);
                break;
            case SculptCommand.Pinch:
                Arrow(2, 12, 9, 12);
                Arrow(22, 12, 15, 12);
                Path((12, 6), (12, 18));
                break;
            case SculptCommand.Clay:
                Path((3, 17), (7, 17), (10, 12), (16, 12), (19, 17), (22, 17));
                Path((6, 20), (19, 20));
                Path((10, 8), (16, 8));
                break;
            case SculptCommand.Draw:
                Path((4, 19), (6, 14), (16, 4), (20, 8), (10, 18), (4, 19));
                Path((13, 7), (17, 11));
                break;
            case SculptCommand.DrawSharp:
                Path((3, 19), (7, 8), (15, 4), (12, 12), (3, 19), (21, 19));
                break;
            case SculptCommand.Crease:
                Path((2, 8), (6, 8), (12, 18), (18, 8), (22, 8));
                Path((4, 15), (8, 15), (12, 21), (16, 15), (20, 15));
                break;
            case SculptCommand.FineCrease:
                Curve((2, 8), (9, 8), (11, 15), (12, 15), (13, 15), (15, 8), (22, 8));
                Curve((3, 17), (9, 17), (10, 20), (12, 20), (14, 20), (15, 17), (21, 17));
                break;
            case SculptCommand.Scrape:
                Path((3, 16), (21, 16), (18, 12), (6, 12), (3, 16));
                Path((12, 12), (16, 5), (19, 5));
                Path((5, 20), (19, 20));
                break;
            case SculptCommand.Flatten:
                Arrow(7, 4, 7, 13);
                Arrow(17, 4, 17, 13);
                Path((3, 17), (21, 17));
                break;
            case SculptCommand.Smooth:
                Curve((2, 15), (8, 5), (16, 19), (22, 9));
                break;
            case SculptCommand.Relax:
                Curve((3, 8), (8, 13), (16, 13), (21, 8));
                Curve((3, 16), (8, 11), (16, 11), (21, 16));
                break;
            case SculptCommand.Restore:
                Arc(5, 5, 14, 14, 217, 275);
                Path((4, 6), (4, 12), (10, 12));
                Dot(12, 12);
                break;
            case SculptCommand.Mask:
                Path((3, 7), (21, 7), (20, 14), (16, 17), (12, 15), (8, 17), (4, 14), (3, 7));
                Dot(8, 11);
                Dot(16, 11);
                break;
            case SculptCommand.LipRoll:
                Lips();
                Arc(9, 12, 8, 8, 0, 185);
                Path((7, 17), (9, 15), (12, 17));
                break;
            case SculptCommand.MouthDepth:
                Lips();
                Arrow(5, 18, 19, 18);
                Path((8, 15), (5, 18), (8, 21));
                break;
            case SculptCommand.RadiusValue:
                Circle(12, 12, 9);
                Dot(12, 12);
                Arrow(12, 12, 18, 7);
                break;
            case SculptCommand.StrengthValue:
                Path((13, 2), (6, 13), (12, 13), (10, 22), (18, 10), (12, 10), (13, 2));
                break;
            case SculptCommand.Hardness:
                Circle(12, 12, 9);
                g.FillPie(ink, 5, 5, 14, 14, -90, 180);
                break;
            case SculptCommand.ScreenRadius:
                g.DrawRectangle(pen, 3, 5, 18, 13);
                g.FillRectangle(ink, 7, 9, 4, 4);
                g.FillRectangle(ink, 13, 12, 4, 4);
                break;
            case SculptCommand.Symmetry:
                Path((12, 3), (12, 21));
                Path((8, 6), (3, 12), (8, 18), (8, 6));
                Path((16, 6), (21, 12), (16, 18), (16, 6));
                break;
            case SculptCommand.FrontOnly:
                Eye();
                Dot(12, 12);
                break;
            case SculptCommand.ShowMask:
                Eye();
                g.FillPie(ink, 7, 7, 10, 10, -90, 180);
                break;
            case SculptCommand.ProtectRig:
                Path((12, 3), (20, 6), (19, 14), (16, 18), (12, 21), (8, 18), (5, 14), (4, 6), (12, 3));
                Path((8, 11), (11, 14), (16, 9));
                break;
            case SculptCommand.BrushFalloff:
                Circle(12, 12, 9);
                Circle(12, 12, 5);
                Dot(12, 12);
                break;
            case SculptCommand.FalloffCurve:
                Path((4, 4), (4, 20), (21, 20));
                Curve((5, 6), (10, 6), (10, 17), (20, 17));
                break;
            case SculptCommand.StrokeSettings:
                Curve((3, 19), (5, 7), (18, 17), (21, 5));
                Dot(4, 16);
                Dot(11, 12);
                Dot(19, 10);
                break;
            case SculptCommand.StrokeAxis:
                Arrow(5, 19, 5, 4);
                Arrow(5, 19, 20, 19);
                Arrow(5, 19, 17, 7);
                break;
            case SculptCommand.BrushSpacing:
                Dot(3, 9);
                Dot(12, 9);
                Dot(21, 9);
                Arrow(12, 16, 4, 16);
                Arrow(12, 16, 20, 16);
                break;
            case SculptCommand.StabilizerDistance:
                Path((4, 18), (6, 14), (10, 13), (14, 13), (18, 9));
                Circle(20, 7, 2);
                Dot(4, 18);
                break;
            case SculptCommand.PreserveVolume:
                Path((12, 3), (21, 8), (21, 16), (12, 21), (3, 16), (3, 8), (12, 3));
                Path((3, 8), (12, 13), (21, 8));
                Path((12, 13), (12, 21));
                break;
            case SculptCommand.FaceSetOnly:
                Path((3, 4), (20, 6), (21, 19), (6, 21), (3, 4), (12, 10), (20, 6));
                Path((12, 10), (6, 21));
                Dot(15, 15);
                break;
            case SculptCommand.IgnoreOcclusion:
                Path((7, 4), (17, 4), (17, 9));
                Path((17, 15), (17, 20), (7, 20), (7, 15));
                Arrow(2, 12, 22, 12);
                break;
            case SculptCommand.PenRadius:
            case SculptCommand.PenStrength:
                Path((10, 11), (17, 4), (20, 7), (13, 14), (9, 15), (10, 11));
                if (command == SculptCommand.PenRadius)
                    Circle(7, 17, 4);
                else
                    Arrow(6, 9, 6, 20);
                break;
            case SculptCommand.PressureCurve:
                Path((3, 5), (3, 20), (21, 20));
                Curve((5, 17), (11, 17), (15, 5), (21, 5));
                Dot(14, 11);
                break;
            case SculptCommand.FullPressure:
                Arrow(12, 20, 12, 8);
                Path((4, 4), (20, 4));
                break;
            case SculptCommand.PressureDeadZone:
                Path((3, 19), (10, 19), (20, 6));
                Path((3, 15), (10, 15));
                Dot(10, 19);
                break;
            case SculptCommand.ResetBrush:
                Arc(4, 4, 16, 16, 215, 278);
                Path((3, 5), (3, 12), (10, 12));
                break;
            case SculptCommand.SaveBrushPreset:
                Path((4, 15), (4, 20), (20, 20), (20, 15));
                Arrow(12, 4, 12, 15);
                break;
            case SculptCommand.LoadBrushPreset:
                Path((4, 15), (4, 20), (20, 20), (20, 15));
                Arrow(12, 15, 12, 4);
                break;
        }

        void Path(params (float X, float Y)[] points) =>
            g.DrawLines(pen, points.Select(point => new PointF(point.X, point.Y)).ToArray());
        void Curve(params (float X, float Y)[] points) =>
            g.DrawBeziers(pen, points.Select(point => new PointF(point.X, point.Y)).ToArray());
        void Circle(float x, float y, float radius) => g.DrawEllipse(pen, x - radius, y - radius, 2 * radius, 2 * radius);
        void Dot(float x, float y) => g.FillEllipse(ink, x - 1.25f, y - 1.25f, 2.5f, 2.5f);
        void Arc(float x, float y, float w, float h, float start, float sweep) => g.DrawArc(pen, x, y, w, h, start, sweep);
        void Arrow(float x, float y, float tx, float ty)
        {
            float angle = MathF.Atan2(ty - y, tx - x);
            Path((x, y), (tx, ty));
            Path((tx - 4 * MathF.Cos(angle - .65f), ty - 4 * MathF.Sin(angle - .65f)), (tx, ty),
                (tx - 4 * MathF.Cos(angle + .65f), ty - 4 * MathF.Sin(angle + .65f)));
        }
        void Eye() => Curve((2, 12), (7, 5), (17, 5), (22, 12), (17, 19), (7, 19), (2, 12));
        void Lips()
        {
            Curve((3, 10), (8, 7), (9, 4), (12, 7), (15, 4), (16, 7), (21, 10));
            Curve((3, 10), (8, 16), (16, 16), (21, 10));
        }
    }
}
