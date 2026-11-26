using System.Numerics;
using System.Text.Json;

namespace HumanDuck;

internal readonly record struct LiveCharacterInput(Scene Scene, bool DraftGeometry, WardrobeAppearance Wardrobe,
    MaterialOverrides? MaterialMaps);

internal sealed class UnrealLiveCharacter(Scene reference, bool nativeFacialGrooms, long previousRevision = 0,
    bool inheritUiAndSource = true)
{
    internal readonly record struct GeometryKey(LiveVertexLayout? Face, LiveVertexLayout? Body, Vertex[]? Draft,
        WardrobePiece? Top, WardrobePiece? Bottom, bool IncludeGarments = true);
    private readonly record struct AuthoredLashKey(LashStyle? Style, Vector3 Dye, float Roughness, float Melanin, float Redness);
    private readonly record struct Delta(LiveVertexIndex Index, Vector3 Offset, Vector3 ReferenceNormal, Vector3 Normal);

    private static readonly Matrix4x4 ToUnreal = new(
        -1, 0, 0, 0,
        0, 0, 1, 0,
        0, 1, 0, 0,
        0, 0, 0, 1);
    private readonly Queue<(long Revision, string Path)> editFiles = new();
    private readonly Queue<(long Revision, string Path)> shapeFiles = new();
    private readonly Queue<(long Revision, string Path)> wardrobeFiles = new();
    private readonly Queue<(long Revision, string Path)> textureFiles = new();
    private LiveCharacterInput? sent;
    private LiveVertexLayout? acceptedFace = reference.LiveFace, acceptedBody = reference.LiveBody;
    private WardrobePiece? referenceTop = reference.Wardrobe?.WornUnrealOutfit is null ? FindGarment(reference, WardrobeSlot.Top) : null;
    private WardrobePiece? referenceBottom = reference.Wardrobe?.WornUnrealOutfit is null ? FindGarment(reference, WardrobeSlot.Bottom) : null;
    private Scene? wardrobeReference;
    private WardrobeAppearance wardrobe = reference.Wardrobe ?? WardrobeAppearance.Empty;
    private AuthoredLashKey? authoredLashes = AuthoredLashes(reference.Wardrobe, reference.Appearance);
    private readonly MaterialTexture?[] initialTextures = ActiveTextures(reference.MaterialMaps);
    private MaterialTexture?[]? textures;
    private WardrobeSurface? bodySurface;
    private GarmentAnchor[]? topAnchors, bottomAnchors;
    private GeometryKey geometry = new(reference.LiveFace, reference.LiveBody, null, null, null);
    private long shapeRevision, wardrobeRevision, textureRevision;
    internal long Revision { get; private set; }
    internal long LastIssuedRevision { get; private set; } = previousRevision;
    internal long ShapeRevision => shapeRevision;

    internal bool NeedsUpdate(LiveCharacterInput input) => sent is not { } old ||
        !ReferenceEquals(old.Scene, input.Scene) || old.DraftGeometry != input.DraftGeometry ||
        old.Wardrobe != input.Wardrobe || old.MaterialMaps != input.MaterialMaps;

    internal void Publish(string output, LiveCharacterInput input, CancellationToken token)
    {
        var scene = input.Scene;
        long revision = LastIssuedRevision + 1;
        var nextAuthoredLashes = AuthoredLashes(input.Wardrobe, scene.Appearance);
        if (wardrobe != input.Wardrobe || authoredLashes != nextAuthoredLashes)
        {
            bool restore = input.Wardrobe == (reference.Wardrobe ?? WardrobeAppearance.Empty) &&
                nextAuthoredLashes == AuthoredLashes(reference.Wardrobe, reference.Appearance);
            string path = Path.Combine(output, $"live-wardrobe-{revision}.json");
            using (var file = File.Create(path))
                UnrealCharacterPackage.WriteLiveWardrobe(file, revision, scene, input.Wardrobe, restore, nativeFacialGrooms, token);
            wardrobeReference = restore || scene.LiveBody is not { Lod: 0 } ? reference : scene;
            referenceTop = input.Wardrobe.WornUnrealOutfit is null && input.Wardrobe.Top is not null
                ? FindGarment(wardrobeReference, WardrobeSlot.Top) : null;
            referenceBottom = input.Wardrobe.WornUnrealOutfit is null && input.Wardrobe.Bottom is not null
                ? FindGarment(wardrobeReference, WardrobeSlot.Bottom) : null;
            bodySurface = null;
            topAnchors = bottomAnchors = null;
            wardrobeFiles.Enqueue((revision, path));
            wardrobeRevision = revision;
            wardrobe = input.Wardrobe;
            authoredLashes = nextAuthoredLashes;
        }
        if (inheritUiAndSource)
            PublishTextures(output, revision, input.MaterialMaps, token);
        var face = scene.LiveFace is { Lod: 0 } ? scene.LiveFace : null;
        var body = scene.LiveBody is { Lod: 0 } ? scene.LiveBody : null;
        if (!input.DraftGeometry)
        {
            acceptedFace = face ?? acceptedFace;
            acceptedBody = body ?? acceptedBody;
        }
        var top = ChangedGarment(FindGarment(scene, WardrobeSlot.Top), referenceTop);
        var bottom = ChangedGarment(FindGarment(scene, WardrobeSlot.Bottom), referenceBottom);
        var next = new GeometryKey(face ?? acceptedFace, body ?? acceptedBody,
            input.DraftGeometry ? scene.Vertices : null, top, bottom);
        if (geometry != next)
        {
            string path = Path.Combine(output, $"live-shape-{revision}.bin");
            WriteShape(() => File.Create(path), revision, scene, next, input.DraftGeometry && face is not null,
                input.DraftGeometry && body is not null);
            shapeFiles.Enqueue((revision, path));
            shapeRevision = revision;
            geometry = next;
        }

        string edit = Path.Combine(output, $"live-edit-{revision}.json");
        JsonElement? look = inheritUiAndSource ? UnrealCharacterPackage.LiveAppearance(
            UnrealCharacterPackage.AuthoredLashAppearance(scene.Appearance,
                UnrealCharacterPackage.ApplyAuthoredLashVariant(input.Wardrobe.AuthoredGrooms, scene.Appearance)),
            scene.Surface, input.MaterialMaps) : null;
        using (var stream = File.Create(edit))
            JsonSerializer.Serialize(stream, new
            {
                schema_version = 1, revision, shape_revision = shapeRevision, wardrobe_revision = wardrobeRevision,
                texture_revision = textureRevision,
                appearance = look,
                pose = DescribeLivePose(scene, reference, input.DraftGeometry)
            });
        editFiles.Enqueue((revision, edit));
        sent = input;
        Revision = LastIssuedRevision = revision;
    }

    private static AuthoredLashKey? AuthoredLashes(WardrobeAppearance? wardrobe, MouthAppearance? mouth)
    {
        if (wardrobe?.AuthoredGrooms?.Eyelashes is null && mouth is not { HasExplicitLashes: true })
            return null;
        var appearance = mouth ?? MouthAppearance.Default;
        LashStyle? style = appearance.LashStyleOverride
            ? (appearance.LashesEnabled ? appearance.LashStyle : LashStyle.None) : null;
        return new(style, appearance.LashDyeColor, appearance.LashRoughness, appearance.LashMelanin, appearance.LashRedness);
    }

    internal readonly record struct ShapeCounts(int Face, int Body, int Top, int Bottom)
    {
        internal bool Deformed => Face != 0 || Body != 0 || Top != 0 || Bottom != 0;
    }

    internal bool SupportsEmbeddedShape(Scene scene) => MatchesLodZero(scene.LiveFace, reference.LiveFace) &&
        MatchesLodZero(scene.LiveBody, reference.LiveBody);

    private static bool MatchesLodZero(LiveVertexLayout? candidate, LiveVertexLayout? original) =>
        candidate is { Lod: 0 } && original is { Lod: 0 } && candidate.Indices.AsSpan().SequenceEqual(original.Indices);

    internal sealed class PreparedEmbeddedShape(GeometryKey next, long revision, ShapeCounts counts, string? path,
        ArraySegment<byte> buffer) : IDisposable
    {
        internal GeometryKey Geometry { get; } = next;
        internal long Revision { get; } = revision;
        internal ShapeCounts Counts { get; } = counts;
        internal string? Path { get; } = path;
        internal ArraySegment<byte> Buffer { get; } = buffer;

        public void Dispose() => DeletePreparedShape(Path);
    }

    // Preparing one scene at a time keeps the shared garment anchors and accepted shape history ordered.
    internal PreparedEmbeddedShape? PrepareEmbeddedShape(string? path, Scene scene, bool draft, ShapeCounts previous,
        bool includeGarments = true)
    {
        var top = includeGarments ? ChangedGarment(FindGarment(scene, WardrobeSlot.Top), referenceTop) : null;
        var bottom = includeGarments ? ChangedGarment(FindGarment(scene, WardrobeSlot.Bottom), referenceBottom) : null;
        var next = new GeometryKey(scene.LiveFace, scene.LiveBody, draft ? scene.Vertices : null, top, bottom, includeGarments);
        if (geometry == next || next.Draft is null && geometry.Draft is null &&
            ReferenceEquals(next.Face?.Rest, geometry.Face?.Rest) && ReferenceEquals(next.Body?.Rest, geometry.Body?.Rest) &&
            ReferenceEquals(next.Face?.EyeDetails, geometry.Face?.EyeDetails) &&
            ReferenceEquals(next.Face?.SalivaDetails, geometry.Face?.SalivaDetails) &&
            ReferenceEquals(next.Top, geometry.Top) && ReferenceEquals(next.Bottom, geometry.Bottom) &&
            next.IncludeGarments == geometry.IncludeGarments)
            return null;

        long revision = LastIssuedRevision + 1;
        using var buffer = path is null ? new MemoryStream() : null;
        try
        {
            Stream Destination() => buffer is not null ? buffer : File.Create(path!);
            var counts = WriteShape(Destination, revision, scene, next, draft, draft, fitMissingGarments: includeGarments,
                writeReset: previous.Deformed, leaveOpen: buffer is not null);
            ArraySegment<byte> bytes = default;
            if (buffer is not null)
                _ = buffer.TryGetBuffer(out bytes);
            return new(next, revision, counts, (counts.Deformed || previous.Deformed) ? path : null, bytes);
        }
        catch
        {
            DeletePreparedShape(path);
            throw;
        }
    }

    internal unsafe ShapeCounts ApplyEmbeddedShape(PreparedEmbeddedShape shape, EmbeddedLibrary engine)
    {
        if (shape.Buffer.Count != 0)
        {
            fixed (byte* bytes = shape.Buffer.AsSpan())
                EmbeddedLibrary.Check(engine.ApplyShapeBytes!(bytes, shape.Buffer.Count, shape.Revision), "HumanDuckEmbedded_ApplyShapeBytes");
        }
        else if (shape.Path is { } path)
            EmbeddedLibrary.Check(engine.ApplyShape!(path, shape.Revision), "HumanDuckEmbedded_ApplyShape");
        LastIssuedRevision = shape.Revision;
        geometry = shape.Geometry;
        return shape.Counts;
    }

    private static void DeletePreparedShape(string? path)
    {
        if (path is null)
            return;
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine(error);
        }
    }

    private ShapeCounts WriteShape(Func<Stream> destination, long revision, Scene scene, GeometryKey next, bool draftFace,
        bool draftBody, bool fitMissingGarments = false, bool writeReset = true, bool leaveOpen = false)
    {
        var faceDeltas = BuildDeltas(scene, next.Face, reference.LiveFace, draftFace);
        var bodyDeltas = BuildDeltas(scene, next.Body, reference.LiveBody, draftBody);
        var top = next.Top;
        var bottom = next.Bottom;
        if (fitMissingGarments)
        {
            // The embedded wardrobe selects its own assets. A new layer instance without a
            // changed body is still the same cooked rest shape and does not require LOD 0.
            top = bodyDeltas.Count == 0 ? null : top ?? referenceTop;
            bottom = bodyDeltas.Count == 0 ? null : bottom ?? referenceBottom;
        }
        // The deltas are in UE centimeters, with Z up. A vertical stretch should carry the cloth's
        // existing horizontal clearance rather than swinging it through the skin as its normals tilt.
        const float lateralToleranceCm = .0001f;
        bool vertical = fitMissingGarments && bodyDeltas.Count != 0 && bodyDeltas.All(delta =>
            MathF.Abs(delta.Offset.X) <= lateralToleranceCm && MathF.Abs(delta.Offset.Y) <= lateralToleranceCm);
        var topVertices = FitGarment(top, referenceTop, next.Body, scene, draftBody, ref topAnchors, fitMissingGarments, vertical);
        var bottomVertices = FitGarment(bottom, referenceBottom, next.Body, scene, draftBody, ref bottomAnchors, fitMissingGarments, vertical);
        var counts = new ShapeCounts(faceDeltas.Count, bodyDeltas.Count, topVertices.Length, bottomVertices.Length);
        if (!counts.Deformed && !writeReset)
            return counts;
        using var writer = new BinaryWriter(destination(), System.Text.Encoding.UTF8, leaveOpen);
        writer.Write(0x48534448u); // HDSH
        writer.Write(2u);
        writer.Write(revision);
        writer.Write((uint)faceDeltas.Count);
        writer.Write((uint)bodyDeltas.Count);
        writer.Write((uint)topVertices.Length);
        writer.Write((uint)bottomVertices.Length);
        Write(faceDeltas);
        Write(bodyDeltas);
        WriteGarment(topVertices);
        WriteGarment(bottomVertices);
        return counts;

        void Write(List<Delta> values)
        {
            foreach (var value in values)
            {
                writer.Write(value.Index.Mesh);
                writer.Write(value.Index.Position);
                WriteVector(writer, value.Offset);
                WriteVector(writer, value.ReferenceNormal);
                WriteVector(writer, value.Normal);
            }
        }

        void WriteGarment(Vertex[] vertices)
        {
            foreach (var vertex in vertices)
            {
                WriteVector(writer, Axis(vertex.Position) * 100);
                WriteVector(writer, Axis(vertex.Normal));
            }
        }
    }

    private void PublishTextures(string output, long revision, MaterialOverrides? maps, CancellationToken token)
    {
        if (sent is { } previous && previous.MaterialMaps == maps)
            return;
        var next = ActiveTextures(maps);
        var current = textures ?? initialTextures;
        if (next.Zip(current).All(pair => SameTexture(pair.First, pair.Second)))
            return;
        var slots = new Dictionary<string, object>();
        string directory = Directory.CreateDirectory(Path.Combine(output, $"live-textures-{revision}")).FullName;
        for (int i = 0; i < next.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            string name = MaterialOverrides.Slots[i].Name;
            if (SameTexture(next[i], initialTextures[i]))
                slots.Add(name, new { mode = "assembled" });
            else if (next[i] is not { } image)
                slots.Add(name, new { mode = "stock" });
            else
            {
                string file = name + (image.Format == MaterialTextureFormat.Png ? ".png" : ".jpg");
                File.WriteAllBytes(Path.Combine(directory, file), image.Encoded);
                slots.Add(name, new { mode = "image", file, width = image.Width, height = image.Height,
                    sha256 = image.Sha256, cavity_encoding = MaterialOverrides.Slots[i].Kind == MaterialTextureKind.Cavity
                        ? (int?)image.CavityEncoding : null });
            }
        }
        using (var manifest = File.Create(Path.Combine(directory, "manifest.json")))
            JsonSerializer.Serialize(manifest, new { schema_version = 1, revision, slots },
                new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        textureFiles.Enqueue((revision, directory));
        textures = next;
        textureRevision = revision;
    }

    private static MaterialTexture?[] ActiveTextures(MaterialOverrides? maps) => MaterialOverrides.Slots.Select(slot =>
        maps is not null && (slot.Region == MaterialTextureRegion.FaceExpression ? maps.ExpressionEnabled : maps.Enabled)
            ? maps.Get(slot.Region, slot.Kind) : null).ToArray();

    private static bool SameTexture(MaterialTexture? first, MaterialTexture? second) =>
        ReferenceEquals(first, second) || first is not null && second is not null &&
        first.Sha256 == second.Sha256 && first.CavityEncoding == second.CavityEncoding;

    private static WardrobePiece? FindGarment(Scene scene, WardrobeSlot slot) =>
        scene.WardrobeLayers.FirstOrDefault(layer => layer.Piece.Slot == slot)?.Piece;

    private static WardrobePiece? ChangedGarment(WardrobePiece? current, WardrobePiece? original) =>
        current is not null && original is not null && !ReferenceEquals(current, original) && current.Name == original.Name ? current : null;

    private readonly record struct GarmentAnchor(WardrobeSurface.Hit Triangle, Vector3 Normal);

    internal void PrepareEmbeddedGarmentAnchors()
    {
        var source = wardrobeReference ?? reference;
        if (source.LiveBody is not { Lod: 0 } body || referenceTop is null && referenceBottom is null)
            return;
        if (referenceTop is not null && topAnchors is null)
            topAnchors = BuildGarmentAnchors(source, body, referenceTop);
        if (referenceBottom is not null && bottomAnchors is null)
            bottomAnchors = BuildGarmentAnchors(source, body, referenceBottom);
    }

    private GarmentAnchor[] BuildGarmentAnchors(Scene source, LiveVertexLayout body, WardrobePiece garment)
    {
        var mesh = source.Parts.Single(part => part.Node == "body_lod0_mesh");
        var neutral = source.Vertices.ToArray();
        for (int i = 0; i < body.Rest.Length; i++)
            neutral[body.VertexStart + i] = new Vertex(body.Rest[i], body.Normals[i], default);
        var surface = bodySurface ??= new WardrobeSurface(source with { Vertices = neutral }, mesh, default);
        var anchors = new GarmentAnchor[garment.Vertices.Length];
        for (int i = 0; i < anchors.Length; i++)
        {
            var vertex = garment.Vertices[i];
            var hit = surface.Closest(vertex.Position);
            var normal = Interpolate(neutral[hit.A].Normal, neutral[hit.B].Normal, neutral[hit.C].Normal, hit.Barycentric);
            anchors[i] = new(hit, Unit(normal, vertex.Normal));
        }
        return anchors;
    }

    private Vertex[] FitGarment(WardrobePiece? current, WardrobePiece? original, LiveVertexLayout? body, Scene scene,
        bool draft, ref GarmentAnchor[]? anchors, bool carryOriginal = false, bool vertical = false)
    {
        if (current is null || original is null)
            return [];
        if ((!carryOriginal || !ReferenceEquals(current, original)) && current.Vertices.Length == original.Vertices.Length &&
            current.Indices.AsSpan().SequenceEqual(original.Indices))
            return current.Vertices;
        var sourceBody = wardrobeReference ?? reference;
        if (body is null || sourceBody.LiveBody is not { } originalBody ||
            !body.Indices.AsSpan().SequenceEqual(originalBody.Indices))
            return [];

        // A newly fitted garment can be cut along different body triangles. Keep the
        // assembled garment's topology and carry its vertices with the same skin surface.
        anchors ??= BuildGarmentAnchors(sourceBody, originalBody, original);

        var vertices = new Vertex[original.Vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            var source = original.Vertices[i];
            var (triangle, originalNormal) = anchors[i];
            Vertex a = BodyVertex(triangle.A), b = BodyVertex(triangle.B), c = BodyVertex(triangle.C);
            var position = Interpolate(a.Position, b.Position, c.Position, triangle.Barycentric);
            if (vertical)
            {
                vertices[i] = source with { Position = source.Position + Vector3.UnitY * (position.Y - triangle.Position.Y) };
                continue;
            }
            var normal = Unit(Interpolate(a.Normal, b.Normal, c.Normal, triangle.Barycentric), originalNormal);
            var dot = Vector3.Dot(originalNormal, normal);
            var rotation = dot > -.999f ? Quaternion.Normalize(new Quaternion(Vector3.Cross(originalNormal, normal), 1 + dot)) :
                Quaternion.Identity;
            vertices[i] = source with { Position = position + Vector3.Transform(source.Position - triangle.Position, rotation),
                Normal = Vector3.Transform(source.Normal, rotation) };
        }
        if (vertical)
            UpdateStretchedGarmentNormals(original, vertices);
        return vertices;

        Vertex BodyVertex(int index)
        {
            int local = index - originalBody.VertexStart;
            return draft ? scene.Vertices[body.VertexStart + local] : new Vertex(body.Rest[local], body.Normals[local], default);
        }
    }

    private static void UpdateStretchedGarmentNormals(WardrobePiece original, Vertex[] vertices)
    {
        // UV splits with the same authored position and normal share the accumulated change.
        // A split with a different authored normal stays a hard edge.
        var sums = new Dictionary<(Vector3 Position, Vector3 Normal), (Vector3 Before, Vector3 After)>();
        var source = original.Vertices;
        var indices = original.Indices;
        for (int i = 0; i < indices.Length; i += 3)
        {
            uint a = indices[i], b = indices[i + 1], c = indices[i + 2];
            var before = Vector3.Cross(source[b].Position - source[a].Position, source[c].Position - source[a].Position);
            var after = Vector3.Cross(vertices[b].Position - vertices[a].Position, vertices[c].Position - vertices[a].Position);
            Add(a, before, after);
            Add(b, before, after);
            Add(c, before, after);
        }
        for (int i = 0; i < vertices.Length; i++)
        {
            var vertex = source[i];
            if (!sums.TryGetValue((vertex.Position, vertex.Normal), out var sum) || sum.Before == sum.After)
                continue;
            var change = Unit(sum.After, vertex.Normal) - Unit(sum.Before, vertex.Normal);
            vertices[i] = vertices[i] with { Normal = Unit(vertex.Normal + change, vertex.Normal) };
        }

        void Add(uint index, Vector3 before, Vector3 after)
        {
            var vertex = source[index];
            var key = (vertex.Position, vertex.Normal);
            var sum = sums.GetValueOrDefault(key);
            sums[key] = (sum.Before + before, sum.After + after);
        }
    }

    private static Vector3 Interpolate(Vector3 a, Vector3 b, Vector3 c, Vector3 weights) => a * weights.X + b * weights.Y + c * weights.Z;
    private static Vector3 Unit(Vector3 value, Vector3 fallback) => value.LengthSquared() > 1e-10f ? Vector3.Normalize(value) : fallback;

    internal void Acknowledge(long edit, long shape)
    {
        RemoveOlder(editFiles, edit);
        RemoveOlder(shapeFiles, shape);
        RemoveSuperseded(wardrobeFiles, edit, directory: false);
        RemoveSuperseded(textureFiles, edit, directory: true);
    }

    internal void Retire()
    {
        RemoveOlder(editFiles, long.MaxValue);
        RemoveOlder(shapeFiles, long.MaxValue);
        RemoveOlder(wardrobeFiles, long.MaxValue);
        RemoveSuperseded(textureFiles, long.MaxValue, directory: true, keepLast: false);
    }

    private static void RemoveSuperseded(Queue<(long Revision, string Path)> files, long edit, bool directory, bool keepLast = true)
    {
        while (keepLast ? files.Count > 1 && files.ElementAt(1).Revision <= edit : files.Count > 0)
        {
            try
            {
                string path = files.Peek().Path;
                if (directory)
                {
                    foreach (string file in Directory.EnumerateFiles(path))
                        File.Delete(file);
                    Directory.Delete(path);
                }
                else
                    File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
            files.Dequeue();
        }
    }

    private static void RemoveOlder(Queue<(long Revision, string Path)> files, long revision)
    {
        while (files.TryPeek(out var file) && file.Revision < revision)
        {
            try { File.Delete(file.Path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }
            files.Dequeue();
        }
    }

    private static List<Delta> BuildDeltas(Scene scene, LiveVertexLayout? layout, LiveVertexLayout? baseline, bool draft)
    {
        var result = new List<Delta>();
        if (layout is null || baseline is null || !draft && ReferenceEquals(layout.Rest, baseline.Rest) &&
            ReferenceEquals(layout.Normals, baseline.Normals) && ReferenceEquals(layout.EyeDetails, baseline.EyeDetails) &&
            ReferenceEquals(layout.SalivaDetails, baseline.SalivaDetails) ||
            layout.Lod != 0 || baseline.Lod != 0 ||
            !layout.Indices.AsSpan().SequenceEqual(baseline.Indices))
            return result;
        var seen = new HashSet<LiveVertexIndex>();
        for (int i = 0; i < layout.Indices.Length; i++)
        {
            if (!seen.Add(layout.Indices[i]))
                continue;
            var position = draft ? scene.Vertices[layout.VertexStart + i].Position : layout.Rest[i];
            var normal = draft ? scene.Vertices[layout.VertexStart + i].Normal : layout.Normals[i];
            var offset = position - baseline.Rest[i];
            if (offset.LengthSquared() <= 1e-12f && Vector3.DistanceSquared(normal, baseline.Normals[i]) <= 1e-6f)
                continue;
            result.Add(new(layout.Indices[i], Axis(offset) * 100, Axis(baseline.Normals[i]), Axis(normal)));
        }
        if (!ReferenceEquals(layout.EyeDetails, baseline.EyeDetails) && layout.EyeDetails.Length == baseline.EyeDetails.Length)
            for (int i = 0; i < layout.EyeDetails.Length; i++)
            {
                var detail = layout.EyeDetails[i];
                var original = baseline.EyeDetails[i];
                AddDetail(detail.Index, original.Index, detail.Rest - original.Rest);
            }
        if (!ReferenceEquals(layout.SalivaDetails, baseline.SalivaDetails) && layout.SalivaDetails.Length == baseline.SalivaDetails.Length)
            for (int i = 0; i < layout.SalivaDetails.Length; i++)
            {
                var detail = layout.SalivaDetails[i];
                var original = baseline.SalivaDetails[i];
                AddDetail(detail.Index, original.Index, detail.Rest - original.Rest);
            }
        return result;

        void AddDetail(LiveVertexIndex index, LiveVertexIndex original, Vector3 offset)
        {
            if (index != original || offset.LengthSquared() <= 1e-12f || !seen.Add(index))
                return;
            // These surfaces keep the staged tangent basis when their rest positions move.
            var axis = Axis(Vector3.UnitY);
            result.Add(new(index, Axis(offset) * 100, axis, axis));
        }
    }

    internal static string DescribeLivePose(Scene scene) => JsonSerializer.Serialize(DescribeLivePose(scene, null, false));

    internal static string DescribeEmbeddedPose(Scene scene, Scene reference, bool bakedGeometry) =>
        JsonSerializer.Serialize(DescribeLivePose(scene, reference, bakedGeometry));

    internal static (string Neutral, string TurnOpen, string TurnAndBlink) ReadLibraryPreviewPoses(string packagePath, Func<string> scratch,
        CancellationToken token)
    {
        string path = Path.GetFullPath(packagePath);
        if (!Path.GetExtension(path).Equals(".hduckchar", StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out Guid id))
            throw new InvalidDataException("预览动作需要人物库中的 .hduckchar 文件。");

        var library = new CharacterLibrary(Path.GetDirectoryName(path)!);
        using var opened = library.Read(id, scratch, token, new Progress<ImportProgress>());
        var neutral = opened.NeutralLumenPreview ?? opened.Character.Evaluate(opened.Head, opened.Head.NeutralControls(), default).Preview;
        return (DescribeLivePose(neutral), Describe(FitCheckPose.Neutral), Describe(FitCheckPose.Blink));

        string Describe(FitCheckPose expression)
        {
            token.ThrowIfCancellationRequested();
            var pose = new FusionPreviewPose(expression, 22);
            return DescribeLivePose(opened.Character.Evaluate(opened.Head, pose.Controls(opened.Head), pose.Body).Preview);
        }
    }

    private static object DescribeLivePose(Scene scene, Scene? fallback, bool bakedGeometry) => new
    {
        face = DescribePose(scene.FaceRig ?? fallback?.FaceRig, scene.AnimatedFaceMaps, bakedGeometry),
        body = DescribePose(scene.BodyRig ?? fallback?.BodyRig, null, bakedGeometry)
    };

    private static object DescribePose(SceneRigPose? posed, AnimatedFaceMapFrame? maps, bool bakedGeometry)
    {
        var deltas = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
        if (posed?.SkinTransforms is { } transforms)
        {
            for (int i = 0; i < posed.Joints.Length; i++)
            {
                // DNA and Unreal may orient the local bone axes differently. Transfer the
                // component-space skinning delta and let Unreal keep its imported bind pose.
                var delta = bakedGeometry ? Matrix4x4.Identity : ToUnreal * transforms[i] * ToUnreal;
                delta.Translation *= 100;
                deltas.Add(posed.Joints[i].Name, [delta.M11, delta.M12, delta.M13, delta.M14,
                    delta.M21, delta.M22, delta.M23, delta.M24, delta.M31, delta.M32, delta.M33, delta.M34,
                    delta.M41, delta.M42, delta.M43, delta.M44]);
            }
        }
        return new { skin_deltas = deltas, animated_maps = Curves(maps?.Names, maps?.Values),
            morphs = bakedGeometry ? [] : Curves(maps?.BlendShapeNames, maps?.BlendShapeValues) };
    }

    private static Dictionary<string, float> Curves(string[]? names, float[]? values)
    {
        var result = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        if (names is null || values is null)
            return result;
        for (int i = 0; i < names.Length; i++)
            if (MathF.Abs(values[i]) >= .00001f)
                result[names[i]] = values[i];
        return result;
    }

    private static Vector3 Axis(Vector3 value) => NativeOutfitPreview.MetaHumanNormal(value);
    private static void WriteVector(BinaryWriter writer, Vector3 value)
    {
        writer.Write(value.X);
        writer.Write(value.Y);
        writer.Write(value.Z);
    }
}
