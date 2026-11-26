using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private Panel? sculptAdjustmentSurface;
    private sealed record SculptAdjustment(SculptCommand Command, Point Start, decimal Value, float RadiusPixels, Vector3 Centre);
    private SculptAdjustment? sculptAdjustment;
    private sealed record SculptCurveGuide(Point Start, Point? Control, Point Hover, Camera Camera, Size Size);
    private SculptCurveGuide? sculptCurve;

    private bool CancelSculptCurve()
    {
        if (sculptCurve is null)
            return false;
        sculptCurve = null;
        sculptPanel.SetMessage(SculptStartHint());
        Draw();
        return true;
    }

    private ViewportGuideSegment[]? SculptCurveGuides()
    {
        if (sculptCurve is not { } curve)
            return null;
        var size = curve.Size;
        var target = curve.Camera.Target;
        Vector3 OnPlane(Point point) => target + curve.Camera.DragOnPlane(target,
            new Point(point.X - size.Width / 2, point.Y - size.Height / 2), size);
        if (curve.Control is not { } control)
            return [new(OnPlane(curve.Start), OnPlane(curve.Hover))];
        var previous = OnPlane(curve.Start);
        var guides = new ViewportGuideSegment[24];
        for (int i = 1; i <= guides.Length; i++)
        {
            var next = OnPlane(EvaluateSculptCurve(curve.Start, control, curve.Hover, i / (float)guides.Length));
            guides[i - 1] = new(previous, next);
            previous = next;
        }
        return guides;
    }

    private static Point EvaluateSculptCurve(Point first, Point control, Point last, float t)
    {
        float inverse = 1 - t;
        float start = inverse * inverse, middle = 2 * inverse * t, end = t * t;
        return new((int)MathF.Round(first.X * start + control.X * middle + last.X * end),
            (int)MathF.Round(first.Y * start + control.Y * middle + last.Y * end));
    }

    private void BeginSculptAdjustment(SculptCommand command, Point? location)
    {
        bool radius = command == SculptCommand.Radius;
        if (sculptSession is not { } editor || (radius ? !sculptPanel.CanAdjustRadius : !sculptPanel.CanAdjustStrength))
            return;
        var surface = CharacterToolInputSurface;
        var start = location ?? new Point(surface.Width / 2, surface.Height / 2);
        sculptCursorPressure = 1;
        UpdateSculptCursor(editor, start);
        float radiusPixels = 0;
        Vector3 centre = default;
        if (radius)
        {
            if (editor.Cursor is { } target && sculptPanel.Area == SculptArea.Auto)
                SetActiveSculptRegion(editor, target.Body);
            var size = ViewSize;
            var position = editor.Cursor?.Hit.Position ??
                camera.Target + camera.DragOnPlane(camera.Target, new(start.X - size.Width / 2, start.Y - size.Height / 2), size);
            var settings = sculptPanel.Settings(Keys.None);
            float metres = SurfaceSculpt.ResolveRadius(settings, camera, size, position);
            radiusPixels = camera.ProjectRadius(position, metres, size);
            if (!(radiusPixels > 0) || !float.IsFinite(radiusPixels))
                return;
            centre = position - camera.DragOnPlane(position, new Point(1, 0), size) * radiusPixels;
        }
        sculptAdjustment = new(command, start, radius ? sculptPanel.CurrentRadius : sculptPanel.CurrentStrength, radiusPixels, centre);
        sculptAdjustmentSurface = surface;
        surface.Focus();
        surface.Capture = true;
        sculptPanel.SetMessage(radius ? "离圆心越远，半径越大。单击或 Enter 确认，Esc 或右键取消。"
            : "左右移动调整强度。单击或 Enter 确认，Esc 或右键取消。");
        Draw();
    }

    private void MoveSculptAdjustment(Point point)
    {
        if (sculptAdjustment is not { } adjustment)
            return;
        if (adjustment.Command == SculptCommand.Radius)
        {
            double x = point.X - adjustment.Start.X + adjustment.RadiusPixels;
            double y = point.Y - adjustment.Start.Y;
            double distance = Math.Sqrt(x * x + y * y);
            sculptPanel.SetCurrentRadius(Math.Round(adjustment.Value * (decimal)(distance / adjustment.RadiusPixels), 1));
        }
        else
            sculptPanel.SetCurrentStrength(Math.Round(adjustment.Value + (point.X - adjustment.Start.X) / 240m, 2));
    }

    private bool EndSculptAdjustment(bool commit)
    {
        if (sculptAdjustment is not { } adjustment)
            return false;
        sculptAdjustment = null;
        var surface = sculptAdjustmentSurface;
        sculptAdjustmentSurface = null;
        if (!commit)
        {
            if (adjustment.Command == SculptCommand.Radius)
                sculptPanel.SetCurrentRadius(adjustment.Value);
            else
                sculptPanel.SetCurrentStrength(adjustment.Value);
        }
        if (surface is not null)
        {
            surface.Capture = false;
            if (sculptSession is { } editor)
                UpdateSculptCursor(editor, surface.PointToClient(Cursor.Position));
        }
        sculptPanel.SetMessage(commit ? "已更新笔刷设置。" : "已恢复笔刷设置。");
        Draw();
        return true;
    }

    private ViewportGuideSegment[]? SculptRadiusGuides()
    {
        if (sculptAdjustment is not { Command: SculptCommand.Radius } adjustment)
            return null;
        float radius = adjustment.RadiusPixels * (float)(sculptPanel.CurrentRadius / adjustment.Value);
        var centre = adjustment.Centre;
        var right = camera.DragOnPlane(centre, new Point(1, 0), ViewSize) * radius;
        var up = camera.Up * right.Length();
        var guides = new ViewportGuideSegment[40];
        var previous = centre + right;
        for (int i = 0; i < guides.Length; i++)
        {
            float angle = (i + 1) * (MathF.Tau / guides.Length);
            var next = centre + right * MathF.Cos(angle) + up * MathF.Sin(angle);
            guides[i] = new(previous, next);
            previous = next;
        }
        return guides;
    }

    private bool HandleSculptModalDown(Panel surface, MouseEventArgs mouse)
    {
        if (sculptAdjustment is not null)
        {
            if (mouse.Button == MouseButtons.Left)
                EndSculptAdjustment(commit: true);
            else if (mouse.Button == MouseButtons.Right)
                EndSculptAdjustment(commit: false);
            return true;
        }
        if (!sculptBoxReady)
            return false;
        if (mouse.Button == MouseButtons.Right)
            CancelSculptModal();
        else if (mouse.Button == MouseButtons.Left)
        {
            sculptBoxStart = sculptBoxEnd = mouse.Location;
            sculptBoxSurface = surface;
            surface.Focus();
            surface.Capture = true;
        }
        return true;
    }

    private bool HandleSculptModalMove(Panel surface, Point point)
    {
        if (sculptAdjustment is not null)
        {
            if (surface == sculptAdjustmentSurface)
                MoveSculptAdjustment(point);
            return true;
        }
        if (!sculptBoxReady)
            return false;
        if (surface == sculptBoxSurface)
        {
            sculptBoxEnd = point;
            Draw();
        }
        return true;
    }

    private bool FinishSculptBox(Panel surface, MouseEventArgs mouse)
    {
        if (surface != sculptBoxSurface || mouse.Button != MouseButtons.Left)
            return false;
        var size = ViewSize;
        var center = new Point((sculptBoxStart.X + mouse.X) / 2, (sculptBoxStart.Y + mouse.Y) / 2);
        var width = Math.Abs(sculptBoxStart.X - mouse.X);
        var height = Math.Abs(sculptBoxStart.Y - mouse.Y);
        CancelSculptModal();
        if (width < 5 || height < 5)
            return true;
        Vector3 centre = PickNavigationPoint(center) ?? camera.Target;
        var offset = camera.DragOnPlane(centre, new(center.X - size.Width / 2, center.Y - size.Height / 2), size);
        float scale = Math.Clamp(MathF.Max(width / (float)size.Width, height / (float)size.Height) * 1.08f, .05f, 2);
        var next = camera.IsOrthographic
            ? camera with { OrthographicHeight = MathF.Max(.001f, camera.OrthographicHeight * scale) }
            : camera with { Distance = MathF.Max(camera.ClipPlanes.Near * 2, camera.Distance * scale) };
        SetSculptCamera(next with { Target = camera.Target + offset, OrbitPivot = null });
        sculptPanel.SetMessage("已取景选框。");
        return true;
    }

    private bool CancelSculptModal()
    {
        if (EndSculptAdjustment(commit: false))
            return true;
        if (!sculptBoxReady)
            return CancelSculptCurve();
        var surface = sculptBoxSurface;
        sculptBoxReady = false;
        sculptBoxSurface = null;
        if (surface is not null)
            surface.Capture = false;
        CharacterToolInputSurface.Cursor = Cursors.Default;
        sculptPanel.SetMessage(SculptStartHint());
        Draw();
        return true;
    }

    private ViewportGuideSegment[]? SculptBoxGuides()
    {
        if (sculptBoxSurface is null)
            return null;
        var size = ViewSize;
        var centre = camera.Target;
        Vector3 OnPlane(int x, int y) => centre +
            camera.DragOnPlane(centre, new Point(x - size.Width / 2, y - size.Height / 2), size);
        var topLeft = OnPlane(sculptBoxStart.X, sculptBoxStart.Y);
        var topRight = OnPlane(sculptBoxEnd.X, sculptBoxStart.Y);
        var bottomLeft = OnPlane(sculptBoxStart.X, sculptBoxEnd.Y);
        var bottomRight = OnPlane(sculptBoxEnd.X, sculptBoxEnd.Y);
        return [new(topLeft, topRight), new(topRight, bottomRight), new(bottomRight, bottomLeft), new(bottomLeft, topLeft)];
    }

    private void RememberSculptStroke(SculptTarget target, SculptSettings settings, float pressure, bool start)
    {
        float radius = SurfaceSculpt.ResolveRadius(settings, camera, ViewSize, target.Hit.Position, pressure);
        Vector3 extent = new(MathF.Max(radius, .001f));
        var min = target.Hit.Position - extent;
        var max = target.Hit.Position + extent;
        if (!start && sculptLastStroke is { } previous)
        {
            min = Vector3.Min(previous.Min, min);
            max = Vector3.Max(previous.Max, max);
        }
        sculptLastStroke = (min, max);
    }
}
