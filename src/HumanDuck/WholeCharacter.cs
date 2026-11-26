using System.Numerics;

namespace HumanDuck;

internal sealed class WholeCharacter(DnaDocument body, Scene neutral, string? template, float beforeMm, float afterMm) : IDisposable
{
    internal const float SeamToleranceMm = 0.3f;
    internal DnaDocument Body { get; } = body;
    internal Scene NeutralBody { get; } = neutral;
    internal string? Template { get; } = template;
    internal float BeforeMm { get; } = beforeMm;
    internal float AfterMm { get; } = afterMm;
    internal bool MatchedToImportedHead { get; init; }
    internal WholeFitReview? Review { get; set; }
    internal FusionOrigin? Fusion { get; set; }
    internal FusionBaseSnapshot? FusionBase { get; set; }
    private CollarBinding? collar;
    private readonly Dictionary<int, CollarBinding> previewCollars = [];
    private DnaDocument? previewCollarHead;

    internal static WholeCharacter Fit(DnaDocument head, string template, string scratch, CancellationToken token,
        IProgress<ImportProgress> progress)
    {
        token.ThrowIfCancellationRequested();
        progress.Report(new(10, "读取本地身体 DNA"));
        using var donor = DnaDocument.OpenBody(template);
        return FitSeam(head, donor, template, scratch, token, progress, [template, head.Source]);
    }

    internal static WholeCharacter FitSeam(DnaDocument head, DnaDocument donor, string? template, string scratch,
        CancellationToken token, IProgress<ImportProgress> progress, string[] protectedInputs)
    {
        var original = donor.Evaluate(donor.NeutralControls());
        var neutralHead = head.Evaluate(head.NeutralControls());
        progress.Report(new(28, "匹配头身领口边界"));
        var headRing = FindRing(neutralHead, "head_lod0_mesh", token);
        var seam = Pair(FindRing(original, "body_lod0_mesh", token), headRing, token);
        float before = MaximumGap(seam);
        if (before > 0.03f)
            throw new InvalidDataException($"头部和身体领口最大相差 {before * 1000:0.0} mm，请选择相容的身体 DNA。");
        donor.FitBodySeam(scratch, seam, token, progress);
        DnaDocument? fitted = null;
        try
        {
            progress.Report(new(93, "重读身体 DNA 并检查领口"));
            fitted = DnaDocument.OpenBody(scratch, ownsSource: true, protectedInputs: protectedInputs);
            var next = fitted.Evaluate(fitted.NeutralControls());
            if (fitted.Metadata.JointCount != donor.Metadata.JointCount || fitted.Metadata.LodCount != donor.Metadata.LodCount ||
                original.Vertices.Length != next.Vertices.Length || !original.Indices.AsSpan().SequenceEqual(next.Indices))
                throw new InvalidDataException("适配后的身体拓扑、LOD 或骨骼数量与模板不同。");
            float after = MaximumGap(Pair(FindRing(next, "body_lod0_mesh", token), headRing, token));
            if (after * 1000 > SeamToleranceMm)
                throw new InvalidDataException($"适配后领口仍有 {after * 1000:0.00} mm 的间隙。");
            token.ThrowIfCancellationRequested();
            return new(fitted, next, template is null ? null : Path.GetFullPath(template), before * 1000, after * 1000);
        }
        catch
        {
            fitted?.Dispose();
            throw;
        }
    }

    internal static (Vector3 Center, float Width) ImportCollar(Scene scene, bool body, CancellationToken token)
    {
        var ring = FindRing(scene, body ? "body_lod0_mesh" : "head_lod0_mesh", token);
        return (ring.Aggregate(Vector3.Zero, (sum, p) => sum + p.Position) / ring.Length,
            ring.Max(p => p.Position.X) - ring.Min(p => p.Position.X));
    }

    internal static WholeCharacter FromMatchedBody(DnaDocument head, DnaDocument body, Scene face,
        CancellationToken token, string? template = null, float before = 0)
    {
        var skin = body.Evaluate(body.NeutralControls());
        float gap = WholeCharacterFit.ValidateBodyOnlyDnaPair(head, body, face, skin, token);
        return new(body, skin, template, before, gap) { MatchedToImportedHead = true };
    }

    internal Scene Assemble(Scene head) => Assemble(head, Body.AttachBodyWardrobe(
        WithBodyAppearance(NeutralBody, head.Surface, head.MaterialMaps), head.Wardrobe, null, default, head.NativeOutfitRequest));

    internal Scene WithBodySurface(Scene body, SurfaceAppearance? surface) =>
        Body.WithSurface(body, surface?.Skin is null ? null : surface);

    internal Scene WithBodyAppearance(Scene body, SurfaceAppearance? surface, MaterialOverrides? maps) =>
        Body.WithMaterialMaps(WithBodySurface(body, surface), maps?.Body is { IsEmpty: false } ? maps : null);

    internal (Scene Face, Scene Preview) Evaluate(DnaDocument head, float[] controls, BodyPose pose, bool rawAnimation = false,
        Matrix4x4[]? bodyAnimation = null, LiveHeadTilt headTilt = default)
    {
        var (face, body) = EvaluateWardrobePose(head, controls, pose, head.WardrobeAppearance, default, rawAnimation, bodyAnimation, headTilt);
        return (face, Assemble(face, body));
    }

    internal int BodyLodForPreview(int headLod) => Math.Min(headLod / 2, Body.Metadata.LodCount - 1);

    internal Scene EvaluatePreviewLod(DnaDocument head, float[] controls, BodyPose pose, int lod,
        CancellationToken token = default, bool rawAnimation = false, Matrix4x4[]? bodyAnimation = null, LiveHeadTilt headTilt = default)
    {
        token.ThrowIfCancellationRequested();
        if (lod == 0)
            return Evaluate(head, controls, pose, rawAnimation, bodyAnimation, headTilt).Preview;

        int bodyLod = BodyLodForPreview(lod);
        var (face, body) = head.EvaluateCharacterPreviewLod(Body, controls, pose, lod, bodyLod, token, rawAnimation,
            bodyAnimation, headTilt);
        CollarBinding binding;
        lock (previewCollars)
        {
            if (!ReferenceEquals(previewCollarHead, head))
            {
                previewCollars.Clear();
                previewCollarHead = head;
            }
            if (!previewCollars.TryGetValue(lod, out binding!))
            {
                var neutralFace = head.EvaluatePreviewLod(head.NeutralControls(), lod, token);
                var neutralBody = Body.EvaluatePreviewLod(Body.NeutralControls(), bodyLod, token);
                binding = CollarBinding.Create(neutralBody, neutralFace, bodyLod, lod, 5, token);
                previewCollars.Add(lod, binding);
            }
        }
        body = binding.Apply(body, face) with
        {
            Surface = face.Surface?.Skin is null ? null : face.Surface,
            MaterialMaps = face.MaterialMaps?.Body is { IsEmpty: false } ? face.MaterialMaps : null
        };
        return Assemble(face, body);
    }

    internal (Scene Face, Scene Body) EvaluatePose(DnaDocument head, float[] controls, BodyPose pose)
        => EvaluateWardrobePose(head, controls, pose, head.WardrobeAppearance, default);

    internal (Scene Face, Scene Body) EvaluateWardrobePose(DnaDocument head, float[] controls, BodyPose pose,
        WardrobeAppearance? wardrobe, CancellationToken token, bool rawAnimation = false, Matrix4x4[]? bodyAnimation = null,
        LiveHeadTilt headTilt = default)
    {
        if (pose == default && bodyAnimation is null && headTilt == default)
        {
            var neutral = rawAnimation ? head.EvaluateRawAnimation(controls, wardrobe, token) : head.EvaluateWardrobe(controls, wardrobe, token);
            var bodyWithAppearance = WithBodyAppearance(NeutralBody, neutral.Surface, neutral.MaterialMaps);
            return (neutral, Body.AttachBodyWardrobe(bodyWithAppearance, wardrobe, null, token, neutral.NativeOutfitRequest));
        }

        collar ??= CollarBinding.Create(NeutralBody, head.Evaluate(head.NeutralControls()));
        var (face, body) = head.EvaluateCharacterWardrobe(Body, controls, pose, wardrobe, token, rawAnimation, bodyAnimation, headTilt);
        return (face, WithBodyAppearance(collar.Apply(body, face), face.Surface, face.MaterialMaps));
    }

    internal static Scene Assemble(Scene head, Scene body)
    {
        var vertices = new Vertex[head.Vertices.Length + body.Vertices.Length];
        var indices = new uint[head.Indices.Length + body.Indices.Length];
        head.Vertices.CopyTo(vertices, 0);
        body.Vertices.CopyTo(vertices, head.Vertices.Length);
        head.Indices.CopyTo(indices, 0);
        for (int i = 0; i < body.Indices.Length; i++)
            indices[head.Indices.Length + i] = (uint)head.Vertices.Length + body.Indices[i];
        MeshPart[] parts = [.. head.Parts,
            .. body.Parts.Select(part => part with { FirstIndex = part.FirstIndex + head.Indices.Length })];
        return new(vertices, indices, parts, Vector3.Min(head.Minimum, body.Minimum),
            Vector3.Max(head.Maximum, body.Maximum), [.. head.Warnings, .. body.Warnings])
        {
            DetailUvs = head.DetailUvs, Appearance = head.Appearance, Surface = head.Surface,
            MaterialMaps = head.MaterialMaps, AnimatedFaceMaps = head.AnimatedFaceMaps,
            FaceRig = head.FaceRig, BodyRig = body.BodyRig,
            LiveFace = head.LiveFace,
            LiveBody = body.LiveBody is { } layout ? layout with { VertexStart = head.Vertices.Length + layout.VertexStart } : null,
            SurfaceUvs = MergeSurface(head.SurfaceUvs, body.SurfaceUvs),
            RestPositions = MergeSurface(head.RestPositions, body.RestPositions),
            SurfaceLandmarks = head.SurfaceLandmarks, Wardrobe = head.Wardrobe,
            WardrobeLayers = [.. head.WardrobeLayers, .. body.WardrobeLayers], NativeOutfitLayer = body.NativeOutfitLayer,
            CreatorBrowCards = head.CreatorBrowCards
        };

        T[] MergeSurface<T>(T[] first, T[] second)
        {
            if (first.Length == 0)
                return [];
            var data = new T[vertices.Length];
            first.CopyTo(data, 0);
            second.CopyTo(data, head.Vertices.Length);
            return data;
        }
    }

    internal static float SeamGapMm(Scene body, Scene head, CancellationToken token, int bodyLod = 0, int headLod = 0) =>
        MaximumGap(Pair(FindRing(body, $"body_lod{bodyLod}_mesh", token), FindRing(head, $"head_lod{headLod}_mesh", token), token)) * 1000;

    internal static float BodyCollarBottom(Scene body, CancellationToken token) =>
        FindRing(body, "body_lod0_mesh", token).Min(point => point.Position.Y);

    internal static (Vector3 Center, float Top) HeadCollar(Scene head, CancellationToken token)
    {
        var ring = FindRing(head, "head_lod0_mesh", token);
        var center = Vector3.Zero;
        float top = float.NegativeInfinity;
        foreach (var point in ring)
        {
            center += point.Position;
            top = Math.Max(top, point.Position.Y);
        }
        return (center / ring.Length, top);
    }

    internal static (float Top, float CollarBottom) BodyEditBounds(Scene head, CancellationToken token)
    {
        const string mesh = "head_lod0_mesh";
        var ring = FindRing(head, mesh, token);
        var skin = head.Parts.Single(part => part.Node == mesh);
        float top = float.NegativeInfinity;
        for (int i = skin.FirstIndex; i < skin.FirstIndex + skin.IndexCount; i++)
            top = Math.Max(top, head.Vertices[head.Indices[i]].Position.Y);
        return (top, ring.Min(point => point.Position.Y));
    }

    internal static void ValidateSculptSeam(DnaDocument originalHeadDocument, DnaDocument originalBodyDocument,
        DnaDocument head, WholeCharacter character, Scene neutralFace, Scene body, bool collarMoved, CancellationToken token)
    {
        if (SeamGapMm(body, neutralFace, token) > SeamToleranceMm)
            throw new InvalidDataException("雕刻后头身接缝未对齐。请检查领口附近的修改。");
        if (collarMoved)
        {
            var bodyDocument = character.Body;
            for (int lod = 1; lod < head.Metadata.LodCount; lod++)
            {
                int bodyLod = character.BodyLodForPreview(lod);
                var headMesh = head.EvaluatePreviewLod(head.NeutralControls(), lod, token);
                var bodyMesh = bodyDocument.EvaluatePreviewLod(bodyDocument.NeutralControls(), bodyLod, token);
                float gap = SeamGapMm(bodyMesh, headMesh, token, bodyLod, lod);
                if (float.IsFinite(gap) && gap <= SeamToleranceMm)
                    continue;
                var originalHead = originalHeadDocument.EvaluatePreviewLod(originalHeadDocument.NeutralControls(), lod, token);
                var originalBody = originalBodyDocument.EvaluatePreviewLod(originalBodyDocument.NeutralControls(), bodyLod, token);
                float before = SeamGapMm(originalBody, originalHead, token, bodyLod, lod);
                if (!float.IsFinite(gap) || !float.IsFinite(before) || gap > before + .02f)
                    throw new InvalidDataException($"LOD {lod} 的头身接缝偏差从 {before:F3} 增至 {gap:F3} mm。雕刻稿可继续编辑或先保存。");
            }
        }
    }

    internal void InvalidateCollar()
    {
        collar = null;
        lock (previewCollars)
        {
            previewCollars.Clear();
            previewCollarHead = null;
        }
    }

    private static float MaximumGap(AnchorConstraint[] seam) =>
        seam.Max(pair => Vector3.Distance(pair.Before, pair.Target));

    private readonly record struct RingPoint(Vector3 Position, uint Index);

    private static AnchorConstraint[] Pair(RingPoint[] body, RingPoint[] head, CancellationToken token)
    {
        var matching = MatchRings(body, head, token);
        return body.Select((point, i) => new AnchorConstraint(point.Position, head[matching[i]].Position)).ToArray();
    }

    private static int[] MatchRings(RingPoint[] body, RingPoint[] head, CancellationToken token)
    {
        if (body.Length != head.Length)
            throw new InvalidDataException($"头身领口点数不同（头部 {head.Length}，身体 {body.Length}）。");
        int count = body.Length, bestShift = 0, bestDirection = 1;
        double bestScore = double.PositiveInfinity;
        foreach (int direction in new[] { 1, -1 })
            for (int shift = 0; shift < count; shift++)
            {
                token.ThrowIfCancellationRequested();
                double score = 0;
                for (int i = 0; i < count; i++)
                    score += Vector3.DistanceSquared(body[i].Position, head[(shift + direction * i + count) % count].Position);
                if (score < bestScore)
                    (bestScore, bestShift, bestDirection) = (score, shift, direction);
            }
        return Enumerable.Range(0, count).Select(i => (bestShift + bestDirection * i + count) % count).ToArray();
    }

    private static RingPoint[] FindRing(Scene scene, string mesh, CancellationToken token)
    {
        var part = scene.Parts.SingleOrDefault(part => part.Node == mesh) ??
            throw new InvalidDataException($"DNA 缺少 {mesh} 网格。");
        var positions = new List<RingPoint>();
        var welded = new Dictionary<Vector3, int>();
        var remap = new Dictionary<uint, int>();
        var edges = new Dictionary<(int, int), int>();
        for (int i = part.FirstIndex; i < part.FirstIndex + part.IndexCount; i += 3)
        {
            if ((i & 4095) == 0)
                token.ThrowIfCancellationRequested();
            int a = Weld(scene.Indices[i]), b = Weld(scene.Indices[i + 1]), c = Weld(scene.Indices[i + 2]);
            if (a == b || b == c || c == a)
                continue;
            AddEdge(a, b);
            AddEdge(b, c);
            AddEdge(c, a);
        }
        var neighbors = new Dictionary<int, List<int>>();
        foreach (var (edge, count) in edges)
            if (count == 1)
            {
                AddNeighbor(edge.Item1, edge.Item2);
                AddNeighbor(edge.Item2, edge.Item1);
            }
        if (neighbors.Count is < 8 or > 512 || neighbors.Values.Any(adjacent => adjacent.Count != 2))
            throw new InvalidDataException($"{mesh} 没有可识别的闭合领口边界。");

        var ring = new List<RingPoint>(neighbors.Count);
        int start = neighbors.Keys.First(), current = start, previous = -1;
        do
        {
            ring.Add(positions[current]);
            var adjacent = neighbors[current];
            (previous, current) = (current, adjacent[0] == previous ? adjacent[1] : adjacent[0]);
        } while (current != start && ring.Count < neighbors.Count);
        if (current != start || ring.Count != neighbors.Count)
            throw new InvalidDataException($"{mesh} 存在多个开放边界，无法确定领口。");
        return ring.ToArray();

        int Weld(uint index)
        {
            if (remap.TryGetValue(index, out int id))
                return id;
            var p = scene.Vertices[index].Position;
            var key = new Vector3(MathF.Round(p.X * 100000), MathF.Round(p.Y * 100000), MathF.Round(p.Z * 100000));
            if (!welded.TryGetValue(key, out id))
            {
                id = positions.Count;
                welded.Add(key, id);
                positions.Add(new(p, index));
            }
            remap.Add(index, id);
            return id;
        }

        void AddEdge(int a, int b)
        {
            var key = (Math.Min(a, b), Math.Max(a, b));
            edges[key] = edges.GetValueOrDefault(key) + 1;
        }

        void AddNeighbor(int a, int b)
        {
            if (!neighbors.TryGetValue(a, out var adjacent))
                neighbors.Add(a, adjacent = []);
            adjacent.Add(b);
        }
    }

    private readonly record struct CollarInfluence(int Vertex, int Edge, float Along, float Weight);

    private sealed class CollarBinding(uint[] bodyRing, uint[] faceRing, CollarInfluence[] influences)
    {
        internal static CollarBinding Create(Scene body, Scene face, int bodyLod = 0, int headLod = 0,
            float toleranceMm = SeamToleranceMm, CancellationToken token = default)
        {
            const float radius = .025f;
            var a = FindRing(body, $"body_lod{bodyLod}_mesh", token);
            var b = FindRing(face, $"head_lod{headLod}_mesh", token);
            int[] match = MatchRings(a, b, token);
            var minimum = new Vector3(float.PositiveInfinity);
            var maximum = new Vector3(float.NegativeInfinity);
            for (int i = 0; i < a.Length; i++)
            {
                if (Vector3.Distance(a[i].Position, b[match[i]].Position) * 1000 > toleranceMm)
                    throw new InvalidDataException("领口基准不匹配，请先完成头身装配。");
                minimum = Vector3.Min(minimum, a[i].Position);
                maximum = Vector3.Max(maximum, a[i].Position);
            }
            minimum -= new Vector3(radius);
            maximum += new Vector3(radius);
            var influences = new List<CollarInfluence>();
            for (int vertex = 0; vertex < body.Vertices.Length; vertex++)
            {
                var p = body.Vertices[vertex].Position;
                if (Vector3.Min(minimum, p) != minimum || Vector3.Max(maximum, p) != maximum)
                    continue;
                float best = radius * radius, along = 0;
                int edge = -1;
                for (int i = 0; i < a.Length; i++)
                {
                    var start = a[i].Position;
                    var direction = a[(i + 1) % a.Length].Position - start;
                    float t = Math.Clamp(Vector3.Dot(p - start, direction) / direction.LengthSquared(), 0, 1);
                    float distance = Vector3.DistanceSquared(p, start + direction * t);
                    if (distance < best)
                        (best, along, edge) = (distance, t, i);
                }
                if (edge >= 0)
                {
                    float fade = 1 - MathF.Sqrt(best) / radius;
                    influences.Add(new(vertex, edge, along, fade * fade * (3 - 2 * fade)));
                }
            }
            return new(a.Select(point => point.Index).ToArray(), match.Select(i => b[i].Index).ToArray(), influences.ToArray());
        }

        internal Scene Apply(Scene body, Scene face)
        {
            var offsets = new Vector3[bodyRing.Length];
            for (int i = 0; i < offsets.Length; i++)
            {
                offsets[i] = face.Vertices[faceRing[i]].Position - body.Vertices[bodyRing[i]].Position;
                if (offsets[i].LengthSquared() > .005f * .005f)
                    throw new InvalidDataException("当前姿势的头身领口偏移超过 5 mm，请减小肩部动作。");
            }
            var min = body.Minimum;
            var max = body.Maximum;
            // The native skinning result is owned by this frame. Keep the stored neutral mesh intact.
            foreach (var influence in influences)
            {
                var vertex = body.Vertices[influence.Vertex];
                int next = (influence.Edge + 1) % offsets.Length;
                var move = Vector3.Lerp(offsets[influence.Edge], offsets[next], influence.Along) * influence.Weight;
                var collarNormal = Vector3.Lerp(face.Vertices[faceRing[influence.Edge]].Normal,
                    face.Vertices[faceRing[next]].Normal, influence.Along);
                var normal = Vector3.Lerp(vertex.Normal, collarNormal, influence.Weight);
                var position = vertex.Position + move;
                body.Vertices[influence.Vertex] = vertex with { Position = position,
                    Normal = normal.LengthSquared() > 1e-10f ? Vector3.Normalize(normal) : vertex.Normal };
                min = Vector3.Min(min, position);
                max = Vector3.Max(max, position);
            }
            return body with { Minimum = min, Maximum = max };
        }
    }

    public void Dispose()
    {
        InvalidateCollar();
        Body.Dispose();
        if (Review is { } review)
        {
            review.DeleteSources();
            Review = null;
        }
    }
}
