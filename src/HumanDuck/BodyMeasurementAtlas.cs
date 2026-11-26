using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace HumanDuck;

internal enum BodyMeasurementOperator { Axis, IndexedLine, SampledLine, Circumference, Semantic }

internal readonly record struct BodyDnaTopology(int Vertices, int Polygons, ulong OrderedHash)
{
    internal const ulong HashOffset = 14695981039346656037;

    internal static ulong HashValue(ulong hash, uint value) => unchecked((hash ^ value) * 1099511628211);
}

internal readonly record struct BodyMeasurementInterval(float Minimum, float Maximum);

internal readonly record struct BodyMeasurementBounds(
    BodyMeasurementInterval Fixed,
    BodyMeasurementInterval ShortHeight,
    BodyMeasurementInterval TallHeight,
    bool ApplyUniformScale)
{
    internal BodyMeasurementInterval Evaluate(bool scaleByHeight, float ratio, float uniformScale)
    {
        float scale = ApplyUniformScale ? uniformScale : 1;
        if (!scaleByHeight)
            return new(Fixed.Minimum * scale, Fixed.Maximum * scale);
        return new(
            Interpolate(ShortHeight.Minimum * scale, TallHeight.Minimum * scale, ratio),
            Interpolate(ShortHeight.Maximum * scale, TallHeight.Maximum * scale, ratio));
    }

    private static float Interpolate(float a, float b, float t) => a + t * (b - a);
}

internal sealed record BodyMeasurementDefinition(
    string Name,
    BodyMeasurementOperator Operator,
    bool Editable,
    ReadOnlyMemory<int> Vertices,
    Vector3 Normal,
    BodyMeasurementBounds Bounds)
{
    internal bool IsGeometric => Operator != BodyMeasurementOperator.Semantic;
}

internal sealed partial class BodyMeasurementAtlas
{
    internal const string ModelSha256 = "A3E2041D6B3F283DE63A81A0473788213CDF1074090C51E88DD7BA56C33E4803";
    internal const int CombinedVertexCount = 54_412;
    private const int TriangleCount = 108_820;
    private const int EdgeCount = TriangleCount * 3;
    private const int SeamOverlap = 92;
    private const int MaxIndexBytes = 64 * 1024;
    private const int ContourCount = 30;
    private const int GeometricCount = 27;
    private const int SampleBudget = 16;

    private static readonly BodyDnaTopology BaseTopology = new(CombinedVertexCount, 54_410, 17785569438169083416);
    internal static readonly BodyDnaTopology HeadTopology = new(24_049, 24_002, 11501115153506418791);
    internal static readonly BodyDnaTopology BodyTopology = new(30_455, 30_408, 4138532313658064325);

    private readonly int[] triangles;
    private readonly int[] twins;
    private readonly int[] vertexEdges;
    private readonly int[] bodyMap;

    internal IReadOnlyList<BodyMeasurementDefinition> Contours { get; }

    private BodyMeasurementAtlas(int[] triangles, int[] twins, int[] vertexEdges, int[] bodyMap,
        BodyMeasurementDefinition[] contours)
    {
        this.triangles = triangles;
        this.twins = twins;
        this.vertexEdges = vertexEdges;
        this.bodyMap = bodyMap;
        Contours = Array.AsReadOnly(contours);
    }

    internal static BodyMeasurementAtlas Load(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        try
        {
            using var document = JsonDocument.Parse(ReadBounded(Path.Combine(folder, "index.json"), MaxIndexBytes),
                new JsonDocumentOptions { MaxDepth = 12 });
            JsonElement root = document.RootElement;
            RequireUniqueMembers(root);
            Require(root.GetProperty("schema").GetString() == "HumanDuck.BodyMeasurementAtlas" &&
                root.GetProperty("version").GetInt32() == 1, "Unsupported BodyMeasurementAtlas version.");
            JsonElement model = root.GetProperty("model");
            Require(model.GetProperty("filename").GetString() == "body_model.dna" &&
                model.GetProperty("version").GetString() == "0.5.0" &&
                model.GetProperty("sha256").GetString() == ModelSha256, "Unsupported BodyIdentity model.");

            ValidateGeometry(root.GetProperty("geometry"));
            JsonElement operands = root.GetProperty("operands");
            Require(operands.GetProperty("axis_up_component").GetInt32() == 1 &&
                operands.GetProperty("sampled_line_max_segment_budget").GetInt32() == SampleBudget &&
                operands.GetProperty("circumference_closes_loop").GetBoolean() &&
                operands.GetProperty("projected_contour_normal").GetString() == "fitted_area_weighted",
                "Unsupported BodyMeasurementAtlas operands.");
            BodyMeasurementDefinition[] contours = ReadContours(root.GetProperty("contours"));

            JsonElement buffers = root.GetProperty("buffers");
            Require(buffers.EnumerateObject().Count() == 4, "Unexpected atlas buffer count.");
            int[] triangles = ReadBuffer(folder, buffers, "triangle_vertices", "triangles.u32le", EdgeCount, true);
            int[] twins = ReadBuffer(folder, buffers, "half_edge_twins", "twins.i32le", EdgeCount, false);
            int[] vertexEdges = ReadBuffer(folder, buffers, "vertex_start_edges", "vertex-edges.i32le", CombinedVertexCount, false);
            int[] bodyMap = ReadBuffer(folder, buffers, "body_to_combined", "body-map.u32le", BodyTopology.Vertices, true);
            ValidateTopology(triangles, twins, vertexEdges, bodyMap);
            return new(triangles, twins, vertexEdges, bodyMap, contours);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        {
            throw new InvalidDataException("Malformed BodyMeasurementAtlas index or buffers.", error);
        }
    }

    private static void ValidateGeometry(JsonElement geometry)
    {
        JsonElement headMap = geometry.GetProperty("head_combined_map");
        Require(geometry.GetProperty("coordinate_space").GetString() == "DNA raw XYZ, Y up" &&
            geometry.GetProperty("units").GetString() == "cm" &&
            geometry.GetProperty("lod").GetInt32() == 0 &&
            geometry.GetProperty("mesh_index").GetInt32() == 0 &&
            geometry.GetProperty("combined_vertex_count").GetInt32() == CombinedVertexCount &&
            geometry.GetProperty("triangle_count").GetInt32() == TriangleCount &&
            headMap.GetProperty("start").GetInt32() == 0 && headMap.GetProperty("count").GetInt32() == HeadTopology.Vertices &&
            geometry.GetProperty("body_map_count").GetInt32() == BodyTopology.Vertices &&
            geometry.GetProperty("body_overwrites_head_overlap").GetBoolean() &&
            geometry.GetProperty("overlap_count").GetInt32() == SeamOverlap &&
            geometry.GetProperty("unmapped_vertex_count").GetInt32() == 0, "Unsupported atlas geometry.");
        JsonElement signatures = geometry.GetProperty("topology_signatures");
        ValidateSignature(signatures.GetProperty("base"), BaseTopology);
        ValidateSignature(signatures.GetProperty("face"), HeadTopology);
        ValidateSignature(signatures.GetProperty("body"), BodyTopology);
    }

    private static void ValidateSignature(JsonElement entry, BodyDnaTopology topology) =>
        Require(entry.GetProperty("vertices").GetInt32() == topology.Vertices &&
            entry.GetProperty("polygons").GetInt32() == topology.Polygons &&
            entry.GetProperty("ordered_fnv1a_u64").GetString() == topology.OrderedHash.ToString(CultureInfo.InvariantCulture),
            "Unexpected ordered DNA topology signature in atlas.");

    private static BodyMeasurementDefinition[] ReadContours(JsonElement source)
    {
        Require(source.GetArrayLength() == ContourCount, "Unexpected atlas contour count.");
        var result = new BodyMeasurementDefinition[ContourCount];
        ReadOnlySpan<string> expectedNames =
        [
            "Height", "Chest", "Bust Span", "Underbust", "Waist", "Rise", "Inseam", "Hip", "High Hip",
            "Neck Base", "Neck", "Thigh", "Knee", "Calf", "Front Interscye Length", "Upper Arm Length",
            "Lower Arm Length", "Bicep", "Elbow", "Wrist", "Neck to Waist", "Across Shoulder", "Shoulder Height",
            "Shoulder to Apex", "Neck Length", "Forearm", "Hand Circumference", "Fat", "Masculine/Feminine", "Muscularity"
        ];
        Span<int> counts = stackalloc int[5];
        int index = 0;
        foreach (JsonElement entry in source.EnumerateArray())
        {
            string? name = entry.GetProperty("name").GetString();
            if (name is null || name != expectedNames[index] ||
                entry.GetProperty("model_name").GetString() != (name == "Chest" ? "Bust" : name))
                throw new InvalidDataException("Unexpected atlas contour name or order.");
            BodyMeasurementOperator op = entry.GetProperty("operator").GetString() switch
            {
                "Axis" => BodyMeasurementOperator.Axis,
                "IndexedLine" => BodyMeasurementOperator.IndexedLine,
                "SampledLine" => BodyMeasurementOperator.SampledLine,
                "Circumference" => BodyMeasurementOperator.Circumference,
                "Semantic" => BodyMeasurementOperator.Semantic,
                _ => throw new InvalidDataException("Unknown atlas contour operator.")
            };
            counts[(int)op]++;
            bool editable = entry.GetProperty("editable").GetBoolean();
            bool geometric = op != BodyMeasurementOperator.Semantic;
            Require(editable == (name is not ("Shoulder Height" or "Rise")) &&
                entry.GetProperty("units").GetString() == (geometric ? "cm" : "unitless"),
                "Incompatible contour type.");
            int[] vertices = geometric ? ReadVertices(entry.GetProperty("vertex"), op) : [];
            Vector3 normal = op is BodyMeasurementOperator.SampledLine or BodyMeasurementOperator.Circumference
                ? ReadVector(entry.GetProperty("normal")) : Vector3.Zero;
            if (op == BodyMeasurementOperator.Circumference)
                Require(normal.LengthSquared() is > .99f and < 1.01f, "Invalid circumference plane normal.");
            if (!geometric)
                Require(!entry.TryGetProperty("vertex", out _) && entry.GetProperty("raw_state_control_count").GetInt32() == 429,
                    "Unsupported semantic state operand.");

            JsonElement range = entry.GetProperty("range");
            bool applyScale = range.GetProperty("apply_state_uniform_scale").GetBoolean();
            Require(applyScale == geometric, "Incompatible contour range scale.");
            Vector2 heightMin = ReadPair(range.GetProperty("height_min"));
            Vector2 heightMax = ReadPair(range.GetProperty("height_max"));
            var fixedRange = ReadInterval(FiniteSingle(range.GetProperty("fixed_min")), FiniteSingle(range.GetProperty("fixed_max")));
            var shortHeight = ReadInterval(heightMin.X, heightMax.X);
            var tallHeight = ReadInterval(heightMin.Y, heightMax.Y);
            result[index++] = new(name, op, editable, vertices, normal, new(fixedRange, shortHeight, tallHeight, applyScale));
        }

        ReadOnlySpan<int> expected = [2, 6, 5, 14, 3];
        Require(counts.SequenceEqual(expected) &&
            result.Any(row => row.Name == "Height" && row.Operator == BodyMeasurementOperator.Axis) &&
            result.Any(row => row.Name == "Shoulder Height" && row.Operator == BodyMeasurementOperator.Axis) &&
            result.Any(row => row.Name == "Rise" && row.Operator == BodyMeasurementOperator.IndexedLine),
            "Unexpected atlas contour set.");
        return result;
    }

    private static int[] ReadVertices(JsonElement element, BodyMeasurementOperator op)
    {
        int count = element.GetArrayLength();
        int maximum = op switch
        {
            BodyMeasurementOperator.Axis => 2,
            BodyMeasurementOperator.SampledLine => SampleBudget / 2 + 1,
            _ => 64
        };
        Require(count >= 2 && count <= maximum, "Invalid atlas contour operand count.");
        var result = new int[count];
        int index = 0;
        foreach (JsonElement operand in element.EnumerateArray())
        {
            int vertex = operand.GetInt32();
            Require((uint)vertex < CombinedVertexCount, "Atlas contour vertex is outside the combined mesh.");
            result[index++] = vertex;
        }
        return result;
    }

    private static BodyMeasurementInterval ReadInterval(float minimum, float maximum)
    {
        Require(minimum < maximum, "Invalid atlas contour range.");
        return new(minimum, maximum);
    }

    private static Vector2 ReadPair(JsonElement value)
    {
        Require(value.GetArrayLength() == 2, "Expected an atlas range pair.");
        return new(FiniteSingle(value[0]), FiniteSingle(value[1]));
    }

    private static Vector3 ReadVector(JsonElement value)
    {
        Require(value.GetArrayLength() == 3, "Expected a three-component atlas normal.");
        return new(FiniteSingle(value[0]), FiniteSingle(value[1]), FiniteSingle(value[2]));
    }

    private static float FiniteSingle(JsonElement value)
    {
        float result = value.GetSingle();
        Require(float.IsFinite(result), "Atlas float is not finite.");
        return result;
    }

    private static int[] ReadBuffer(string folder, JsonElement buffers, string key, string filename, int count, bool unsigned)
    {
        JsonElement entry = buffers.GetProperty(key);
        int length = count * sizeof(int);
        Require(entry.GetProperty("filename").GetString() == filename &&
            entry.GetProperty("type").GetString() == (unsigned ? "u32le" : "i32le") &&
            entry.GetProperty("count").GetInt32() == count && entry.GetProperty("bytes").GetInt32() == length,
            $"Unexpected atlas buffer descriptor for {key}.");
        byte[] bytes = ReadBounded(Path.Combine(folder, filename), length, exact: true);
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        Require(digest == entry.GetProperty("sha256").GetString(), $"Atlas buffer hash mismatch for {key}.");
        var result = new int[count];
        for (int i = 0; i < result.Length; i++)
            result[i] = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i * sizeof(int), sizeof(int)));
        return result;
    }

    private static byte[] ReadBounded(string path, int maximum, bool exact = false)
    {
        using var stream = File.OpenRead(path);
        long length = stream.Length;
        Require(length > 0 && length <= maximum && (!exact || length == maximum),
            $"Invalid atlas file size for {Path.GetFileName(path)}.");
        var data = new byte[(int)length];
        stream.ReadExactly(data);
        Require(stream.ReadByte() < 0, "Atlas file length changed during read.");
        return data;
    }

    private static void RequireUniqueMembers(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in value.EnumerateObject())
            {
                Require(names.Add(property.Name), $"Duplicate atlas JSON member {property.Name}.");
                RequireUniqueMembers(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in value.EnumerateArray())
                RequireUniqueMembers(item);
        }
    }

    private static void ValidateTopology(int[] triangles, int[] twins, int[] vertexEdges, int[] bodyMap)
    {
        for (int e = 0; e < triangles.Length; e++)
            Require((uint)triangles[e] < CombinedVertexCount && triangles[e] != triangles[Next(e)],
                "Invalid atlas triangle vertex index.");
        for (int e = 0; e < twins.Length; e++)
        {
            int twin = twins[e];
            Require(twin >= -1 && twin < twins.Length, "Atlas half-edge twin index is out of range.");
            Require(twin < 0 || (twins[twin] == e && triangles[twin] == triangles[Next(e)] &&
                triangles[Next(twin)] == triangles[e]), "Atlas half-edge twins disagree.");
        }
        for (int v = 0; v < vertexEdges.Length; v++)
        {
            int edge = vertexEdges[v];
            Require((uint)edge < (uint)triangles.Length && triangles[edge] == v, "Atlas vertex seed edge is invalid.");
        }

        var coveredByBody = new bool[CombinedVertexCount];
        int overlaps = 0;
        foreach (int vertex in bodyMap)
        {
            Require((uint)vertex < CombinedVertexCount && !coveredByBody[vertex], "Invalid or duplicate atlas body map vertex.");
            coveredByBody[vertex] = true;
            if (vertex < HeadTopology.Vertices)
                overlaps++;
        }
        Require(overlaps == SeamOverlap && !coveredByBody.AsSpan(HeadTopology.Vertices).Contains(false),
            "Atlas head and body mapping does not cover the expected vertices.");
    }

    private static int Next(int edge) => edge % 3 == 2 ? edge - 2 : edge + 1;
    private static int Previous(int edge) => edge % 3 == 0 ? edge + 2 : edge - 1;

    private static void Require(bool valid, string message)
    {
        if (!valid)
            throw new InvalidDataException(message);
    }
}

