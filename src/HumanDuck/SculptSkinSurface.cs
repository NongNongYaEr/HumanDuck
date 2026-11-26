using System.Numerics;

namespace HumanDuck;

internal sealed class SculptSkinSurface
{
    private readonly int headCount;
    private readonly int[] bodyToSkin, skinToBody;
    private readonly int firstBodyTriangle;
    internal SurfaceSculpt Tool { get; }

    internal static int[]? MatchSeam(DnaSculptBasis head, DnaSculptBasis body)
    {
        if (head.CollarVertices.Length == 0 || head.CollarVertices.Length != body.CollarVertices.Length)
            return null;
        float tolerance = WholeCharacter.SeamToleranceMm / 1000;
        var used = new HashSet<int>();
        var matches = new int[body.CollarVertices.Length];
        for (int i = 0; i < matches.Length; i++)
        {
            Vector3 point = body.Positions[body.CollarVertices[i]];
            int best = -1;
            float distance = tolerance * tolerance;
            foreach (int vertex in head.CollarVertices)
            {
                float candidate = Vector3.DistanceSquared(head.Positions[vertex], point);
                if (candidate < distance)
                    (best, distance) = (vertex, candidate);
            }
            if (best < 0 || !used.Add(best))
                return null;
            matches[i] = best;
        }
        return matches;
    }

    internal SculptSkinSurface(Scene neutral, int bodyRenderStart, DnaSculptBasis head, DnaSculptBasis body,
        SurfaceSculpt headTool, SurfaceSculpt bodyTool, int[] headSeam, CancellationToken token)
    {
        headCount = head.Positions.Length;
        firstBodyTriangle = head.Triangles.Length / 3;
        bodyToSkin = new int[body.Positions.Length];
        Array.Fill(bodyToSkin, -1);
        for (int i = 0; i < headSeam.Length; i++)
            bodyToSkin[body.CollarVertices[i]] = headSeam[i];

        var positions = new Vector3[headCount + body.Positions.Length - headSeam.Length];
        head.Positions.CopyTo(positions, 0);
        skinToBody = new int[positions.Length];
        Array.Fill(skinToBody, -1);
        int next = headCount;
        for (int i = 0; i < bodyToSkin.Length; i++)
        {
            if (bodyToSkin[i] < 0)
            {
                positions[next] = body.Positions[i];
                bodyToSkin[i] = next++;
            }
            skinToBody[bodyToSkin[i]] = i;
        }

        int[] triangles = [.. head.Triangles, .. body.Triangles.Select(raw => bodyToSkin[raw])];
        var renderMap = new int[neutral.Vertices.Length];
        Array.Fill(renderMap, -1);
        head.RenderToRaw.CopyTo(renderMap, 0);
        for (int i = 0; i < body.RenderToRaw.Length; i++)
            if (body.RenderToRaw[i] >= 0)
                renderMap[bodyRenderStart + i] = bodyToSkin[body.RenderToRaw[i]];

        var skin = new DnaSculptBasis(positions, triangles, renderMap, 0, []);
        if (head.PolygonEdges is { Count: > 0 } headEdges && body.PolygonEdges is { Count: > 0 } bodyEdges)
        {
            var edges = new HashSet<SculptMeshEdge>(headEdges);
            foreach (var edge in bodyEdges)
                edges.Add(SculptMeshEdge.Between(bodyToSkin[edge.First], bodyToSkin[edge.Second]));
            skin = skin with { PolygonEdges = edges };
        }
        Tool = new(neutral, skin, 0, token, protectBoundary: false, twoSidedHits: true);
        // A seam point belongs to both DNA meshes. The three tools share its position,
        // while the tool that made the edit owns the undo record.
        Tool.SharedVertexChanged = (vertex, offset, mask) =>
        {
            if (vertex < headCount)
                headTool.SetSharedVertex(vertex, offset, mask);
            int bodyVertex = skinToBody[vertex];
            if (bodyVertex >= 0)
                bodyTool.SetSharedVertex(bodyVertex, offset, mask);
        };
        headTool.SharedVertexChanged = (vertex, offset, mask) =>
        {
            Tool.SetSharedVertex(vertex, offset, mask);
            int bodyVertex = skinToBody[vertex];
            if (bodyVertex >= 0)
                bodyTool.SetSharedVertex(bodyVertex, offset, mask);
        };
        bodyTool.SharedVertexChanged = (vertex, offset, mask) =>
        {
            int skin = bodyToSkin[vertex];
            Tool.SetSharedVertex(skin, offset, mask);
            if (skin < headCount)
                headTool.SetSharedVertex(skin, offset, mask);
        };
    }

    internal bool IsBodyTriangle(int triangle) => triangle >= firstBodyTriangle;

    internal T[] Join<T>(T[] head, T[] body, bool checkSeam = false)
    {
        var result = new T[skinToBody.Length];
        head.CopyTo(result, 0);
        for (int i = 0; i < bodyToSkin.Length; i++)
        {
            int vertex = bodyToSkin[i];
            if (vertex >= headCount)
                result[vertex] = body[i];
            else if (checkSeam && !EqualityComparer<T>.Default.Equals(result[vertex], body[i]))
                throw new InvalidDataException("雕刻稿的头身接缝位移或遮罩不一致。");
        }
        return result;
    }
}
