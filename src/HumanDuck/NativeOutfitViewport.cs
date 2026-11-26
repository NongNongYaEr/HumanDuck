using System.Numerics;
using System.Security.Cryptography;

namespace HumanDuck;

internal sealed record NativeOutfitViewportTexture(int Width, int Height, bool Srgb, byte[] Rgba);
internal sealed record NativeOutfitViewportMaterial(NativeOutfitViewportTexture Texture, Vector4 Tint);
internal sealed record NativeOutfitViewportSection(int FirstIndex, int IndexCount, string Slot, string TintId, string Parameter,
    Vector4 DefaultTint, NativeOutfitViewportTexture Texture);
internal sealed record NativeOutfitVertexAttributes(int VertexStart, Vector2[] Uvs);
internal sealed record NativeOutfitViewportMesh(NativeOutfitPreviewCase Source, int[] OriginalVertices, Vector2[] EffectiveUvs,
    uint[] Indices, NativeOutfitViewportSection[] Sections, NativeOutfitPreviewBinding Binding, Vertex[] Rest);
internal sealed record NativeOutfitViewportRequest(PreparedNativeOutfitViewport Prepared, NativeOutfitViewportMesh Mesh, Vector4[] Tints);
internal sealed record NativeOutfitViewportLayer(NativeOutfitViewportRequest Request, Matrix4x4[]? BodyPalette);

internal sealed class PreparedNativeOutfitViewport
{
    private readonly DnaDocument body;
    private readonly NativeOutfitPreviewFitKey fit;
    private readonly Dictionary<NativeOutfitPreviewCaseId, NativeOutfitViewportMesh> meshes;

    private PreparedNativeOutfitViewport(DnaDocument body, NativeOutfitPreviewFitKey fit,
        Dictionary<NativeOutfitPreviewCaseId, NativeOutfitViewportMesh> meshes)
    {
        this.body = body;
        this.fit = fit;
        this.meshes = meshes;
    }

    internal static PreparedNativeOutfitViewport Prepare(DnaDocument head, DnaDocument body, UnrealOutfitAsset selection,
        NativeOutfitPreview manifest, CancellationToken token)
    {
        if (head.IsBody || !body.IsBody || NativeOutfitPreviewFitKey.For(selection) is not { } fit)
            throw new InvalidDataException("当前本地 Outfit 缓存需要头身绑定和同一件衣橱资产。");
        var target = body.ReadWardrobeSkeleton().Select(bone => new NativeOutfitPreviewTargetBone(bone.Name, bone.Parent, Matrix(bone.NeutralWorld))).ToArray();
        string headHash = FitProject.HashFile(head.Source, token), bodyHash = FitProject.HashFile(body.Source, token);
        var texturePool = new Dictionary<(int Width, int Height, bool Srgb, string Sha256), NativeOutfitViewportTexture>();
        var meshes = new Dictionary<NativeOutfitPreviewCaseId, NativeOutfitViewportMesh>();
        foreach (var item in manifest.Cases.Span)
        {
            if (item.Id == NativeOutfitPreviewCaseId.Color)
                continue;
            if (!item.Outfit.Equals(selection.Asset, StringComparison.OrdinalIgnoreCase) ||
                fit.SourceSize is { } size && item.SourceSize != size)
                throw new InvalidDataException("原生 Outfit 缓存的资产或尺码与当前选择不匹配。");
            meshes.Add(item.Id, Expand(item));
        }
        var prepared = new PreparedNativeOutfitViewport(body, fit, meshes);
        if (prepared.Select(selection) is null)
            throw new InvalidDataException("本地 Outfit 的公开线性颜色与缓存材质不匹配。");
        return prepared;

        NativeOutfitViewportMesh Expand(NativeOutfitPreviewCase item)
        {
            var original = new List<int>();
            var uvs = new List<Vector2>();
            var indices = new uint[item.Indices.Length];
            var sections = new List<NativeOutfitViewportSection>(item.Sections.Length);
            var expanded = new Dictionary<(int Vertex, int Channel), uint>();
            foreach (var section in item.Sections.Span)
            {
                token.ThrowIfCancellationRequested();
                if (section.TintLinear.W != 1)
                    throw new InvalidDataException("本地 Outfit 预览需要不透明材质。");
                var image = section.Texture;
                var key = (image.Width, image.Height, image.Srgb, Convert.ToHexString(SHA256.HashData(image.Rgba8.Span)));
                if (!texturePool.TryGetValue(key, out var texture))
                {
                    texture = new(image.Width, image.Height, image.Srgb, image.Rgba8.ToArray());
                    texturePool.Add(key, texture);
                }
                sections.Add(new(section.FirstIndex, section.IndexCount, section.CanonicalSlot, section.TintId, section.TintParameter,
                    section.TintLinear, texture));
                for (int i = section.FirstIndex; i < section.FirstIndex + section.IndexCount; i++)
                {
                    if ((i & 4095) == 0)
                        token.ThrowIfCancellationRequested();
                    int vertex = (int)item.Indices.Span[i];
                    if (!expanded.TryGetValue((vertex, section.UvChannel), out uint remapped))
                    {
                        remapped = (uint)original.Count;
                        expanded.Add((vertex, section.UvChannel), remapped);
                        original.Add(vertex);
                        uvs.Add(item.Uvs.Span[vertex * item.UvCount + section.UvChannel]);
                    }
                    indices[i] = remapped;
                }
            }
            if (texturePool.Count > NativeOutfitViewportRendering.MaximumTextureSlots)
                throw new InvalidDataException("当前原生 Outfit 使用的纹理数量超出视口范围。");
            var binding = NativeOutfitPreview.BindToMetaHumanBody(item, headHash, bodyHash, target, token: token);
            var rest = item.Vertices.ToArray().Select(vertex => new Vertex(NativeOutfitPreview.MetaHumanPosition(vertex.PositionCm),
                NativeOutfitPreview.MetaHumanNormal(vertex.Normal), Vector3.One)).ToArray();
            return new(item, original.ToArray(), uvs.ToArray(), indices, sections.ToArray(), binding, rest);
        }
    }

    internal NativeOutfitViewportRequest? Select(UnrealOutfitAsset? selection)
    {
        if (selection?.Palette is not { } palette || !fit.Matches(NativeOutfitPreviewFitKey.For(selection)) ||
            !meshes.TryGetValue(NativeOutfitPreviewArchive.CaseId(selection.Fitting?.ResizeUVs), out var mesh))
            return null;
        var tints = new Vector4[mesh.Sections.Length];
        for (int i = 0; i < mesh.Sections.Length; i++)
        {
            var section = mesh.Sections[i];
            var row = palette.Colors.FirstOrDefault(color => color.Id.Equals(section.TintId, StringComparison.OrdinalIgnoreCase) &&
                color.Slot.Equals(section.Slot, StringComparison.OrdinalIgnoreCase) &&
                color.Parameter.Equals(section.Parameter, StringComparison.OrdinalIgnoreCase));
            if (row is null || row.Default != section.DefaultTint || row.Override is { W: not 1 })
                return null;
            tints[i] = row.Override ?? section.DefaultTint;
        }
        return new(this, mesh, tints);
    }

    internal NativeOutfitViewportLayer? Attach(DnaDocument document, NativeOutfitViewportRequest request, Matrix4x4[]? palette)
    {
        return ReferenceEquals(document, body) && (palette is null || palette.Length == body.Metadata.JointCount)
            ? new(request, palette) : null;
    }

    internal bool IsForBody(DnaDocument? document) => ReferenceEquals(document, body);

    internal Vertex[] Pose(NativeOutfitViewportLayer layer)
    {
        var mesh = layer.Request.Mesh;
        var binding = mesh.Binding;
        var rest = mesh.Rest;
        var offsets = mesh.Source.SkinOffsets.Span;
        var weights = mesh.Source.SkinInfluences.Span;
        var target = binding.TargetBones.Span;
        var corrections = binding.RestCorrections.Span;
        var skin = new Matrix4x4[target.Length];
        for (int i = 0; i < skin.Length; i++)
            if (target[i] >= 0)
                skin[i] = layer.BodyPalette is { } palette ? corrections[i] * palette[target[i]] : corrections[i];
        var posed = new Vertex[rest.Length];
        for (int vertex = 0; vertex < posed.Length; vertex++)
        {
            var input = rest[vertex];
            Vector3 position = default, normal = default;
            int total = 0;
            for (int i = offsets[vertex]; i < offsets[vertex + 1]; i++)
            {
                var weight = weights[i];
                position += Vector3.Transform(input.Position, skin[weight.BoneIndex]) * weight.RawWeight;
                normal += Vector3.TransformNormal(input.Normal, skin[weight.BoneIndex]) * weight.RawWeight;
                total += weight.RawWeight;
            }
            posed[vertex] = new(position / total, normal.LengthSquared() > 1e-10f ? Vector3.Normalize(normal) : input.Normal, Vector3.One);
        }
        return posed;
    }

    private static Matrix4x4 Matrix(float[] m) => new(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7],
        m[8], m[9], m[10], m[11], m[12], m[13], m[14], m[15]);
}

internal static class NativeOutfitViewportRendering
{
    internal const int MaximumTextureSlots = 28;

    internal static Scene Apply(Scene scene)
    {
        if (scene.NativeOutfitLayer is not { } layer)
            return scene;
        var mesh = layer.Request.Mesh;
        var posed = layer.Request.Prepared.Pose(layer);
        int vertexStart = scene.Vertices.Length, indexStart = scene.Indices.Length;
        var vertices = new Vertex[checked(vertexStart + mesh.OriginalVertices.Length)];
        var indices = new uint[checked(indexStart + mesh.Indices.Length)];
        scene.Vertices.CopyTo(vertices, 0);
        scene.Indices.CopyTo(indices, 0);
        for (int i = 0; i < mesh.OriginalVertices.Length; i++)
            vertices[vertexStart + i] = posed[mesh.OriginalVertices[i]];
        for (int i = 0; i < mesh.Indices.Length; i++)
            indices[indexStart + i] = checked((uint)vertexStart + mesh.Indices[i]);
        var parts = mesh.Sections.Select((section, index) => new MeshPart(
            $"wardrobe_native_outfit_{index + 1}", section.Slot, indexStart + section.FirstIndex, section.IndexCount,
            NativeOutfit: new(section.Texture, layer.Request.Tints[index])));
        return scene with { Vertices = vertices, Indices = indices, Parts = [.. scene.Parts, .. parts],
            NativeOutfitLayer = null, NativeOutfitAttributes = new(vertexStart, mesh.EffectiveUvs) };
    }
}
