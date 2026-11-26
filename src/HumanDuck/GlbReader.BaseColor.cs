using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;

namespace HumanDuck;

internal sealed record GlbColorLayer(int First, int Count, MaterialTexture Image, int WrapS, int WrapT)
{
    internal Vector3 Sample(Vector2 uv)
    {
        // glTF has its origin at the top left. Wrap each tap for filtering across a repeat seam.
        float x = Coordinate(uv.X, WrapS) * Image.Width - .5f;
        float y = Coordinate(uv.Y, WrapT) * Image.Height - .5f;
        int left = (int)MathF.Floor(x), top = (int)MathF.Floor(y);
        Vector3 Pixel(int i, int j) => MaterialSkinTone.LinearPixel(Image, Index(i, Image.Width, WrapS), Index(j, Image.Height, WrapT));
        return Vector3.Lerp(Vector3.Lerp(Pixel(left, top), Pixel(left + 1, top), x - left),
            Vector3.Lerp(Pixel(left, top + 1), Pixel(left + 1, top + 1), x - left), y - top);
    }

    private static float Coordinate(float value, int wrap)
    {
        if (wrap == 33071) return Math.Clamp(value, 0, 1);
        if (wrap == 33648)
        {
            float cycle = value - 2 * MathF.Floor(value * .5f);
            return cycle <= 1 ? cycle : 2 - cycle;
        }
        return value - MathF.Floor(value);
    }

    private static int Index(int value, int size, int wrap) => wrap == 10497
        ? (value + size) % size : Math.Clamp(value, 0, size - 1);
}

internal sealed record GlbBaseColors(Vector2[] Uvs, GlbColorLayer[] Layers)
{
    internal static Scene Preview(Scene source, CancellationToken token)
    {
        if (source.GlbColors is not { } colors) return source;
        var vertices = (Vertex[])source.Vertices.Clone();
        foreach (var layer in colors.Layers)
            for (int i = layer.First; i < layer.First + layer.Count; i++)
            {
                if ((i & 2047) == 0) token.ThrowIfCancellationRequested();
                vertices[i] = vertices[i] with { Color = vertices[i].Color * layer.Sample(colors.Uvs[i]) };
            }
        return source with { Vertices = vertices, GlbColors = null };
    }
}

internal static partial class GlbReader
{
    private sealed partial class Decoder
    {
        private List<Vector2>? colorUvs;
        private List<GlbColorLayer>? layers;
        private readonly Dictionary<int, MaterialTexture> images = [];
        private long decodedSize;

        private void ReadColorLayer(JsonElement primitive, JsonElement attributes, int first, int count)
        {
            if (!primitive.TryGetProperty("material", out var id)) return;
            var material = Item(Get(root, "materials"), id.GetInt32());
            if (!material.TryGetProperty("pbrMetallicRoughness", out var pbr) ||
                !pbr.TryGetProperty("baseColorTexture", out var info)) return;
            try
            {
                var texture = Item(Get(root, "textures"), Int(info, "index", -1));
                var texCoord = Int(info, "texCoord");
                var scale = Vector2.One;
                var offset = Vector2.Zero;
                float rotation = 0;
                if (info.TryGetProperty("extensions", out var extensions) && extensions.TryGetProperty("KHR_texture_transform", out var transform))
                {
                    texCoord = Int(transform, "texCoord", texCoord);
                    Span<float> pair = stackalloc float[2];
                    if (transform.TryGetProperty("scale", out var s)) { Values(s, pair); scale = new(pair[0], pair[1]); }
                    if (transform.TryGetProperty("offset", out var o)) { Values(o, pair); offset = new(pair[0], pair[1]); }
                    if (transform.TryGetProperty("rotation", out var r)) rotation = r.GetSingle();
                }
                var coordinates = ReadAccessor(attributes.GetProperty($"TEXCOORD_{texCoord}"), "VEC2", 2, 5126, 5121, 5123);
                if (coordinates.Count != count || coordinates.Component != 5126 && !coordinates.Normalized)
                    throw Invalid("基础色 UV 数量或编码无效。");
                var uvTransform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateRotation(rotation) * Matrix3x2.CreateTranslation(offset);
                var sampler = texture.TryGetProperty("sampler", out var sam) ? Item(Get(root, "samplers"), sam.GetInt32()) : default;
                int Wrap(string key) => Has(sampler) ? Int(sampler, key, 10497) : 10497;
                var image = ReadColorImage(Int(texture, "source", -1));
                colorUvs ??= [];
                while (colorUvs.Count < first) colorUvs.Add(default);
                for (int i = 0; i < count; i++)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    int p = coordinates.Start + i * coordinates.Stride;
                    Vector2 uv = coordinates.Component switch
                    {
                        5121 => new Vector2(binary[p], binary[p + 1]) / 255,
                        5123 => new Vector2(UShort(p), UShort(p + 2)) / 65535,
                        _ => new(BinaryPrimitives.ReadSingleLittleEndian(binary.AsSpan(p)),
                            BinaryPrimitives.ReadSingleLittleEndian(binary.AsSpan(p + 4)))
                    };
                    uv = Vector2.Transform(uv, uvTransform);
                    if (!float.IsFinite(uv.LengthSquared())) throw Invalid("基础色 UV 含无效数值。");
                    colorUvs.Add(uv);
                }
                (layers ??= []).Add(new(first, count, image, Wrap("wrapS"), Wrap("wrapT")));
            }
            catch (Exception e) when (e is InvalidDataException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
            {
                warnings.Add("部分原头基础色未转移 · " + e.Message);
            }
        }

        private MaterialTexture ReadColorImage(int id)
        {
            if (images.TryGetValue(id, out var image)) return image;
            var item = Item(Get(root, "images"), id);
            if (!item.TryGetProperty("bufferView", out var index))
                throw Invalid("需要 GLB 内嵌的 PNG 或 JPEG 贴图。");
            var view = Item(Get(root, "bufferViews"), index.GetInt32());
            int start = Int(view, "byteOffset"), size = Int(view, "byteLength");
            if (Int(view, "buffer", -1) != 0 || start < 0 || size is < 16 or > MaterialTexture.FileLimit || (long)start + size > bufferLength)
                throw Invalid("基础色图像数据范围无效。");
            var bytes = binary.AsSpan(start, size);
            var (format, w, h) = MaterialTexture.ReadHeader(bytes);
            if (w is < 1 or > MaterialTexture.DimensionLimit || h is < 1 or > MaterialTexture.DimensionLimit ||
                decodedSize + 4L * w * h > MaterialOverrides.DecodedLimit)
                throw Invalid("源基础色图像超过贴图解码预算。");
            image = MaterialTexture.Decode($"source-{id}." + (format == MaterialTextureFormat.Jpeg ? "jpg" : "png"), bytes.ToArray(), token);
            decodedSize += image.Rgba.Length;
            images.Add(id, image);
            return image;
        }
    }
}
