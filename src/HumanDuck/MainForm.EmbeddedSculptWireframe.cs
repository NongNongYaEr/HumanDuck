using System.Numerics;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private sealed record SculptWireTopology(uint[] Indices, int[] RenderVertices, SculptMeshEdge[] Edges, Vector3[] Points)
    {
        internal static SculptWireTopology Create(Scene scene, SculptSession editor)
        {
            var compact = new int[scene.Vertices.Length];
            Array.Fill(compact, -1);
            var vertices = new List<int>();
            var edges = new HashSet<SculptMeshEdge>();
            var heads = new Dictionary<int, int>();
            var bodies = new Dictionary<int, int>();
            foreach (var part in scene.Parts)
            {
                bool head = part.Node.StartsWith("head_lod", StringComparison.OrdinalIgnoreCase);
                if (!head && !part.Node.StartsWith("body_lod", StringComparison.OrdinalIgnoreCase))
                    continue;
                var layout = head ? scene.LiveFace : scene.LiveBody;
                var rawByRender = layout is { Lod: 0 } ? layout.Indices : null;
                var outlines = rawByRender is null ? null : (head ? editor.Face : editor.Body)?.Document.ReadSculptPolygonEdges();
                var rawVertices = head ? heads : bodies;
                int last = part.FirstIndex + part.IndexCount;
                for (int i = part.FirstIndex; i < last; i += 3)
                {
                    int a = (int)scene.Indices[i], b = (int)scene.Indices[i + 1], c = (int)scene.Indices[i + 2];
                    AddEdge(a, b);
                    AddEdge(b, c);
                    AddEdge(c, a);
                }

                void AddEdge(int a, int b)
                {
                    int first, second;
                if (rawByRender is not null && outlines is { Count: > 0 } && layout is not null &&
                        (uint)(a - layout.VertexStart) < rawByRender.Length && (uint)(b - layout.VertexStart) < rawByRender.Length)
                    {
                        int rawA = (int)rawByRender[a - layout.VertexStart].Position;
                        int rawB = (int)rawByRender[b - layout.VertexStart].Position;
                        if (rawA == rawB || !outlines.Contains(SculptMeshEdge.Between(rawA, rawB)))
                            return;
                        first = MapRaw(a, rawA);
                        second = MapRaw(b, rawB);
                    }
                    else
                    {
                        first = Map(a);
                        second = Map(b);
                    }
                    if (first != second)
                        edges.Add(SculptMeshEdge.Between(first, second));
                }

                int MapRaw(int render, int raw)
                {
                    if (!rawVertices.TryGetValue(raw, out int vertex))
                        rawVertices.Add(raw, vertex = Map(render));
                    return vertex;
                }
            }
            return new(scene.Indices, [.. vertices], [.. edges], new Vector3[vertices.Count]);

            int Map(int render)
            {
                if (compact[render] < 0)
                {
                    compact[render] = vertices.Count;
                    vertices.Add(render);
                }
                return compact[render];
            }
        }

        internal void UpdatePoints(Vertex[] vertices)
        {
            for (int i = 0; i < Points.Length; i++)
                Points[i] = NativeOutfitPreview.MetaHumanNormal(vertices[RenderVertices[i]].Position) * 100;
        }
    }

    private SculptWireTopology? embeddedWireTopology;
    private Vertex[]? embeddedWireVertices;
    private (float Pixels, int Rgb)? embeddedWireStyle;

    private unsafe void SyncEmbeddedSculptWireframe(EmbeddedLibrary engine, bool raw)
    {
        if (engine.SetSculptWireframe is not { } setWire)
            return;
        var scene = raw ? embeddedRawVisible ? embeddedRawScene : null : embeddedShapeError is null ? embeddedShapeScene : null;
        if (sculptSession is not { } editor || !sculptWireVisible || scene is null)
        {
            if (embeddedWireStyle is not null)
            {
                EmbeddedLibrary.Check(setWire(0, 0, 0, null, 0, null, 0), "HumanDuckEmbedded_SetSculptWireframe");
                embeddedWireStyle = null;
                embeddedWireVertices = null;
            }
            return;
        }

        var style = (sculptWirePixels, sculptWireRgb);
        bool uploadTopology = embeddedWireStyle is null || !ReferenceEquals(scene.Indices, embeddedWireTopology?.Indices);
        bool uploadPoints = uploadTopology || !ReferenceEquals(scene.Vertices, embeddedWireVertices);
        if (!uploadPoints && embeddedWireStyle == style)
            return;

        if (!ReferenceEquals(scene.Indices, embeddedWireTopology?.Indices))
            embeddedWireTopology = SculptWireTopology.Create(scene, editor);
        var topology = embeddedWireTopology!;
        if (topology.Edges.Length == 0)
        {
            if (embeddedWireStyle is not null)
                EmbeddedLibrary.Check(setWire(0, 0, 0, null, 0, null, 0), "HumanDuckEmbedded_SetSculptWireframe");
            embeddedWireStyle = null;
            embeddedWireVertices = null;
            return;
        }
        if (uploadPoints)
            topology.UpdatePoints(scene.Vertices);
        var points = uploadPoints ? topology.Points : null;
        var edges = uploadTopology ? topology.Edges : null;
        fixed (Vector3* point = points)
        fixed (SculptMeshEdge* edge = edges)
            EmbeddedLibrary.Check(setWire(1, style.sculptWirePixels, (uint)style.sculptWireRgb,
                point, points?.Length ?? 0, edge, edges?.Length ?? 0), "HumanDuckEmbedded_SetSculptWireframe");
        embeddedWireVertices = scene.Vertices;
        embeddedWireStyle = style;
    }
}
