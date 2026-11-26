using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HumanDuck;

// Static layout attributes are separate from the skinned 36-byte vertex ABI.
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct SurfaceVertex(Vector2 Uv, Vector3 Rest);

[InlineArray(28)]
internal struct SurfaceLook
{
    private Vector4 value;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SurfaceDraw
{
    internal uint FirstIndex;
    internal uint IndexCount;
    internal SurfaceLook Look;
}

internal readonly record struct ViewportSkinUsage(int UserChannels, bool MicroNormal, bool MicroCavity);
internal readonly record struct ViewportSurfaceUsage(ViewportSkinUsage Head, ViewportSkinUsage Body, int ExpressionSlots,
    bool LocalColorMask)
{
    internal bool HasUserMaps => Head.UserChannels != 0 || Body.UserChannels != 0 || ExpressionSlots != 0;
}

internal static partial class SurfaceRendering
{
    internal const int FirstCavitySlot = FaceExpressionPreview.FirstMaskSlot + FaceExpressionPreview.MaskCount;
    internal const int SkinMicroNormalSlot = FirstCavitySlot + 2;
    internal const int SkinAccentMaskSlotOne = SkinMicroNormalSlot + 1;
    internal const int SkinAccentMaskSlotTwo = SkinAccentMaskSlotOne + 1;
    internal const int SkinMicroCavitySlot = SkinAccentMaskSlotTwo + 1;
    internal const int CavityChannel = 1 << 10;
    internal const int StockAccentChannel = 1 << 11;
    internal const int StockMicroCavityChannel = 1 << 12;
    private const int CreatorPackedCavityChannel = 1 << 13;
    private enum PartKind { Legacy, Head, Body, LeftEye, RightEye, Fiber, NativeOutfit, BrowCards }

    private sealed record Part(MeshPart Mesh, PartKind Kind);
    private sealed record Geometry(SurfaceVertex[] Attributes, Vector3[] Landmarks, Vector3 BodyRanges,
        Vector2? HeadMapTile, Vector2? BodyMapTile);
    internal sealed record Upload(SurfaceVertex[] Attributes, SurfaceDraw[] Draws, int MaterialMask, float[]? FaceWeights,
        ViewportSurfaceUsage Usage, NativeOutfitViewportTexture[] OutfitTextures);
    private static readonly ConditionalWeakTable<Vector3[], Geometry> Neutral = new();

    internal static Upload? Prepare(Scene scene)
    {
        var appearance = scene.Surface ?? SurfaceAppearance.Default;
        var material = scene.MaterialMaps is { Enabled: true } enabled ? enabled : null;
        var expression = scene.MaterialMaps is { ExpressionEnabled: true, HasExpression: true } animated ? animated : null;
        var weights = expression is null ? null : FaceExpressionPreview.Weights(scene.AnimatedFaceMaps);
        var microSkin = scene.SurfaceUvs.Length == 0 ? null : SkinMicroDetail.Current;
        bool hasFiberMaterial = scene.Parts.Any(part => part.FiberRoughness.HasValue);
        bool hasOutfit = scene.Parts.Any(part => part.NativeOutfit is not null);
        bool hasBrowCards = scene.Parts.Any(part => part.CreatorBrow is not null);
        if ((appearance == SurfaceAppearance.Default && material is null && weights is null && !hasFiberMaterial && !hasOutfit &&
            !hasBrowCards && microSkin is null) ||
            scene.Vertices.Length == 0)
            return null;
        if (!appearance.IsValid)
            throw new InvalidOperationException("皮肤、眼睛或妆容参数超出预览范围。");

        var parts = scene.Parts.Select(part => new Part(part, Kind(part))).OrderBy(part => part.Mesh.FirstIndex).ToArray();
        var makeup = appearance.Makeup?.VisibleLayers;
        bool hasMakeup = makeup is not null && (makeup.Foundation.Style != 0 || makeup.Eyes.Style != 0 ||
            makeup.Blush.Style != 0 || makeup.Lips.Style != 0);
        bool hasFaceBaseColor = material?.Face?.BaseColor is not null;
        int faceMaps = MapChannels(material?.Face);
        int bodyMaps = MapChannels(material?.Body);
        int deltas = 0;
        if (weights is not null && expression is not null)
        {
            for (int slot = FaceExpressionPreview.FirstDeltaSlot; slot < FaceExpressionPreview.FirstMaskSlot; slot++)
            {
                var binding = MaterialOverrides.Slots[slot];
                if (expression.Get(binding.Region, binding.Kind) is not null)
                    deltas |= 1 << (slot - FaceExpressionPreview.FirstDeltaSlot);
            }
        }
        bool Procedural(PartKind kind) => kind switch
        {
            PartKind.Head => appearance.Skin is not null || hasMakeup,
            PartKind.Body => appearance.Skin is not null,
            PartKind.LeftEye => appearance.LeftEye is not null || hasFaceBaseColor,
            PartKind.RightEye => appearance.RightEye is not null || hasFaceBaseColor,
            PartKind.Fiber or PartKind.NativeOutfit or PartKind.BrowCards => true,
            _ => false
        };
        int Maps(PartKind kind) => kind switch { PartKind.Head => faceMaps, PartKind.Body => bodyMaps, _ => 0 };
        bool Active(PartKind kind) => Procedural(kind) || Maps(kind) != 0 || (kind == PartKind.Head && deltas != 0);
        if (microSkin is null && !parts.Any(part => Active(part.Kind)))
            return null;
        if (scene.SurfaceUvs.Length == 0 && parts.Any(part => Maps(part.Kind) != 0 ||
            (part.Kind == PartKind.Head && deltas != 0)))
            throw new InvalidOperationException("无法预览贴图。当前 DNA 网格缺少 UV 坐标。");

        var geometry = GetGeometry(scene, parts);
        bool hasAuthoredAccents = geometry.HeadMapTile is not null && appearance.Skin is { Accents: var accents } &&
            accents != SkinAccents.Default && SkinAccentMaskSet.Current is not null;
        Vector2? Tile(PartKind kind) => kind switch { PartKind.Head => geometry.HeadMapTile, PartKind.Body => geometry.BodyMapTile, _ => null };
        bool UseMicroSkin(PartKind kind) => microSkin is not null && (Maps(kind) & 2) == 0 && Tile(kind) is not null;
        bool UseStockMicroCavity(PartKind kind) => microSkin?.Cavity is not null && (Maps(kind) & CavityChannel) == 0 && Tile(kind) is not null;
        bool SurfaceActive(PartKind kind) => Active(kind) || UseMicroSkin(kind) || UseStockMicroCavity(kind);
        if (!parts.Any(part => SurfaceActive(part.Kind)))
            return null;
        var attributes = geometry.Attributes;
        if (attributes.Length != scene.Vertices.Length)
            Array.Resize(ref attributes, scene.Vertices.Length);
        if (hasOutfit)
        {
            if (scene.NativeOutfitAttributes is not { } native || native.VertexStart < 0 ||
                native.Uvs.Length > attributes.Length - native.VertexStart)
                throw new InvalidOperationException("原生 Outfit 的有效 UV 范围无效。");
            if (ReferenceEquals(attributes, geometry.Attributes))
                attributes = (SurfaceVertex[])attributes.Clone();
            for (int i = 0; i < native.Uvs.Length; i++)
                attributes[native.VertexStart + i] = new(native.Uvs[i], Vector3.Zero);
        }
        if (hasBrowCards)
        {
            if (ReferenceEquals(attributes, geometry.Attributes))
                attributes = (SurfaceVertex[])attributes.Clone();
            foreach (var part in parts)
            {
                if (part.Mesh.CreatorBrow is not { } brow)
                    continue;
                if (brow.VertexStart < 0 || brow.Uvs.Length > attributes.Length - brow.VertexStart)
                    throw new InvalidOperationException("眉毛卡片的 UV 范围无效。");
                for (int i = 0; i < brow.Uvs.Length; i++)
                    attributes[brow.VertexStart + i] = new(brow.Uvs[i], Vector3.Zero);
            }
        }

        var draws = new List<SurfaceDraw>(parts.Length + 1);
        var outfits = new List<NativeOutfitViewportTexture>();
        int materialMask = 0;
        ViewportSurfaceUsage usage = default;
        int end = 0;
        int solidCount = scene.LashMaterial?.FirstIndex ?? scene.Indices.Length;
        foreach (var part in parts)
        {
            var mesh = part.Mesh;
            if (mesh.FirstIndex >= solidCount || mesh.IndexCount == 0)
                continue;
            if (mesh.FirstIndex > end)
                AddDraw(end, mesh.FirstIndex - end, PartKind.Legacy);
            AddDraw(mesh.FirstIndex, mesh.IndexCount, SurfaceActive(part.Kind) ? part.Kind : PartKind.Legacy,
                mesh.FiberRoughness, mesh.NativeOutfit, mesh.CreatorBrow);
            end = mesh.FirstIndex + mesh.IndexCount;
        }
        if (end < solidCount)
            AddDraw(end, solidCount - end, PartKind.Legacy);
        return new(attributes, draws.ToArray(), materialMask, deltas != 0 ? weights : null, usage, outfits.ToArray());

        void AddDraw(int start, int count, PartKind kind, float? fiberRoughness = null, NativeOutfitViewportMaterial? outfit = null,
            CreatorBrowDraw? brow = null)
        {
            var draw = new SurfaceDraw { FirstIndex = (uint)start, IndexCount = (uint)count };
            Span<Vector4> look = draw.Look;
            if (kind is PartKind.Head or PartKind.Body)
            {
                int maps = Maps(kind);
                WriteSkin(look, appearance.Skin, makeup, geometry, kind == PartKind.Head, (maps & 1) != 0);
                int faceDeltas = kind == PartKind.Head ? deltas : 0;
                var localNormal = UseMicroSkin(kind) ? microSkin : null;
                bool stockAccents = kind == PartKind.Head && hasAuthoredAccents;
                var localCavity = UseStockMicroCavity(kind) ? microSkin : null;
                var regionMaps = kind == PartKind.Head ? material?.Face : material?.Body;
                bool packedCavity = regionMaps?.Cavity?.CavityEncoding == MaterialCavityEncoding.CreatorPacked;
                var skinUsage = new ViewportSkinUsage(maps, localNormal is not null, localCavity is not null);
                usage = kind == PartKind.Head ? usage with
                {
                    Head = skinUsage, ExpressionSlots = faceDeltas, LocalColorMask = stockAccents
                } : usage with { Body = skinUsage };
                look[0].W = maps | (Procedural(kind) ? 0 : 8) | (faceDeltas << 4) |
                    (stockAccents ? StockAccentChannel : 0) | (localCavity is null ? 0 : StockMicroCavityChannel) |
                    (packedCavity ? CreatorPackedCavityChannel : 0);
                if (maps != 0 || faceDeltas != 0 || localNormal is not null || stockAccents || localCavity is not null)
                {
                    var tile = Tile(kind);
                    if (tile is null)
                    {
                        string region = kind == PartKind.Head ? "面部" : "身体";
                        throw new InvalidOperationException($"{region} DNA 的 UV 布局缺失或超出单张贴图的范围。");
                    }
                    float tiling = localNormal is null ? 0 : kind == PartKind.Head ? localNormal.HeadTiling : localNormal.BodyTiling;
                    look[27] = new(tile.Value, tiling, localNormal?.NormalStrength ?? 0);
                }
                materialMask |= (maps & 7) << (kind == PartKind.Head ? 0 : 3);
                if ((maps & CavityChannel) != 0)
                    materialMask |= 1 << (FirstCavitySlot + (kind == PartKind.Head ? 0 : 1));
                if (localNormal is not null)
                    materialMask |= 1 << SkinMicroNormalSlot;
                if (stockAccents)
                    materialMask |= (1 << SkinAccentMaskSlotOne) | (1 << SkinAccentMaskSlotTwo);
                if (localCavity is not null)
                {
                    look[24].W = kind == PartKind.Head ? localCavity.HeadTiling : localCavity.BodyTiling;
                    materialMask |= 1 << SkinMicroCavitySlot;
                }
                materialMask |= (faceDeltas << FaceExpressionPreview.FirstDeltaSlot) | FaceExpressionPreview.MaskSlots(faceDeltas);
            }
            else if (kind is PartKind.LeftEye or PartKind.RightEye)
            {
                var eye = kind == PartKind.LeftEye ? appearance.LeftEye : appearance.RightEye;
                WriteEye(look, eye ?? EyeAppearance.Default, appearance.Skin?.ToneU ?? 1, texturedDefault: eye is null);
            }
            else if (kind == PartKind.Fiber)
            {
                if (fiberRoughness is not (>= 0 and <= 1))
                    throw new InvalidOperationException("毛发粗糙度超出预览范围。");
                look[0] = new(4, fiberRoughness.Value, 0, 0);
            }
            else if ((kind == PartKind.BrowCards ? brow?.Coverage : outfit?.Texture) is { } surfaceTexture)
            {
                int slot = outfits.FindIndex(texture => ReferenceEquals(texture, surfaceTexture));
                if (slot < 0)
                {
                    slot = outfits.Count;
                    if (slot >= NativeOutfitViewportRendering.MaximumTextureSlots)
                        throw new InvalidOperationException("原生 Outfit 的材质纹理超出视口范围。");
                    outfits.Add(surfaceTexture);
                }
                if (kind == PartKind.BrowCards)
                    look[0] = new(6, slot, fiberRoughness ?? .35f, 0);
                else if (outfit is not null)
                {
                    look[0] = new(5, slot, 0, 0);
                    look[1] = outfit.Tint;
                }
            }
            draws.Add(draw);
        }
    }

    private static int MapChannels(MaterialRegionMaps? maps) =>
        (maps?.BaseColor is null ? 0 : 1) | (maps?.Normal is null ? 0 : 2) | (maps?.Roughness is null ? 0 : 4) |
        (maps?.Cavity is null ? 0 : CavityChannel);

    private static PartKind Kind(MeshPart part)
    {
        if (part.CreatorBrow is not null)
            return PartKind.BrowCards;
        if (part.NativeOutfit is not null)
            return PartKind.NativeOutfit;
        if (part.FiberRoughness.HasValue)
            return PartKind.Fiber;
        if (!part.Material.Equals("DNA", StringComparison.OrdinalIgnoreCase))
            return PartKind.Legacy;
        if (part.Node.StartsWith("head_lod", StringComparison.OrdinalIgnoreCase)) return PartKind.Head;
        if (part.Node.StartsWith("body_lod", StringComparison.OrdinalIgnoreCase)) return PartKind.Body;
        if (part.Node.StartsWith("eyeleft_lod", StringComparison.OrdinalIgnoreCase)) return PartKind.LeftEye;
        if (part.Node.StartsWith("eyeright_lod", StringComparison.OrdinalIgnoreCase)) return PartKind.RightEye;
        return PartKind.Legacy;
    }

    private static Geometry GetGeometry(Scene scene, Part[] parts) => scene.RestPositions.Length == 0
        ? BuildGeometry(scene, parts) : Neutral.GetValue(scene.RestPositions, _ => BuildGeometry(scene, parts));

    // The embedded procedural mesh consumes vertex colors. Sample the same DNA skin regions
    // and UV tiles used for the textured viewport, leaving the source scene intact for undo and export.
    internal static Vector2? FaceMapTile(Scene scene) =>
        GetGeometry(scene, scene.Parts.Select(mesh => new Part(mesh, Kind(mesh))).ToArray()).HeadMapTile;

    internal static Vertex[] SkinPreviewVertices(Scene scene)
    {
        var skin = scene.Surface?.Skin;
        var maps = scene.MaterialMaps is { Enabled: true } active ? active : null;
        var makeup = scene.Surface?.Makeup?.VisibleLayers;
        if (makeup is { Foundation.Style: 0, Eyes.Style: 0, Blush.Style: 0, Lips.Style: 0 })
            makeup = null;
        if (skin is null && maps?.Face?.BaseColor is null && maps?.Body?.BaseColor is null && makeup is null)
            return scene.Vertices;
        var gain = MaterialSkinTone.PreviewGain(skin, maps);
        var reference = MaterialSkinTone.Reference(maps);
        var parts = scene.Parts.Select(mesh => new Part(mesh, Kind(mesh))).ToArray();
        var geometry = makeup is not null || maps is not null && scene.SurfaceUvs.Length > 0 ? GetGeometry(scene, parts) : null;
        var vertices = (Vertex[])scene.Vertices.Clone();
        var sampled = new bool[vertices.Length];
        foreach (var part in parts)
        {
            if (part.Kind is not (PartKind.Head or PartKind.Body))
                continue;
            bool face = part.Kind == PartKind.Head;
            var texture = (face ? maps?.Face : maps?.Body)?.BaseColor;
            var tile = face ? geometry?.HeadMapTile : geometry?.BodyMapTile;
            foreach (uint index in scene.Indices.AsSpan(part.Mesh.FirstIndex, part.Mesh.IndexCount))
            {
                if (sampled[index]) continue;
                sampled[index] = true;
                var vertex = vertices[index];
                var color = texture is not null && tile is { } origin && index < scene.SurfaceUvs.Length
                    ? MaterialSkinTone.SampleBaseColor(texture, scene.SurfaceUvs[index] - origin) : reference ?? vertex.Color;
                color *= gain;
                if (face && makeup is not null && geometry is not null)
                    color = PreviewMakeupColor(color, geometry.Attributes[index].Rest, geometry.Landmarks, makeup);
                vertices[index] = vertex with { Color = Vector3.Clamp(color, Vector3.Zero, Vector3.One) };
            }
        }
        return vertices;
    }

    private static Geometry BuildGeometry(Scene scene, Part[] parts)
    {
        var rest = scene.RestPositions;
        var data = new SurfaceVertex[rest.Length == 0 ? scene.Vertices.Length : rest.Length];
        Vector3 At(int vertex) => vertex < rest.Length ? rest[vertex] : scene.Vertices[vertex].Position;
        for (int i = 0; i < Math.Min(data.Length, scene.SurfaceUvs.Length); i++)
            data[i] = new(scene.SurfaceUvs[i], Vector3.Zero);

        var left = Range(parts, PartKind.LeftEye);
        var right = Range(parts, PartKind.RightEye);
        var head = Range(parts, PartKind.Head);
        var body = Range(parts, PartKind.Body);
        var leftEye = EyeFront(left);
        var rightEye = EyeFront(right);
        var landmarks = scene.SurfaceLandmarks.Length == 8 ? scene.SurfaceLandmarks : ApproximateLandmarks();
        var headOrigin = (landmarks[1] + landmarks[2]) / 2;
        float faceScale = Math.Max(.036f, Vector3.Distance(landmarks[1], landmarks[2]));
        Normalize(head, headOrigin, faceScale);
        Normalize(left, leftEye.Center, leftEye.Radius);
        Normalize(right, rightEye.Center, rightEye.Radius);

        Vector3 bodyRanges = Vector3.Zero;
        if (body.Last > body.First)
        {
            var box = Bounds(body);
            var middle = (box.Max + box.Min) / 2;
            var origin = new Vector3(middle.X, box.Min.Y, middle.Z);
            float height = Math.Max(.4f, box.Max.Y - box.Min.Y);
            Normalize(body, origin, height);
            float reach = Math.Max(.02f, (box.Max.X - middle.X) / height);
            float feetFront = -.1f;
            float handDepth = 0;
            int samples = 0;
            for (int i = body.First; i < body.Last; i++)
            {
                var p = data[i].Rest;
                if (p.Y < .07f)
                    feetFront = Math.Max(feetFront, p.Z);
                if (Math.Abs(p.X) > reach * .87f)
                {
                    handDepth += p.Z;
                    samples++;
                }
            }
            bodyRanges = new(reach, handDepth / Math.Max(1, samples), feetFront);
        }
        return new(data, landmarks.Select(p => (p - headOrigin) / faceScale).ToArray(), bodyRanges,
            MapTile(head), MapTile(body));

        Vector2? MapTile((int First, int Last) range)
        {
            if (range.First >= range.Last || range.Last > scene.SurfaceUvs.Length)
                return null;
            Vector2 low = scene.SurfaceUvs[range.First], high = low;
            for (int i = range.First; i < range.Last; i++)
            {
                var uv = scene.SurfaceUvs[i];
                if (!float.IsFinite(uv.X) || !float.IsFinite(uv.Y))
                    return null;
                low = Vector2.Min(low, uv);
                high = Vector2.Max(high, uv);
            }
            var extent = high - low;
            if (extent.X < .001f || extent.Y < .001f)
                return null;
            Vector2 middle = low + extent * .5f;
            Vector2 origin = new(MathF.Floor(middle.X), MathF.Floor(middle.Y));
            const float tolerance = .0001f;
            if (low.X < origin.X - tolerance || low.Y < origin.Y - tolerance ||
                high.X > origin.X + 1 + tolerance || high.Y > origin.Y + 1 + tolerance)
                return null;
            return origin;
        }

        (int First, int Last) Range(Part[] available, PartKind kind)
        {
            var part = available.FirstOrDefault(part => part.Kind == kind)?.Mesh;
            if (part is null || part.IndexCount == 0)
                return default;
            uint low = uint.MaxValue, high = 0;
            foreach (uint index in scene.Indices.AsSpan(part.FirstIndex, part.IndexCount))
            {
                low = Math.Min(low, index);
                high = Math.Max(high, index);
            }
            return high < data.Length ? ((int)low, (int)high + 1) : default;
        }

        (Vector3 Min, Vector3 Max) Bounds((int First, int Last) range)
        {
            if (range.First >= range.Last)
                return (Vector3.Zero, Vector3.Zero);
            Vector3 min = At(range.First), max = min;
            for (int i = range.First + 1; i < range.Last; i++)
            {
                min = Vector3.Min(min, At(i));
                max = Vector3.Max(max, At(i));
            }
            return (min, max);
        }

        (Vector3 Center, float Radius) EyeFront((int First, int Last) range)
        {
            var (min, max) = Bounds(range);
            var size = max - min;
            var center = (max + min) / 2;
            Vector2 front = Vector2.Zero;
            int count = 0;
            for (int i = range.First; i < range.Last; i++)
            {
                var p = At(i);
                if (p.Z <= center.Z + size.Z * .4f)
                    continue;
                front += new Vector2(p.X, p.Y);
                count++;
            }
            if (count != 0)
                center = new(front / count, center.Z);
            return (center, Math.Max(.004f, Math.Min(size.X, size.Y) * .5f));
        }

        Vector3[] ApproximateLandmarks()
        {
            var max = Bounds(head).Max;
            var leftCenter = leftEye.Center + Vector3.UnitZ * leftEye.Radius * .62f;
            var rightCenter = rightEye.Center + Vector3.UnitZ * rightEye.Radius * .62f;
            var mid = (leftCenter + rightCenter) / 2;
            float scale = Math.Max(.045f, Vector3.Distance(leftCenter, rightCenter));
            return
            [
                mid + new Vector3(0, .46f, -.11f) * scale,
                leftCenter, rightCenter, new(mid.X, mid.Y - .45f * scale, max.Z),
                mid + new Vector3(0, -1.00f, .04f) * scale,
                new(mid.X + (leftCenter.X - mid.X) * 1.49f, mid.Y - .47f * scale, mid.Z - .30f * scale),
                new(mid.X + (rightCenter.X - mid.X) * 1.49f, mid.Y - .47f * scale, mid.Z - .30f * scale),
                mid + new Vector3(0, -1.50f, -.14f) * scale
            ];
        }

        void Normalize((int First, int Last) range, Vector3 origin, float scale)
        {
            for (int i = range.First; i < range.Last; i++)
                data[i] = data[i] with { Rest = (At(i) - origin) / scale };
        }
    }

    private static void WriteSkin(Span<Vector4> look, SkinAppearance? skin, MakeupAppearance? makeup,
        Geometry geometry, bool face, bool hasBaseColor)
    {
        var selected = skin ?? SkinAppearance.Default;
        look[0] = new(face ? 1 : 2, selected.Roughness, face ? selected.FaceDetail : selected.BodyDetail, 0);
        look[1] = new(hasBaseColor ? selected.ToneMultiplier : selected.ToneColor, skin is null ? 0 : 1);
        if (!face)
        {
            look[2] = new(selected.PalmLightness, selected.PalmTint, selected.PalmCavityDarkness, 0);
            look[3] = new(selected.Fingernails.Color, selected.Fingernails.Amount);
            look[4] = new(selected.Toenails.Color, selected.Toenails.Amount);
            look[5] = new(selected.Fingernails.Roughness, selected.Fingernails.Metallic,
                selected.Toenails.Roughness, selected.Toenails.Metallic);
            look[11] = new(geometry.BodyRanges, 0);
            return;
        }

        var layers = makeup ?? MakeupAppearance.Default;
        var foundation = layers.Foundation;
        var eyes = layers.Eyes;
        var blush = layers.Blush;
        var lips = layers.Lips;
        look[2] = new(foundation.Color, foundation.Style == 0 ? 0 : foundation.Amount);
        look[3] = new(foundation.Roughness, foundation.Concealer, foundation.Style, 0);
        look[4] = new(eyes.Color, eyes.Amount);
        look[5] = new(eyes.Secondary, eyes.Style);
        look[6] = new(eyes.Roughness, eyes.Metallic, blush.Style, lips.Style);
        look[7] = new(blush.Color, blush.Amount);
        look[8] = new(lips.Color, lips.Amount);
        var freckles = selected.Freckles;
        look[9] = new(blush.Roughness, lips.Roughness, lips.Metallic, freckles.Style);
        look[10] = new(freckles.Density, freckles.Strength, freckles.Saturation, freckles.ToneShift);
        var accents = selected.Accents;
        look[11] = new(accents.Scalp, 0);
        look[12] = new(accents.Forehead, 0);
        look[13] = new(accents.Nose, 0);
        look[14] = new(accents.UnderEye, 0);
        look[15] = new(accents.Cheeks, 0);
        look[16] = new(accents.Lips, 0);
        look[17] = new(accents.Chin, 0);
        look[18] = new(accents.Ears, 0);
        for (int i = 0; i < geometry.Landmarks.Length; i++)
            look[19 + i] = new(geometry.Landmarks[i], 0);
    }

    private static void WriteEye(Span<Vector4> look, EyeAppearance eye, float skinTone, bool texturedDefault)
    {
        look[0] = new(3, eye.Pattern, eye.Rotation * MathF.PI / 180, eye.Structural ? 1 : 0);
        look[1] = new(eye.Primary, eye.Blend);
        look[2] = new(eye.Secondary, eye.BlendSoftness);
        look[3] = new(eye.Tint, eye.Saturation);
        look[4] = new(eye.RingColor, eye.RingSize);
        look[5] = new(eye.RingSoftness, eye.Shadow, eye.Dilation, eye.Feather);
        look[6] = new(eye.LimbusColor, Math.Clamp(eye.CorneaSize, .145f, .185f));
        var sclera = texturedDefault ? new(.53f, .50f, .48f) : eye.CustomScleraTint ? eye.ScleraTint :
            Vector3.Lerp(new(.77f, .71f, .68f), Vector3.One, skinTone);
        look[7] = new(sclera, eye.ScleraRotation * MathF.Tau);
        look[8] = new(eye.TransmissionColor, eye.TransmissionSpread);
        look[9] = new(eye.LimbusSoftness, eye.Vascularity, eye.VascularityCoverage, texturedDefault ? 1 : 0);
    }
}
