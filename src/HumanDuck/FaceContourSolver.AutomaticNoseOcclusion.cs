using System.Numerics;

namespace HumanDuck;

internal static partial class FaceContourSolver
{
    internal const string NoseOcclusionMessage = "源鼻区疑似遮挡，鼻部保留当前形状";
    private const float NoseLayerReadbackToleranceSquared = .00035f * .00035f;

    private readonly record struct NoseLayerPoint(Vector3 Position, Vector3 Normal, float Depth, int Ordinal);
    private readonly record struct NoseLayerHit(NoseLayerPoint Front, NoseLayerPoint Back);
    private readonly record struct NoseEdgeUse(int Face, int Opposite, bool Forward);
    private sealed record NoseCover(Vector3 Center, Vector3 View, NoseLayerHit[] Rays, HashSet<int> ExposedSkin);
    private static readonly (int X, int Y)[] NoseCoverNeighbors = [(-1, 0), (1, 0), (0, -1), (0, 1)];

    private static bool HasNoseSourceOcclusion(DnaDocument head, Scene source, CancellationToken token)
    {
        var topology = ReadTopology(head, head.EvaluateNeutralWithoutWardrobe(), null, token);
        return CreateNoseFrame(topology.Raw) is { } frame && NoseSourceTriangles(source, frame, token) is { } skin &&
            HasNoseSourceOcclusion(skin, frame, token);
    }

    private static bool HasNoseSourceOcclusion(Scene sourceSkin, NoseFrame frame, CancellationToken token)
    {
        var surface = new WardrobeSurface(sourceSkin, new("鼻区源", "", 0, sourceSkin.Indices.Length), token);
        var frontal = ReadNoseCovers(surface, sourceSkin.Vertices, frame, 0, token);
        if (frontal.Count == 0)
            return false;
        foreach (float yaw in new[] { -.35f, .35f })
        {
            var oblique = ReadNoseCovers(surface, sourceSkin.Vertices, frame, yaw, token);
            if (frontal.Any(front => oblique.Any(side => IsSameNoseCover(front, side))))
                return true;
        }
        return false;
    }

    private static bool IsSameNoseCover(NoseCover front, NoseCover side) =>
        Vector3.DistanceSquared(front.Center, side.Center) <= .008f * .008f;

    internal static int[]? FindNoseOcclusionTriangles(DnaDocument firstFit, Scene alignedFitInput, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        NoseFrame? candidateFrame;
        try
        {
            var topology = ReadTopology(firstFit, firstFit.EvaluateNeutralWithoutWardrobe(), null, token);
            candidateFrame = CreateNoseFrame(topology.Raw);
        }
        catch (InvalidDataException)
        {
            return null;
        }
        var sourceOrdinals = new List<int>();
        if (candidateFrame is not { } frame ||
            NoseSourceTriangles(alignedFitInput, frame, token, sourceOrdinals) is not { } skin)
            return null;

        var surface = new WardrobeSurface(skin, new("鼻区源", "", 0, skin.Indices.Length), token);
        var frontal = ReadNoseCovers(surface, skin.Vertices, frame, 0, token);
        if (frontal.Count is < 1 or > 2)
            return null;
        var oblique = new[] { -.35f, .35f }.Select(yaw => ReadNoseCovers(surface, skin.Vertices, frame, yaw, token)).ToArray();
        if (MatchNoseCover(frontal[0], oblique) is not { } first ||
            FindNoseCoverComponent(skin, surface, frame, first, token) is not { } covered)
            return null;

        if (frontal.Count == 2)
        {
            if (MatchNoseCover(frontal[1], oblique) is not { } second || first.Skip(1).Intersect(second.Skip(1)).Any() ||
                FindNoseCoverComponent(skin, surface, frame, second, token) is not { } secondCovered ||
                covered.Overlaps(secondCovered) || TouchesProtectedNoseSkin(first, secondCovered) || TouchesProtectedNoseSkin(second, covered))
                return null;

            covered.UnionWith(secondCovered);
            if (!ConfirmsCombinedNoseSkin(skin, first.Concat(second), covered, token))
                return null;
        }
        return covered.Select(index => sourceOrdinals[index]).Order().ToArray();
    }

    private static List<NoseCover>? MatchNoseCover(NoseCover front, List<NoseCover>[] oblique)
    {
        var covers = new List<NoseCover> { front };
        foreach (var view in oblique)
        {
            var matching = view.Where(side => IsSameNoseCover(front, side)).ToArray();
            if (matching.Length > 1)
                return null;
            if (matching.Length == 1)
                covers.Add(matching[0]);
        }
        return covers.Count >= 2 ? covers : null;
    }

    private static bool TouchesProtectedNoseSkin(IEnumerable<NoseCover> covers, HashSet<int> removed) =>
        covers.Any(view => view.ExposedSkin.Overlaps(removed) || view.Rays.Any(ray => removed.Contains(ray.Back.Ordinal)));

    private static bool ConfirmsCombinedNoseSkin(Scene skin, IEnumerable<NoseCover> covers, HashSet<int> removed, CancellationToken token)
    {
        int retainedCount = skin.Indices.Length - 3 * removed.Count;
        if (retainedCount < 27)
            return false;
        var retained = new uint[retainedCount];
        int write = 0;
        for (int read = 0; read < skin.Indices.Length; read += 3)
        {
            int face = read / 3;
            if ((face & 1023) == 0)
                token.ThrowIfCancellationRequested();
            if (!removed.Contains(face))
            {
                retained[write++] = skin.Indices[read];
                retained[write++] = skin.Indices[read + 1];
                retained[write++] = skin.Indices[read + 2];
            }
        }

        // Two individually safe removals can lose their shared backing surface when applied together.
        var after = new WardrobeSurface(skin with { Indices = retained }, new("鼻区源", "", 0, retainedCount), token);
        foreach (var cover in covers)
        {
            token.ThrowIfCancellationRequested();
            foreach (var ray in cover.Rays)
                if (after.Raycast(ray.Front.Position + cover.View * .001f, -cover.View, .032f, out var hit) <= 0 ||
                    Vector3.DistanceSquared(hit.Position, ray.Back.Position) > NoseLayerReadbackToleranceSquared)
                    return false;
        }
        return true;
    }

    private static HashSet<int>? FindNoseCoverComponent(Scene skin, WardrobeSurface surface, NoseFrame frame, List<NoseCover> covers,
        CancellationToken token)
    {
        var exposed = covers.SelectMany(cover => cover.ExposedSkin).ToHashSet();
        var protectedSkin = covers.SelectMany(cover => cover.Rays.Select(ray => ray.Back.Ordinal)).ToHashSet();
        protectedSkin.UnionWith(exposed);
        var front = covers.SelectMany(cover => cover.Rays.Select(ray => ray.Front.Ordinal)).ToHashSet();
        if (front.Overlaps(protectedSkin))
            return null;

        // An attached sheet has its own continuous surface. At a branched edge, keep it separate from the underlying skin.
        int faceCount = skin.Indices.Length / 3;
        var parent = Enumerable.Range(0, faceCount).ToArray();
        var edges = new Dictionary<(int, int), List<NoseEdgeUse>>();
        var weldedCorners = new int[skin.Indices.Length];
        var welded = new Dictionary<Vector3, int>();
        for (int face = 0; face < faceCount; face++)
        {
            if ((face & 1023) == 0)
                token.ThrowIfCancellationRequested();
            int i = 3 * face;
            int a = weldedCorners[i] = Weld(i), b = weldedCorners[i + 1] = Weld(i + 1), c = weldedCorners[i + 2] = Weld(i + 2);
            AddEdge(a, b, c, face);
            AddEdge(b, c, a, face);
            AddEdge(c, a, b, face);
        }
        foreach (var uses in edges.Values)
            if (uses.Count == 2)
                parent[Root(uses[1].Face)] = Root(uses[0].Face);
        var roots = front.Select(Root).Distinct().ToArray();
        if (roots.Length != 1)
            return null;
        int root = roots[0];
        var component = Enumerable.Range(0, faceCount).Where(face => Root(face) == root).ToHashSet();
        if (component.Overlaps(exposed))
            return null;

        // Preserve occasional folded attachments that also appear in the second layer.
        int ambiguous = component.Count(protectedSkin.Contains);
        if (ambiguous > 5 || ambiguous * 20 > component.Count)
            return null;
        component.ExceptWith(protectedSkin);

        var skinRoots = covers.SelectMany(cover => cover.ExposedSkin.GroupBy(Root).Where(group => group.Count() >= 3).Select(group => group.Key))
            .GroupBy(id => id).Where(group => group.Count() >= 2).Select(group => group.Key).ToArray();
        if (skinRoots.Length == 1)
        {
            int skinRoot = skinRoots[0];
            var frontVertices = front.SelectMany(Corners).ToHashSet();
            var backVertices = Enumerable.Range(0, faceCount).Where(face => Root(face) == skinRoot).SelectMany(Corners).ToHashSet();
            var extended = new HashSet<int>(component);
            // A proved attachment leaves both consistently wound skin faces along its base edge.
            foreach (var (edge, uses) in edges)
            {
                if (uses.Count < 3)
                    continue;
                var underlying = uses.Where(use => Root(use.Face) == skinRoot).ToArray();
                if (underlying.Length != 2 || underlying[0].Forward == underlying[1].Forward ||
                    Vector3.Dot(Normal(underlying[0].Face), Normal(underlying[1].Face)) < .85f)
                    continue;
                var attached = uses.Where(use => Root(use.Face) != skinRoot).ToArray();
                if (attached.All(use => !exposed.Contains(use.Face) && frontVertices.Contains(use.Opposite) &&
                    !backVertices.Contains(use.Opposite) && (TouchesCover(edge.Item1, use.Opposite) || TouchesCover(edge.Item2, use.Opposite))))
                    extended.UnionWith(attached.Select(use => use.Face));
            }
            if (extended.Count > component.Count && ProvesRemoval(extended, skinRoot))
                return extended;
        }
        return ProvesRemoval(component, null) ? component : null;

        bool TouchesCover(int a, int b) => edges[(Math.Min(a, b), Math.Max(a, b))].Any(use => component.Contains(use.Face));

        bool ProvesRemoval(HashSet<int> removed, int? skinRoot)
        {
            foreach (int face in removed)
                for (int corner = 0; corner < 3; corner++)
                {
                    Vector3 point = frame.Local(skin.Vertices[skin.Indices[3 * face + corner]].Position);
                    if (MathF.Abs(point.X) > frame.Width + .004f || point.Y < frame.LipHeight + .003f || point.Y > frame.Top + .001f)
                        return false;
                }

            var retained = new List<uint>(skin.Indices.Length - 3 * removed.Count);
            var retainedFaces = new List<int>(faceCount - removed.Count);
            for (int face = 0; face < faceCount; face++)
            {
                if ((face & 1023) == 0)
                    token.ThrowIfCancellationRequested();
                if (!removed.Contains(face))
                {
                    int i = 3 * face;
                    retained.Add(skin.Indices[i]);
                    retained.Add(skin.Indices[i + 1]);
                    retained.Add(skin.Indices[i + 2]);
                    retainedFaces.Add(face);
                }
            }
            if (retained.Count < 27)
                return false;
            var after = new WardrobeSurface(skin with { Indices = [.. retained] }, new("鼻区源", "", 0, retained.Count), token);
            foreach (var cover in covers)
            {
                token.ThrowIfCancellationRequested();
                foreach (var ray in cover.Rays)
                {
                    Vector3 expected = ray.Back.Position;
                    if (removed.Contains(ray.Back.Ordinal))
                    {
                        if (skinRoot is not { } retainedRoot || ReadDeeper(cover, ray, removed, retainedRoot) is not { } deeper)
                            return false;
                        expected = deeper;
                    }
                    if (after.Raycast(ray.Front.Position + cover.View * .001f, -cover.View, .032f, out var hit) <= 0 ||
                        Vector3.DistanceSquared(hit.Position, expected) > NoseLayerReadbackToleranceSquared ||
                        (removed.Contains(ray.Back.Ordinal) && Root(retainedFaces[hit.Ordinal]) != skinRoot))
                        return false;
                }
            }
            return true;
        }

        Vector3? ReadDeeper(NoseCover cover, NoseLayerHit ray, HashSet<int> removed, int retainedRoot)
        {
            // A fold can appear as the second hit. Require a deeper hit on the corroborated skin in the original surface.
            Vector3 point = ray.Back.Position;
            for (int i = 0; i < 4; i++)
            {
                point -= cover.View * .00035f;
                float remaining = .030f - Vector3.Dot(ray.Front.Position - point, cover.View);
                if (remaining <= 0 || surface.Raycast(point, -cover.View, remaining, out var hit) <= 0)
                    return null;
                if (!removed.Contains(hit.Ordinal))
                {
                    return Root(hit.Ordinal) == retainedRoot && covers.Count(view => view.Rays.Any(witness =>
                        !removed.Contains(witness.Back.Ordinal) && Root(witness.Back.Ordinal) == retainedRoot &&
                        Vector3.DistanceSquared(witness.Back.Position, hit.Position) <= .006f * .006f)) >= 2
                        ? hit.Position : null;
                }
                point = hit.Position;
            }
            return null;
        }

        IEnumerable<int> Corners(int face) => weldedCorners.Skip(3 * face).Take(3);

        Vector3 Normal(int face)
        {
            int i = 3 * face;
            var a = skin.Vertices[skin.Indices[i]].Position;
            var b = skin.Vertices[skin.Indices[i + 1]].Position;
            var c = skin.Vertices[skin.Indices[i + 2]].Position;
            return Vector3.Normalize(Vector3.Cross(b - a, c - a));
        }

        int Weld(int index)
        {
            var position = skin.Vertices[skin.Indices[index]].Position;
            if (!welded.TryGetValue(position, out int id))
                welded.Add(position, id = welded.Count);
            return id;
        }

        void AddEdge(int a, int b, int opposite, int face)
        {
            var key = (Math.Min(a, b), Math.Max(a, b));
            if (!edges.TryGetValue(key, out var uses))
                edges.Add(key, uses = []);
            uses.Add(new(face, opposite, a < b));
        }

        int Root(int face)
        {
            while (parent[face] != face)
            {
                parent[face] = parent[parent[face]];
                face = parent[face];
            }
            return face;
        }
    }

    private static List<NoseCover> ReadNoseCovers(WardrobeSurface surface, Vertex[] vertices, NoseFrame frame, float yaw,
        CancellationToken token)
    {
        const float step = .001f;
        float bottom = frame.Bottom + .0025f;
        int width = 2 * (int)(frame.Width * .86f / step) + 1;
        int height = (int)((frame.Top - .0015f - bottom) / step) + 1;
        var view = frame.Front * MathF.Cos(yaw) + frame.Side * MathF.Sin(yaw);
        var across = frame.Side * MathF.Cos(yaw) - frame.Front * MathF.Sin(yaw);
        var visible = new NoseLayerPoint?[height, width];
        var layered = new NoseLayerHit?[height, width];
        for (int row = 0; row < height; row++)
        {
            token.ThrowIfCancellationRequested();
            for (int column = 0; column < width; column++)
            {
                var start = frame.Origin + across * ((column - width / 2) * step) + frame.Up * (bottom + row * step) + view * .064f;
                if (surface.Raycast(start, -view, .114f, out var front) <= 0 || Point(front) is not { } first)
                    continue;
                visible[row, column] = first;
                if (Vector3.Dot(first.Normal, view) < .25f)
                    continue;

                // Separate coincident layout seams from a physical sheet over the skin.
                const float advance = .00055f;
                float distance = surface.Raycast(first.Position - view * advance, -view, .031f, out var back);
                float gap = distance + advance;
                if (distance > 0 && gap is >= .0025f and <= .028f && Point(back) is { } second && Vector3.Dot(second.Normal, view) >= .25f)
                    layered[row, column] = new(first, second);
            }
        }

        var covers = new List<NoseCover>();
        var labels = new int[height, width];
        int label = 0;
        for (int row = 0; row < height; row++)
            for (int column = 0; column < width; column++)
            {
                if (labels[row, column] != 0 || layered[row, column] is not { } first)
                    continue;
                label++;
                var component = new List<(int X, int Y, NoseLayerHit Hit)>();
                var pending = new Queue<(int X, int Y, NoseLayerHit Hit)>();
                pending.Enqueue((column, row, first));
                labels[row, column] = label;
                while (pending.TryDequeue(out var item))
                {
                    component.Add(item);
                    foreach (var (dx, dy) in NoseCoverNeighbors)
                    {
                        int x = item.X + dx, y = item.Y + dy;
                        if (!Contains(x, y) || labels[y, x] != 0 || layered[y, x] is not { } next ||
                            Vector3.Dot(item.Hit.Front.Normal, next.Front.Normal) < .88f)
                            continue;
                        float slope = (DepthStep(item.Hit.Front.Normal, dx, dy) + DepthStep(next.Front.Normal, dx, dy)) * .5f;
                        if (MathF.Abs(next.Front.Depth - item.Hit.Front.Depth - slope) > .00072f)
                            continue;
                        labels[y, x] = label;
                        pending.Enqueue((x, y, next));
                    }
                }

                if (component.Count < 40 || component.Max(item => item.X) - component.Min(item => item.X) < 6 ||
                    component.Max(item => item.Y) - component.Min(item => item.Y) < 6)
                    continue;

                // Require actual surrounding skin to reappear at the second layer across two edge directions.
                int horizontal = 0, vertical = 0;
                var exposed = new HashSet<int>();
                foreach (var item in component)
                    foreach (var (dx, dy) in NoseCoverNeighbors)
                    {
                        int x = item.X + dx, y = item.Y + dy;
                        if (!Contains(x, y) || labels[y, x] == label || visible[y, x] is not { } adjacent)
                            continue;
                        float expected = item.Hit.Back.Depth + DepthStep(item.Hit.Back.Normal, dx, dy);
                        if (item.Hit.Front.Depth - adjacent.Depth < .0023f || MathF.Abs(adjacent.Depth - expected) > .00165f ||
                            Vector3.Dot(item.Hit.Back.Normal, adjacent.Normal) < .73f)
                            continue;
                        if (dx != 0) horizontal++;
                        else vertical++;
                        exposed.Add(adjacent.Ordinal);
                    }
                if (horizontal < 5 || vertical < 5 || horizontal + vertical < 14)
                    continue;

                var center = component.Aggregate(Vector3.Zero, (sum, point) => sum + point.Hit.Front.Position) / component.Count;
                var normal = Vector3.Normalize(component.Aggregate(Vector3.Zero, (sum, point) => sum + point.Hit.Front.Normal));
                float planeRms = MathF.Sqrt(component.Average(item =>
                {
                    float distance = Vector3.Dot(item.Hit.Front.Position - center, normal);
                    return distance * distance;
                }));
                if (planeRms <= .00115f && component.Average(item => Vector3.Dot(normal, item.Hit.Front.Normal)) >= .88f)
                    covers.Add(new(center, view, component.Select(item => item.Hit).ToArray(), exposed));
            }
        return covers;

        bool Contains(int x, int y) => (uint)x < width && (uint)y < height;

        float DepthStep(Vector3 normal, int x, int y) => -step *
            (Vector3.Dot(normal, across) * x + Vector3.Dot(normal, frame.Up) * y) / MathF.Max(.15f, Vector3.Dot(normal, view));

        NoseLayerPoint? Point(WardrobeSurface.Hit hit)
        {
            var origin = vertices[hit.A].Position;
            var cross = Vector3.Cross(vertices[hit.B].Position - origin, vertices[hit.C].Position - origin);
            if (!(cross.LengthSquared() > 1e-19f))
                return null;
            var normal = Vector3.Normalize(cross);
            if (Vector3.Dot(normal, view) < 0)
                normal = -normal;
            return new(hit.Position, normal, Vector3.Dot(hit.Position - frame.Origin, view), hit.Ordinal);
        }
    }
}
