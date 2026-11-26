using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal sealed record UnrealLumenScene(
    [property: JsonPropertyName("blueprint")] string Blueprint,
    [property: JsonPropertyName("camera")] UnrealLumenScene.CameraSettings Camera,
    [property: JsonPropertyName("resolution")] UnrealLumenScene.OutputSize Resolution,
    [property: JsonPropertyName("background_srgb")] float[]? BackgroundSrgb,
    [property: JsonPropertyName("lighting")] UnrealLumenScene.LightingSettings Lighting)
{
    private const float DegreesPerRadian = 180 / MathF.PI;
    private const int MinimumOutputSide = 16;
    private const int MaximumOutputSide = 1920;
    [JsonPropertyName("schema_version")]
    public int SchemaVersion => 1;

    [JsonPropertyName("exposure_ev")]
    public float ExposureEv { get; init; }

    [JsonPropertyName("floor_srgb"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float[]? FloorSrgb { get; init; }

    [JsonPropertyName("character_lod")]
    public int CharacterLod => 0;

    [JsonPropertyName("live_appearance"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? LiveAppearance { get; init; }

    internal sealed record CameraSettings(
        [property: JsonPropertyName("position_cm")] float[] PositionCm,
        [property: JsonPropertyName("target_cm")] float[] TargetCm,
        [property: JsonPropertyName("rotation_deg")] float[] RotationDeg,
        [property: JsonPropertyName("vertical_fov_degrees")] float VerticalFovDegrees,
        [property: JsonPropertyName("near_clip_cm")] float NearClipCm,
        [property: JsonPropertyName("far_clip_cm")] float? FarClipCm,
        [property: JsonPropertyName("mirror_horizontally")] bool MirrorHorizontally);

    internal sealed record OutputSize(
        [property: JsonPropertyName("width")] int Width,
        [property: JsonPropertyName("height")] int Height);

    internal sealed record LightingSettings(
        [property: JsonPropertyName("preset")] string Preset,
        [property: JsonPropertyName("yaw_degrees")] float YawDegrees,
        [property: JsonPropertyName("lights")] Light[] Lights,
        [property: JsonPropertyName("warnings")] string[] Warnings)
    {
        [JsonPropertyName("creator_environment"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CreatorEnvironment { get; init; }

        [JsonPropertyName("camera_yaw_degrees"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public float CameraYawDegrees { get; init; }
    }

    internal sealed record Light(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("position_cm")] float[] PositionCm,
        [property: JsonPropertyName("rotation_deg")] float[] RotationDeg,
        [property: JsonPropertyName("direction")] float[] Direction,
        [property: JsonPropertyName("color_srgb")] float[] ColorSrgb,
        [property: JsonPropertyName("intensity")] float Intensity,
        [property: JsonPropertyName("units")] string Units,
        [property: JsonPropertyName("cast_shadows")] bool CastShadows)
    {
        [JsonPropertyName("attenuation_radius_cm"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? AttenuationRadiusCm { get; init; }
        [JsonPropertyName("source_width_cm"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? SourceWidthCm { get; init; }
        [JsonPropertyName("source_height_cm"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? SourceHeightCm { get; init; }
        [JsonPropertyName("ray_traced_shadow_samples"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? RayTracedShadowSamples { get; init; }
    }

    internal static UnrealLumenScene Create(Camera camera, ViewportLight light, Size viewportSize, string blueprint = "",
        int maximumOutputSide = MaximumOutputSide)
    {
        if (viewportSize.Width < MinimumOutputSide || viewportSize.Height < MinimumOutputSide)
            throw new ArgumentOutOfRangeException(nameof(viewportSize), "视口宽高至少为 16 像素才能渲染 Lumen 预览。");
        if (!light.IsValid)
            throw new ArgumentOutOfRangeException(nameof(light), "当前视口灯光参数无效。");

        // NativeOutfitPreview verifies the inverse of this basis against the assembled UE body bind.
        var position = ToUnrealAxes(camera.Eye) * 100;
        var target = ToUnrealAxes(camera.Target) * 100;
        var direction = target - position;
        var (near, far) = camera.ClipPlanes;
        if (!Finite(position) || !Finite(target) || !(direction.LengthSquared() > 0) ||
            !float.IsFinite(near) || !(near > 0 && far > near))
            throw new ArgumentOutOfRangeException(nameof(camera), "当前视口相机参数无效。");

        float scale = Math.Min(1, maximumOutputSide / (float)Math.Max(viewportSize.Width, viewportSize.Height));
        var resolution = new OutputSize((int)MathF.Round(viewportSize.Width * scale),
            (int)MathF.Round(viewportSize.Height * scale));
        if (resolution.Width < MinimumOutputSide || resolution.Height < MinimumOutputSide)
            throw new ArgumentOutOfRangeException(nameof(viewportSize), "当前视口比例超出 Lumen 预览支持范围。");

        // Keep the viewport's horizontal framing when scaling to whole output pixels.
        float horizontalFov = camera.Lens.HorizontalFovDegrees(viewportSize);
        float verticalFov = 2 * MathF.Atan(MathF.Tan(horizontalFov / (2 * DegreesPerRadian)) *
            resolution.Height / resolution.Width) * DegreesPerRadian;
        if (!(horizontalFov is > 0 and <= 170) || !(verticalFov is >= .01f and <= 179.9f))
            throw new ArgumentOutOfRangeException(nameof(camera), "当前镜头视场角超出 Lumen 预览支持范围。");
        var settings = new CameraSettings(Components(position), Components(target), RotationFromDirection(direction),
            verticalFov, near * 100, camera.Lens.Clipping.IsAutomatic || float.IsPositiveInfinity(far) ? null : far * 100,
            !camera.MirrorX);
        var lighting = light.Preset switch
        {
            ViewportLighting.Studio => StudioLighting(camera, light),
            >= ViewportLighting.CreatorStudio => CreatorLighting(camera, light),
            _ => LocalLighting(light)
        };
        var background = light.BackgroundRgb is { } rgb
            ? Rgb((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255)
            : lighting.CreatorEnvironment is null ? DefaultBackground(light.Preset) : null;
        return new(blueprint, settings, resolution, background, lighting)
        {
            FloorSrgb = light.Preset == ViewportLighting.Studio ? [.40f, .41f, .43f] : null
        };
    }

    private static LightingSettings StudioLighting(Camera camera, ViewportLight light)
    {
        // Follow the view around the subject without following zoom or camera pitch.
        float yaw = MathF.IEEERemainder(light.YawDegrees + camera.Yaw * DegreesPerRadian, 360);
        var rotation = Matrix4x4.CreateRotationZ(yaw / DegreesPerRadian);
        return new(light.Preset.ToString(), yaw,
        [
            Softbox("Key", new(-145, 215, 225), 112, 13, 135, 180, [1f, .97f, .94f]) with { RayTracedShadowSamples = 8 },
            Softbox("Fill", new(125, 190, 155), 105, 5, 170, 200, [.96f, .98f, 1f]),
            Softbox("Rim", new(120, -135, 218), 125, 3.5f, 100, 155, [.94f, .97f, 1f])
        ], []);

        Light Softbox(string name, Vector3 position, float aimHeight, float candelas, float width, float height, float[] color)
        {
            position = Vector3.Transform(position, rotation);
            var direction = Vector3.Normalize(new Vector3(0, 0, aimHeight) - position);
            return new(name, "rect", Components(position), RotationFromDirection(direction), Components(direction),
                color, candelas, "candelas", name == "Key")
            {
                AttenuationRadiusCm = 800,
                SourceWidthCm = width,
                SourceHeightCm = height
            };
        }
    }

    private static LightingSettings LocalLighting(ViewportLight light)
    {
        // Match the key directions and key/fill ratios from PreviewKeyLight and PreviewDiffuse in Viewport.hlsl.
        var (key, keyStrength, fillStrength) = light.Preset switch
        {
            ViewportLighting.Soft => (new Vector3(-.65f, .55f, .54f), .44f, .54f),
            _ => (new Vector3(.36f, .48f, -.80f), .86f, .22f)
        };
        float angle = light.YawDegrees / DegreesPerRadian;
        var rotation = Matrix4x4.CreateRotationZ(angle);
        var keyDirection = Vector3.TransformNormal(-ToUnrealAxes(key), rotation);
        var fillDirection = Vector3.TransformNormal(-ToUnrealAxes(new Vector3(-.22f, .45f, .86f)), rotation);
        const float PreviewLux = 3;
        return new(light.Preset.ToString(), light.YawDegrees,
            [Directional("Key", keyDirection, keyStrength * PreviewLux, true),
             Directional("Fill", fillDirection, fillStrength * PreviewLux, false)],
            ["本地预设的环境填光用辅助方向灯近似，Lumen 的强度和影调会与交互视口不同。"]);
    }

    private static Light Directional(string name, Vector3 direction, float intensity, bool shadows)
    {
        direction = Vector3.Normalize(direction);
        return new(name, "directional", [0, 0, 0], RotationFromDirection(direction), Components(direction),
            [1, 1, 1], intensity, "lux", shadows);
    }

    private static LightingSettings CreatorLighting(Camera camera, ViewportLight light)
    {
        string preset = light.Preset.ToString();
        return new(preset, light.YawDegrees, [], [])
        {
            CreatorEnvironment = preset["Creator".Length..],
            CameraYawDegrees = MathF.IEEERemainder(camera.Yaw * DegreesPerRadian, 360)
        };
    }

    private static float[] DefaultBackground(ViewportLighting preset) => preset switch
    {
        ViewportLighting.Soft => [.23f, .25f, .28f],
        ViewportLighting.Rim => [.052f, .057f, .075f],
        _ => [.19f, .21f, .24f]
    };

    private static float[] RotationFromDirection(Vector3 direction) =>
        [MathF.Atan2(direction.Z, MathF.Sqrt(direction.X * direction.X + direction.Y * direction.Y)) * DegreesPerRadian,
         MathF.Atan2(direction.Y, direction.X) * DegreesPerRadian, 0];

    private static Vector3 ToUnrealAxes(Vector3 vector) => NativeOutfitPreview.MetaHumanNormal(vector);
    private static float[] Components(Vector3 vector) => [vector.X, vector.Y, vector.Z];
    private static float[] Rgb(float red, float green, float blue) => [red / 255, green / 255, blue / 255];
    private static bool Finite(Vector3 vector) => float.IsFinite(vector.X) && float.IsFinite(vector.Y) && float.IsFinite(vector.Z);
}
