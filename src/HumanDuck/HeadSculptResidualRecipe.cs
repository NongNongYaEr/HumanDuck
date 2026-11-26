using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace HumanDuck;

internal sealed class HeadSculptResidualRecipe
{
    internal const int SizeLimit = 512 * 1024;
    private const int MaximumBatches = 8, SingleSamples = 36, PairedSamples = 24;
    private static readonly JsonSerializerOptions JsonOptions = new() { IncludeFields = true, MaxDepth = 16 };
    private readonly RecipeData data;

    private sealed record RecipeData(int Version, string FullSha256, string ResidualSha256, Batch[] Batches);
    private sealed record Batch(float AuthorValue, float LockBelow, AnchoredEdit[] Edits);
    private sealed record Anchor(int Vertex, int Raw, Vector3 Position);
    private sealed record Neighbor(int Vertex, int Raw, Vector3 Offset, bool Mirrored);
    private sealed record AnchoredEdit(HeadEditOperation Operation, Anchor Primary, Anchor? Mirror, Neighbor[] Neighbors);

    private HeadSculptResidualRecipe(RecipeData data) => this.data = data;

    internal static HeadSculptResidualRecipe? TryAppend(DnaDocument full, DnaDocument active, Scene activeNeutral,
        HeadEditOperation[] operations, int[] pins, int?[] mirrorPins, float lockBelow, CancellationToken token)
    {
        if (full.GlobalFitSculptRecipe is not null || full.GlobalFitResidual is not { IsValid: true, Value: 1 } residual ||
            active.GlobalFitResidual is not { IsValid: true } selected ||
            !ReferenceEquals(residual.Samples, selected.Samples) || operations.Length == 0 ||
            operations.Length != pins.Length || operations.Length != mirrorPins.Length ||
            !InRange(lockBelow, -10, 10) || activeNeutral.Vertices.Length != active.Metadata.VertexCount)
            return null;
        var previous = active.GlobalFitSculptRecipe;
        if (previous is not null)
            previous.ValidateReference(full, token);
        var batches = previous?.data.Batches ?? [];
        if (batches.Length >= MaximumBatches ||
            batches.Sum(batch => batch.Edits.Length) + operations.Length > HeadEditing.MaxOperations)
            return null;

        token.ThrowIfCancellationRequested();
        var skin = activeNeutral.Parts.SingleOrDefault(part => part.Node == "head_lod0_mesh");
        if (skin is null)
            return null;
        var unique = new Dictionary<int, int>();
        foreach (uint vertex in activeNeutral.Indices.AsSpan(skin.FirstIndex, skin.IndexCount))
        {
            if ((unique.Count & 511) == 0)
                token.ThrowIfCancellationRequested();
            if (active.TryGetHeadRawVertexIndex((int)vertex) is { } raw)
                unique.TryAdd(raw, (int)vertex);
        }
        var skinVertices = unique.OrderBy(item => item.Value).ToArray();
        var edits = new List<AnchoredEdit>();
        Scene prefix = activeNeutral;
        for (int i = 0; i < operations.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var operation = operations[i];
            if (!ValidOperation(operation) || active.TryGetHeadRawVertexIndex(pins[i]) is not { } raw)
                return null;
            var primary = new Anchor(pins[i], raw, prefix.Vertices[pins[i]].Position);
            if (!ValidAnchor(primary) || primary.Position.Y <= lockBelow + .005f ||
                Vector3.Distance(operation.Center, primary.Position) > MathF.Min(.015f, Smallest(operation.Radius) * .75f))
                return null;
            Anchor? mirror = null;
            if (operation.Symmetric == 1)
            {
                if (mirrorPins[i] is not { } pin || active.TryGetHeadRawVertexIndex(pin) is not { } opposite || opposite == raw)
                    return null;
                mirror = new(pin, opposite, prefix.Vertices[pin].Position);
                if (!ValidAnchor(mirror) || !ValidPair(operation, primary, mirror))
                    return null;
            }
            else if (mirrorPins[i].HasValue)
                return null;

            int count = mirror is null ? SingleSamples : PairedSamples;
            var neighbors = new List<Neighbor>(mirror is null ? count : count * 2);
            if (!Collect(operation.Center, mirrored: false) ||
                mirror is not null && !Collect(Reflect(operation.Center, operation.MirrorX), mirrored: true) ||
                !UsableNeighborhood(neighbors))
                return null;
            edits.Add(new(operation, primary, mirror, [.. neighbors]));
            if (i + 1 < operations.Length)
                prefix = HeadEditing.Preview(activeNeutral, operations.AsSpan(0, i + 1), lockBelow, token);

            bool Collect(Vector3 center, bool mirrored)
            {
                var candidates = skinVertices.Where(item =>
                {
                    float distance = ((prefix.Vertices[item.Value].Position - center) / operation.Radius).LengthSquared();
                    return distance is > .09f and < .72f;
                }).ToArray();
                if (candidates.Length < count)
                    return false;
                for (int j = 0; j < count; j++)
                {
                    var candidate = candidates[j * candidates.Length / count];
                    neighbors.Add(new(candidate.Value, candidate.Key, prefix.Vertices[candidate.Value].Position - center, mirrored));
                }
                return true;
            }
        }
        var identity = previous?.data ?? new(1, FitProject.HashFile(full.Source, token), Hash(residual.Samples), []);
        return new(identity with { Batches = [.. batches, new(selected.Value, lockBelow, [.. edits])] });
    }

    internal void ValidateReference(DnaDocument full, CancellationToken token)
    {
        if (full.GlobalFitSculptRecipe is not null || full.GlobalFitResidual is not { IsValid: true, Value: 1 } residual)
            throw InvalidRecipe();
        ValidateHashes(FitProject.HashFile(full.Source, token), Hash(residual.Samples));
    }

    internal void ValidateHashes(string fullSha256, string residualSha256)
    {
        if (!data.FullSha256.Equals(fullSha256, StringComparison.OrdinalIgnoreCase) ||
            !data.ResidualSha256.Equals(residualSha256, StringComparison.OrdinalIgnoreCase))
            throw InvalidRecipe();
    }

    internal byte[] Encode()
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(data, JsonOptions);
        return bytes.Length <= SizeLimit ? bytes : throw InvalidRecipe();
    }

    internal static HeadSculptResidualRecipe Decode(byte[] bytes)
    {
        if (bytes.Length is <= 0 or > SizeLimit)
            throw InvalidRecipe();
        RecipeData? parsed;
        try { parsed = JsonSerializer.Deserialize<RecipeData>(bytes, JsonOptions); }
        catch (JsonException error) { throw InvalidRecipe(error); }
        if (parsed is not { Version: 1, Batches.Length: > 0 and <= MaximumBatches } ||
            !IsHash(parsed.FullSha256) || !IsHash(parsed.ResidualSha256))
            throw InvalidRecipe();
        int total = 0;
        foreach (var batch in parsed.Batches)
        {
            if (batch is null || batch.Edits is not { Length: > 0 and <= HeadEditing.MaxOperations } ||
                !InRange(batch.AuthorValue, 0, 1) || !InRange(batch.LockBelow, -10, 10))
                throw InvalidRecipe();
            total += batch.Edits.Length;
            foreach (var edit in batch.Edits)
            {
                if (edit is null || !ValidOperation(edit.Operation) || !ValidAnchor(edit.Primary) ||
                    edit.Primary.Position.Y <= batch.LockBelow + .005f ||
                    Vector3.Distance(edit.Operation.Center, edit.Primary.Position) > MathF.Min(.015f, Smallest(edit.Operation.Radius) * .75f) ||
                    (edit.Mirror is not null) != (edit.Operation.Symmetric == 1) ||
                    edit.Mirror is { } pair && (!ValidAnchor(pair) || !ValidPair(edit.Operation, edit.Primary, pair)) ||
                    edit.Neighbors is null || !UsableNeighborhood(edit.Neighbors))
                    throw InvalidRecipe();
                int count = edit.Mirror is null ? SingleSamples : PairedSamples;
                if (edit.Neighbors.Length != (edit.Mirror is null ? count : count * 2) ||
                    edit.Neighbors.Count(neighbor => !neighbor.Mirrored) != count ||
                    edit.Neighbors.Select(neighbor => (neighbor.Raw, neighbor.Mirrored)).Distinct().Count() != edit.Neighbors.Length ||
                    edit.Neighbors.Any(neighbor => !((neighbor.Offset / edit.Operation.Radius).LengthSquared() is > .09f and < .72f)))
                    throw InvalidRecipe();
            }
        }
        return total <= HeadEditing.MaxOperations ? new(parsed) : throw InvalidRecipe();
    }

    internal DnaDocument Replay(DnaDocument pure, DnaDocument activeAppearance, string output, float value,
        CancellationToken token, IProgress<ImportProgress>? progress = null)
    {
        if (pure.GlobalFitSculptRecipe is not null || pure.GlobalFitResidual is not { IsValid: true } residual ||
            residual.Value != value || !data.ResidualSha256.Equals(Hash(residual.Samples), StringComparison.OrdinalIgnoreCase))
            throw InvalidRecipe();
        if (pure.IsInputPath(output) || activeAppearance.IsInputPath(output))
            throw new IOException("请选择新的 DNA 文件名，原始拟合与雕刻文件会保留。");
        if (new FileInfo(output) is { Exists: true, Length: > 0 })
            throw new IOException("请选择新的 DNA 临时文件。");

        DnaDocument? edited = null;
        try
        {
            foreach (var batch in data.Batches)
            {
                token.ThrowIfCancellationRequested();
                var input = edited ?? pure;
                var neutral = input.EvaluateNeutralWithoutWardrobe();
                var remapped = Remap(batch, input, neutral, token);
                string target = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(output))!, $".humanduck-sculpt-{Guid.NewGuid():N}.tmp");
                DnaDocument? next = null;
                try
                {
                    next = input.EditHead(target, remapped, batch.LockBelow, token, progress);
                    ValidatePreview(neutral, next, remapped, batch.LockBelow, token);
                    edited?.Dispose();
                    edited = next;
                    next = null;
                }
                finally
                {
                    next?.Dispose();
                    if (edited?.Source != target)
                        DnaDocument.DeleteScratch(target);
                }
            }

            ValidateLods(pure, edited!, token);
            edited!.Export(output, token);
            var result = activeAppearance.OpenEditedHead(output);
            result.GlobalFitResidual = residual;
            result.GlobalFitSculptRecipe = this;
            return result;
        }
        catch
        {
            DnaDocument.DeleteScratch(output);
            throw;
        }
        finally { edited?.Dispose(); }
    }

    private static HeadEditOperation[] Remap(Batch batch, DnaDocument input, Scene neutral, CancellationToken token)
    {
        var result = new HeadEditOperation[batch.Edits.Length];
        Scene prefix = neutral;
        for (int i = 0; i < result.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var edit = batch.Edits[i];
            var shift = At(edit.Primary.Vertex, edit.Primary.Raw) - edit.Primary.Position;
            var center = edit.Operation.Center + shift;
            float mirrorX = edit.Operation.MirrorX;
            if (edit.Mirror is { } mirror)
            {
                var mirroredShift = At(mirror.Vertex, mirror.Raw) - mirror.Position;
                if (Vector2.Distance(new(shift.Y, shift.Z), new(mirroredShift.Y, mirroredShift.Z)) >
                    MathF.Min(.00065f, Smallest(edit.Operation.Radius) * .05f))
                    throw new InvalidDataException("这一档残差无法保持两侧雕刻位置，请缩小调整幅度。");
                mirrorX += (shift.X + mirroredShift.X) * .5f;
            }
            var reflected = Reflect(center, mirrorX);
            var source = Vector3.Zero;
            var target = Vector3.Zero;
            foreach (var neighbor in edit.Neighbors)
            {
                var offset = At(neighbor.Vertex, neighbor.Raw) - (neighbor.Mirrored ? reflected : center);
                source += neighbor.Offset * neighbor.Offset;
                target += offset * offset;
            }
            var ratio = Vector3.SquareRoot(target / source);
            if (!InRange(ratio, .85f, 1.15f))
                throw new InvalidDataException("这一档残差超出了局部雕刻的邻域范围，请缩小调整幅度。");
            result[i] = edit.Operation with { Center = center, MirrorX = mirrorX, Radius = edit.Operation.Radius * ratio };
            if (!ValidOperation(result[i]))
                throw InvalidRecipe();
            if (i + 1 < result.Length)
                prefix = HeadEditing.Preview(neutral, result.AsSpan(0, i + 1), batch.LockBelow, token);
        }
        return result;

        Vector3 At(int vertex, int raw) => input.TryGetHeadRawVertexIndex(vertex) == raw
            ? prefix.Vertices[vertex].Position : throw InvalidRecipe();
    }

    private static void ValidatePreview(Scene neutral, DnaDocument edited, HeadEditOperation[] operations,
        float lockBelow, CancellationToken token)
    {
        var expected = HeadEditing.Preview(neutral, operations, lockBelow, token);
        var actual = edited.EvaluateNeutralWithoutWardrobe();
        if (actual.Vertices.Length != expected.Vertices.Length)
            throw InvalidRecipe();
        for (int i = 0; i < actual.Vertices.Length; i++)
            if (!InRange(Vector3.DistanceSquared(actual.Vertices[i].Position, expected.Vertices[i].Position), 0, .00002f * .00002f))
                throw InvalidRecipe();
    }

    private static void ValidateLods(DnaDocument pure, DnaDocument edited, CancellationToken token)
    {
        var before = pure.Metadata;
        var after = edited.Metadata;
        if (before.Generation != after.Generation || before.Version != after.Version ||
            before.LodCount != after.LodCount || before.JointCount != after.JointCount ||
            before.BlendShapeCount != after.BlendShapeCount || !before.Controls.SequenceEqual(after.Controls))
            throw InvalidRecipe();
        for (int lod = 0; lod < before.LodCount; lod++)
        {
            var a = pure.EvaluatePreviewLod(pure.NeutralControls(), lod, token);
            var b = edited.EvaluatePreviewLod(edited.NeutralControls(), lod, token);
            if (a.Vertices.Length != b.Vertices.Length || !a.Indices.AsSpan().SequenceEqual(b.Indices) || !a.Parts.SequenceEqual(b.Parts))
                throw InvalidRecipe();
            var skin = a.Parts.SingleOrDefault(part => part.Node == $"head_lod{lod}_mesh") ?? throw InvalidRecipe();
            for (int i = skin.FirstIndex; i < skin.FirstIndex + skin.IndexCount; i += 3)
            {
                if ((i & 1023) == 0)
                    token.ThrowIfCancellationRequested();
                var original = Triangle(a, i);
                float area = original.Length();
                if (area <= 1e-9f)
                    continue;
                var moved = Triangle(b, i);
                if (!(Vector3.Dot(original, moved) > 0) || !InRange(moved.Length(), area * .15f, area * 4))
                    throw new InvalidDataException("局部雕刻与这一档残差组合后，某级头部网格可能翻转或塌陷。");
            }
        }

        static Vector3 Triangle(Scene scene, int i)
        {
            var first = scene.Vertices[scene.Indices[i]].Position;
            return Vector3.Cross(scene.Vertices[scene.Indices[i + 1]].Position - first,
                scene.Vertices[scene.Indices[i + 2]].Position - first);
        }
    }

    private static bool ValidOperation(HeadEditOperation op) => InRange(op.Center, -10, 10) &&
        InRange(op.Radius, .002f, 1) && InRange(op.Translation.LengthSquared(), 0, .25f * .25f) &&
        InRange(op.Rotation.LengthSquared(), .98f, 1.02f) && InRange(op.Scale, .5f, 2) &&
        InRange(op.MirrorX, -10, 10) && op.Symmetric <= 1;
    private static bool ValidAnchor(Anchor? anchor) =>
        anchor is { Vertex: >= 0, Raw: >= 0 } && InRange(anchor.Position, -10, 10);
    private static bool ValidPair(HeadEditOperation op, Anchor primary, Anchor mirror) =>
        primary.Raw != mirror.Raw && (primary.Position.X - op.MirrorX) * (mirror.Position.X - op.MirrorX) < 0 &&
        Vector3.Distance(mirror.Position, Reflect(primary.Position, op.MirrorX)) < Smallest(op.Radius) * .45f;
    private static bool UsableNeighborhood(IEnumerable<Neighbor> neighbors)
    {
        var total = Vector3.Zero;
        foreach (var point in neighbors)
        {
            if (point is null || point.Vertex < 0 || point.Raw < 0 || !InRange(point.Offset, -1, 1))
                return false;
            total += point.Offset * point.Offset;
        }
        return Smallest(total) > 1e-10f;
    }
    private static Vector3 Reflect(Vector3 point, float mirror) => point with { X = 2 * mirror - point.X };
    private static float Smallest(Vector3 value) => Math.Min(value.X, Math.Min(value.Y, value.Z));
    private static bool InRange(Vector3 v, float minimum, float maximum) =>
        InRange(v.X, minimum, maximum) && InRange(v.Y, minimum, maximum) && InRange(v.Z, minimum, maximum);
    private static bool InRange(float value, float minimum, float maximum) =>
        float.IsFinite(value) && value >= minimum && value <= maximum;
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static InvalidDataException InvalidRecipe(Exception? error = null) =>
        new("局部雕刻配方与完整拟合参考或头部拓扑不匹配。", error);
}
