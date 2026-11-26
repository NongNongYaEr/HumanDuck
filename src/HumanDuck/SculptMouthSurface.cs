namespace HumanDuck;

internal sealed record SculptMouthSurface(bool[] Vertices, bool[] Triangles, bool[] ExteriorTriangles,
    bool[] UpperLipTriangles, bool[] LowerLipTriangles, bool[] UpperLipVertices, bool[] LowerLipVertices)
{
    internal bool[] LipTriangles(SculptMouthRegion region) => region switch
    {
        SculptMouthRegion.UpperLip => UpperLipTriangles,
        SculptMouthRegion.WholeMouth => ExteriorTriangles,
        _ => LowerLipTriangles
    };
    internal bool[] LipVertices(SculptMouthRegion region) => region == SculptMouthRegion.UpperLip ? UpperLipVertices : LowerLipVertices;

    // The authored outer-lip and philtrum curves form a closed edge loop in MetaHuman head_lod0_mesh.
    // Source: UE 5.8 MetaHumanAnimator MeshFitting/Template/curves_config.json.
    internal static ReadOnlySpan<int> OuterRim =>
    [
        12104, 21062, 6163, 21063, 6155, 21059, 6151, 21057, 6094, 21039, 6096, 21058, 6099,
        21040, 6089, 21037, 6085, 21036, 6087, 21038, 6093, 21053, 6137, 21052, 6139, 21056,
        6133, 21051, 6135, 21054, 6142, 21055, 6111, 21043, 6109, 21044, 6114, 21046, 6119,
        21047, 6117, 21045, 6108, 21042, 6106, 21061, 6159, 21060, 6104, 21041, 6102, 21049,
        6127, 21048, 6125, 21050, 12071, 18037, 12067, 18035, 12065, 18036, 12044, 18028, 12042,
        18047, 12099, 18048, 12048, 18029, 12046, 18032, 12058, 18034, 12062, 18033, 12055, 18031,
        12053, 18030, 12051, 18042, 12086, 18041, 12074, 18038, 12076, 18043, 12078, 18039, 12080,
        18040, 12032, 18025, 12025, 18023, 12027, 18024, 12030, 18027, 12040, 18045, 12036, 18026,
        12038, 18044, 12091, 18046, 12097, 18050, 12106, 18049
    ];

    // At the sides the authored inner curves terminate inside the mouth. These
    // edge paths close each end inside the lip, tracing around the oral wall.
    private static ReadOnlySpan<int> LeftInnerTurn =>
    [
        6657, 3385, 6654, 3381, 6649, 6648, 6630, 21281, 6614, 21272, 6586, 21260, 6577,
        21256, 6268, 21105, 6266, 21109, 6276, 21121, 6306, 21130, 6325, 6341, 21139, 6342, 21144, 6352, 6354
    ];
    private static ReadOnlySpan<int> RightInnerTurn =>
    [
        12613, 314, 12612, 310, 12604, 12605, 12586, 18268, 12570, 18259, 12542, 18247, 12533,
        18243, 12214, 18092, 12216, 18096, 12225, 18108, 12255, 18117, 12274, 12291, 18126, 12290, 18131, 12301, 12303
    ];

    // These paths join each outer commissure to the corresponding inner turn.
    // They split the connected lip exterior into the upper and lower patches.
    private static ReadOnlySpan<int> LeftCommissure => [6135, 3111, 6235, 3169, 6262, 3183, 6264, 3185, 6268];
    private static ReadOnlySpan<int> RightCommissure => [12074, 40, 12180, 98, 12208, 112, 12212, 114, 12214];

    internal static int[] LipOuterCurve(SculptMouthRegion region)
    {
        // The lip arcs both run across the complete width between the commissures.
        const int left = 28, right = 84;
        var rim = OuterRim;
        return region == SculptMouthRegion.LowerLip ? rim[left..(right + 1)].ToArray() :
            [.. rim[right..], .. rim[..(left + 1)]];
    }

    internal static SculptMouthSurface? Build(DnaSculptBasis basis, CancellationToken token = default)
    {
        if (!SculptFaceProtection.Supports(basis))
            return null;

        var rim = OuterRim;
        var boundary = new HashSet<(int, int)>(rim.Length);
        for (int i = 0; i < rim.Length; i++)
            boundary.Add(Edge(rim[i], rim[(i + 1) % rim.Length]));
        var lipRim = SculptFaceProtection.LipRim;
        var innerBoundary = new HashSet<(int, int)>(lipRim.Length);
        AddInnerEdges(lipRim[..26]);
        AddInnerEdges(lipRim[27..52]);
        AddInnerEdges(lipRim[53..79]);
        AddInnerEdges(lipRim[79..]);
        innerBoundary.Add(Edge(2884, lipRim[27]));
        innerBoundary.Add(Edge(2904, lipRim[79]));
        AddInnerEdges(LeftInnerTurn);
        AddInnerEdges(RightInnerTurn);

        int triangleCount = basis.Triangles.Length / 3;
        var adjacencies = new int[basis.Triangles.Length];
        Array.Fill(adjacencies, -1);
        var firstByEdge = new Dictionary<(int, int), int>(basis.Triangles.Length / 2);
        int start = -1;
        for (int i = 0; i < triangleCount; i++)
        {
            token.ThrowIfCancellationRequested();
            int corner = i * 3;
            int a = basis.Triangles[corner], b = basis.Triangles[corner + 1], c = basis.Triangles[corner + 2];
            AddEdge(a, b, corner);
            AddEdge(b, c, corner + 1);
            AddEdge(c, a, corner + 2);
            if (start < 0 && (a == 2884 || b == 2884 || c == 2884))
                start = i;
        }

        if (start < 0)
            return null;
        var vertices = new bool[basis.Positions.Length];
        var triangles = Flood([start], null);
        // Flood the lip surface inward from its outer curve, stopping at the closed inner rim.
        var exteriorSeeds = new List<int>(boundary.Count);
        for (int i = 0; i < triangleCount; i++)
            if (triangles[i])
                for (int slot = i * 3; slot < i * 3 + 3; slot++)
                    if (boundary.Contains(EdgeAt(slot)))
                    {
                        exteriorSeeds.Add(i);
                        break;
                    }
        var exterior = Flood(exteriorSeeds, innerBoundary);
        AddInnerEdges(LeftCommissure);
        AddInnerEdges(RightCommissure);
        var upperSeeds = exteriorSeeds.Where(i => HasEdge(i, 12104, 21062)).ToArray();
        var upper = Flood(upperSeeds, innerBoundary);
        var lower = new bool[triangleCount];
        var upperVertices = new bool[vertices.Length];
        var lowerVertices = new bool[vertices.Length];
        for (int triangle = 0; triangle < triangleCount; triangle++)
        {
            lower[triangle] = exterior[triangle] && !upper[triangle];
            if (upper[triangle] || lower[triangle])
                foreach (int vertex in basis.Triangles.AsSpan(triangle * 3, 3))
                    (upper[triangle] ? upperVertices : lowerVertices)[vertex] = true;
        }
        return new(vertices, triangles, exterior, upper, lower, upperVertices, lowerVertices);

        bool[] Flood(IEnumerable<int> seeds, HashSet<(int, int)>? blocked)
        {
            var reached = new bool[triangleCount];
            var queue = new Queue<int>(seeds);
            foreach (int seed in queue)
                reached[seed] = true;
            while (queue.TryDequeue(out int triangle))
            {
                token.ThrowIfCancellationRequested();
                for (int slot = triangle * 3; slot < triangle * 3 + 3; slot++)
                {
                    if (blocked is null)
                        vertices[basis.Triangles[slot]] = true;
                    int adjacent = adjacencies[slot];
                    if (adjacent < 0 || reached[adjacent] || blocked?.Contains(EdgeAt(slot)) == true)
                        continue;
                    reached[adjacent] = true;
                    queue.Enqueue(adjacent);
                }
            }
            return reached;
        }

        (int, int) EdgeAt(int slot) => Edge(basis.Triangles[slot], basis.Triangles[slot % 3 == 2 ? slot - 2 : slot + 1]);

        bool HasEdge(int triangle, int a, int b)
        {
            var edge = Edge(a, b);
            int start = triangle * 3;
            return EdgeAt(start) == edge || EdgeAt(start + 1) == edge || EdgeAt(start + 2) == edge;
        }

        void AddInnerEdges(ReadOnlySpan<int> path)
        {
            for (int i = 1; i < path.Length; i++)
                innerBoundary.Add(Edge(path[i - 1], path[i]));
        }

        void AddEdge(int a, int b, int slot)
        {
            var edge = Edge(a, b);
            if (boundary.Contains(edge))
                return;
            if (firstByEdge.TryGetValue(edge, out int first))
            {
                adjacencies[first] = slot / 3;
                adjacencies[slot] = first / 3;
            }
            else
                firstByEdge.Add(edge, slot);
        }
    }

    private static (int, int) Edge(int a, int b) => a < b ? (a, b) : (b, a);
}
