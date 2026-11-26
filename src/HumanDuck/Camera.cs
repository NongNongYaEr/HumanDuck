using System.Numerics;

namespace HumanDuck;

internal enum CameraView { Front, Back, Left, Right, Top, Bottom }

internal readonly record struct Camera(Vector3 Target, float Radius, float Distance, float Yaw, float Pitch,
    CameraLens Lens = default, bool MirrorX = true, float OrthographicHeight = 0, float Roll = 0,
    Vector3? OrbitPivot = null)
{
    internal static Camera Empty => new(Vector3.Zero, 1, 4, 0, 0);

    internal static Camera Fit(Scene scene, Size size, CameraLens lens = default, bool mirrorX = true)
    {
        var extent = scene.Maximum - scene.Minimum;
        float radius = MathF.Max(0.0001f, extent.Length() / 2);
        float vertical = lens.VerticalFovRadians(size) / 2;
        float horizontal = MathF.Atan(MathF.Tan(vertical) * CameraLens.Aspect(size));
        float distance = radius / MathF.Sin(MathF.Min(vertical, horizontal)) * 1.08f;
        return new(scene.Minimum + extent / 2, radius, distance, 0, 0, lens, mirrorX);
    }

    internal static Camera FrameFront(Vector3 minimum, Vector3 maximum, Size size, float pitch = 0,
        CameraLens lens = default, bool mirrorX = true)
    {
        var half = (maximum - minimum) / 2;
        float cosine = MathF.Abs(MathF.Cos(pitch)), sine = MathF.Abs(MathF.Sin(pitch));
        float height = half.Y * cosine + half.Z * sine;
        float depth = half.Z * cosine + half.Y * sine;
        float framing = Math.Max(height, half.X / CameraLens.Aspect(size)) / MathF.Tan(lens.VerticalFovRadians(size) / 2);
        float distance = depth + framing * 1.12f;
        return new(minimum + half, Math.Max(.001f, half.Length()), Math.Max(.002f, distance), 0, pitch, lens, mirrorX);
    }

    private Vector3 Direction => new(MathF.Cos(Pitch) * MathF.Sin(Yaw), MathF.Sin(Pitch),
        MathF.Cos(Pitch) * MathF.Cos(Yaw));

    private Vector3 LevelRight => new(MathF.Cos(Yaw), 0, -MathF.Sin(Yaw));
    private Vector3 LevelUp => Vector3.Cross(Direction, LevelRight);
    private Vector3 Right => LevelRight * MathF.Cos(Roll) + LevelUp * MathF.Sin(Roll);
    internal Vector3 Up => Vector3.Cross(Direction, Right);
    internal Vector3 Eye => Target + Direction * Distance;
    internal bool IsOrthographic => OrthographicHeight > 0;
    internal Vector3 RayEyeAt(Vector3 position) =>
        IsOrthographic ? position + Direction * Vector3.Dot(Eye - position, Direction) : Eye;

    internal int ScreenXSign => MirrorX ? -1 : 1;

    internal (float Near, float Far) ClipPlanes
    {
        get
        {
            float near = Lens.Clipping.IsAutomatic
                ? MathF.Max(MathF.Max(Radius * 0.001f, 0.000001f), Distance - 2 * Radius)
                : Lens.Clipping.NearMeters;
            float far = Lens.Clipping.IsAutomatic ? Distance + 8 * Radius : Lens.Clipping.FarMeters;
            if (far == 0)
                far = IsOrthographic ? MathF.Max(near, Distance) + 8 * Radius : float.PositiveInfinity;
            return (near, far);
        }
    }

    internal Matrix4x4 Matrix(Size size)
    {
        var view = Matrix4x4.CreateLookAt(Direction * Distance, Vector3.Zero, Up);
        var (near, far) = ClipPlanes;
        float aspect = CameraLens.Aspect(size);
        var projection = IsOrthographic
            ? Matrix4x4.CreateOrthographic(OrthographicHeight * aspect, OrthographicHeight, near, far)
            : Matrix4x4.CreatePerspectiveFieldOfView(Lens.VerticalFovRadians(size), aspect, near, far);
        // DNA's legacy basis places the character's left on negative X.
        // Reflect only the display so it matches the Creator front view.
        projection.M11 *= ScreenXSign;
        return Matrix4x4.CreateTranslation(-Target) * view * projection;
    }

    internal Vector2 ProjectAxis(Vector3 axis)
    {
        var view = Matrix4x4.CreateLookAt(Direction, Vector3.Zero, Up);
        var projected = Vector3.TransformNormal(axis, view);
        return new(projected.X * ScreenXSign, projected.Y);
    }

    internal Point? Project(Vector3 position, Size size)
    {
        var clip = Vector4.Transform(new Vector4(position, 1), Matrix(size));
        if (!(clip.W > 0 && clip.Z >= 0 && clip.Z <= clip.W &&
            MathF.Abs(clip.X) < clip.W && MathF.Abs(clip.Y) < clip.W))
            return null;
        return new((int)((clip.X / clip.W + 1) * size.Width * 0.5f),
            (int)((1 - clip.Y / clip.W) * size.Height * 0.5f));
    }

    internal float WorldUnitsPerPixel(Vector3 position, Size size) =>
        UnitsPerPixel(size, Vector3.Dot(Eye - position, Direction));

    internal float ProjectRadius(Vector3 position, float worldRadius, Size size) =>
        worldRadius / WorldUnitsPerPixel(position, size);

    internal Vector3 DragOnPlane(Vector3 position, Point delta, Size size) =>
        Offset(delta.X, delta.Y, size, Vector3.Dot(Eye - position, Direction));

    internal Camera Orbit(Point delta, float speed = 1) =>
        OrbitRadians(-delta.X * ScreenXSign * .008f * speed, delta.Y * .008f * speed);

    internal Camera StepOrbit(float yawDegrees, float pitchDegrees) =>
        OrbitRadians(yawDegrees * MathF.PI / 180, pitchDegrees * MathF.PI / 180);

    private Camera OrbitRadians(float yaw, float pitch) => RotateAroundPivot(this with
    {
        Yaw = MathF.IEEERemainder(Yaw + yaw, 2 * MathF.PI),
        Pitch = pitch == 0 ? Pitch : Math.Clamp(Pitch + pitch, -MathF.PI / 2, MathF.PI / 2)
    });

    internal Camera TrackballOrbit(Point previous, Point current, Size size)
    {
        var from = TrackballPoint(previous, size);
        var to = TrackballPoint(current, size);
        var axis = Vector3.Cross(to, from);
        float sine = axis.Length();
        if (sine < 1e-6f)
            return this;
        var rotation = Quaternion.CreateFromAxisAngle(axis / sine, MathF.Atan2(sine, Vector3.Dot(to, from)));
        var direction = Vector3.Transform(Direction, rotation);
        var up = Vector3.Transform(Up, rotation);
        float yaw = MathF.Atan2(direction.X, direction.Z);
        float pitch = MathF.Atan2(direction.Y, new Vector2(direction.X, direction.Z).Length());
        var next = this with { Yaw = yaw, Pitch = pitch, Roll = 0 };
        float roll = MathF.Atan2(-Vector3.Dot(up, next.LevelRight), Vector3.Dot(up, next.LevelUp));
        return RotateAroundPivot(next with { Roll = roll });
    }

    private Vector3 TrackballPoint(Point point, Size size)
    {
        float radius = Math.Max(1, Math.Min(size.Width, size.Height)) / 2f;
        float x = (point.X - size.Width / 2f) / radius;
        float y = (size.Height / 2f - point.Y) / radius;
        float z = MathF.Sqrt(MathF.Max(0, 1 - x * x - y * y));
        return Vector3.Normalize(Right * (x * ScreenXSign) + Up * y + Direction * z);
    }

    internal Camera Align(CameraView view)
    {
        var (yaw, pitch) = view switch
        {
            CameraView.Back => (MathF.PI, 0f),
            CameraView.Left => (-MathF.PI / 2, 0f),
            CameraView.Right => (MathF.PI / 2, 0f),
            CameraView.Top => (0f, MathF.PI / 2),
            CameraView.Bottom => (0f, -MathF.PI / 2),
            _ => (0f, 0f)
        };
        return this with { Target = OrbitPivot ?? Target, Yaw = yaw, Pitch = pitch, Roll = 0 };
    }

    internal Camera Opposite() => RotateAroundPivot(this with
    {
        Yaw = MathF.IEEERemainder(Yaw + MathF.PI, 2 * MathF.PI), Pitch = -Pitch, Roll = -Roll
    });

    internal Camera WithPivot(Vector3 point) => this with { OrbitPivot = point };

    private Camera RotateAroundPivot(Camera next)
    {
        if (OrbitPivot is not { } pivot)
            return next;
        var offset = Target - pivot;
        return next with { Target = pivot + next.Right * Vector3.Dot(offset, Right) +
            next.Up * Vector3.Dot(offset, Up) + next.Direction * Vector3.Dot(offset, Direction) };
    }

    internal Camera ToggleProjection(Size size)
    {
        float tangent = VerticalViewportTangent(size);
        return IsOrthographic
            ? this with { OrthographicHeight = 0, Distance = MathF.Max(.001f, OrthographicHeight / tangent) }
            : this with { OrthographicHeight = MathF.Max(.001f, Distance * tangent) };
    }

    internal Camera FrameBounds(Vector3 minimum, Vector3 maximum, Size size)
    {
        var half = (maximum - minimum) / 2;
        float TangentExtent(Vector3 axis) => Vector3.Dot(Vector3.Abs(axis), half);
        float span = 2 * MathF.Max(TangentExtent(Up), TangentExtent(Right) / CameraLens.Aspect(size)) * 1.12f;
        var center = minimum + half;
        return this with
        {
            Target = center,
            OrbitPivot = null,
            Radius = MathF.Max(.001f, half.Length()),
            Distance = MathF.Max(.002f, TangentExtent(Direction) + span / VerticalViewportTangent(size)),
            OrthographicHeight = IsOrthographic ? MathF.Max(.001f, span) : 0
        };
    }

    private float VerticalViewportTangent(Size size) => 2 * MathF.Tan(Lens.VerticalFovRadians(size) / 2);

    private float UnitsPerPixel(Size size, float depth) =>
        (IsOrthographic ? OrthographicHeight : MathF.Max(.001f, depth) * VerticalViewportTangent(size)) /
        Math.Max(1, size.Height);

    private Vector3 Offset(float x, float y, Size size, float depth) =>
        (Right * (x * ScreenXSign) - Up * y) * UnitsPerPixel(size, depth);

    internal Camera Pan(Point delta, Size size, float speed = 1)
    {
        var offset = Offset(delta.X * speed, delta.Y * speed, size, Distance);
        return this with { Target = Target - offset, OrbitPivot = OrbitPivot - offset };
    }

    internal Camera Zoom(int delta, Point cursor, Size size, float speed = 1, Vector3? worldAnchor = null)
    {
        float x = cursor.X - size.Width / 2f;
        float y = cursor.Y - size.Height / 2f;
        float factor = MathF.Pow(.85f, delta / 120f * speed);
        float far = Radius * Math.Max(100, 4 / CameraLens.Aspect(size));
        var next = IsOrthographic
            ? this with { OrthographicHeight = Math.Clamp(OrthographicHeight * factor, Radius * .01f, far) }
            : this with { Distance = Math.Clamp(Distance * factor, Radius * .08f, far) };
        float depth = worldAnchor is { } anchor ? Vector3.Dot(Eye - anchor, Direction) : Distance;
        float nextDepth = depth + next.Distance - Distance;
        if (!IsOrthographic && worldAnchor is { } && nextDepth <= next.ClipPlanes.Near)
        {
            float near = Lens.Clipping.IsAutomatic ? MathF.Max(Radius * .001f, .000001f) : ClipPlanes.Near;
            next = next with { Distance = MathF.Min(Distance, MathF.Max(next.Distance,
                Distance - depth + near * 1.01f)) };
            nextDepth = depth + next.Distance - Distance;
        }
        if (worldAnchor is { } pivot)
        {
            var relative = pivot - Target;
            var plane = relative - Direction * Vector3.Dot(relative, Direction);
            float ratio = next.UnitsPerPixel(size, nextDepth) / UnitsPerPixel(size, depth);
            return next with { Target = Target + plane * (1 - ratio) };
        }
        return next with { Target = Target + Offset(x, y, size, depth) - next.Offset(x, y, size, nextDepth) };
    }
}
