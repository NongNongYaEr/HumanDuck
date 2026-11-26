using System.Numerics;

namespace HumanDuck;

internal sealed partial class SurfaceSculpt
{
    private sealed class FaceContacts
    {
        private readonly SculptLipCoupling lips;
        private readonly SculptMouthSurface? mouth;
        private readonly float[] lipDistance, eyelidDistance;
        private readonly float[]? oralAttenuation;
        private readonly float[]? upperLipMobility, lowerLipMobility;
        internal (float[] Forward, float[] Backward)? MouthDepthWeights { get; }
        private readonly int[][] neighbours;
        private readonly int[] editIndices;
        private readonly Vector3[] changes;
        private readonly Vector3[] smoothed;
        private readonly SculptEyeGlobe?[] eyeByVertex;
        private readonly float[] minimumEyeDistance;
        private readonly (int Upper, int Lower)[] eyelidPairs = BuildEyelidPairs();

        internal FaceContacts(Scene scene, DnaSculptBasis basis, int[][] neighbours, CancellationToken token)
        {
            lips = SculptLipCoupling.Create(basis)!;
            mouth = SculptMouthSurface.Build(basis, token);
            this.neighbours = neighbours;
            lipDistance = SculptFaceProtection.Distances(basis, neighbours, SculptFaceProtection.LipRim, .015f, token);
            eyelidDistance = SculptFaceProtection.Distances(basis, neighbours, SculptFaceProtection.EyelidRim, .012f, token);
            if (mouth is not null)
            {
                oralAttenuation = BuildOralAttenuation(basis, mouth, neighbours, token);
                upperLipMobility = BuildLipMobility(basis, mouth.UpperLipTriangles, mouth.UpperLipVertices, neighbours, token);
                lowerLipMobility = BuildLipMobility(basis, mouth.LowerLipTriangles, mouth.LowerLipVertices, neighbours, token);
                if (SupportsLipSculpt)
                    MouthDepthWeights = BuildMouthDepthWeights(basis, neighbours, token);
            }
            int count = basis.Positions.Length;
            changes = new Vector3[count];
            smoothed = new Vector3[count];
            editIndices = new int[count];
            Array.Fill(editIndices, -1);
            eyeByVertex = new SculptEyeGlobe?[count];
            minimumEyeDistance = new float[count];
            var globes = scene.Parts.Where(part => part.Node.StartsWith("eyeLeft_", StringComparison.Ordinal) ||
                part.Node.StartsWith("eyeRight_", StringComparison.Ordinal)).Select(part => new SculptEyeGlobe(scene, part, token)).ToArray();
            if (globes.Length != 2)
                return;
            foreach (int vertex in SculptFaceProtection.EyelidRim)
            {
                var point = basis.Positions[vertex];
                var globe = Vector3.DistanceSquared(point, globes[0].Center) < Vector3.DistanceSquared(point, globes[1].Center)
                    ? globes[0] : globes[1];
                eyeByVertex[vertex] = globe;
                minimumEyeDistance[vertex] = MathF.Min(0, globe.SignedDistance(point)) - .00012f;
            }
        }

        internal ReadOnlySpan<(int Upper, int Lower)> LipPairs => lips.Pairs;
        internal ReadOnlySpan<(int Upper, int Lower)> EyelidPairs => eyelidPairs;
        internal bool SupportsLipSculpt => upperLipMobility is not null && lowerLipMobility is not null;
        internal bool[]? LipTriangles(SculptMouthRegion region) => mouth?.LipTriangles(region);
        internal bool ContainsLipTriangle(SculptMouthRegion region, int triangle) => mouth?.LipTriangles(region)[triangle] == true;
        internal bool ContainsLipVertex(SculptMouthRegion region, int vertex) => mouth?.LipVertices(region)[vertex] == true;
        internal float LipMobility(SculptMouthRegion region, int vertex) =>
            (region == SculptMouthRegion.UpperLip ? upperLipMobility : lowerLipMobility)?[vertex] ?? 0;
        internal bool HitsMouth(int triangle, Vector3 point, Vector3[] positions)
        {
            if (mouth?.Triangles[triangle] == true)
                return true;
            // The shared mouth corner may be covered by an adjacent cheek triangle in a profile view.
            foreach (int vertex in SculptMouthSurface.OuterRim)
                if (Vector3.DistanceSquared(point, positions[vertex]) < .0035f * .0035f)
                    return true;
            return false;
        }
        internal bool IsMouthVertex(int vertex) => mouth?.Vertices[vertex] == true;
        internal bool IsMouthTriangle(int triangle) => mouth?.Triangles[triangle] == true;
        internal bool IsEyelidVertex(int vertex) => eyelidDistance[vertex] < .005f;

        internal float MouthCornerInfluence(Vector3 point, Vector3[] positions)
        {
            if (mouth is null)
                return 0;
            // Shared commissure vertices on the authored outer lip curve, one on each side.
            float distance = MathF.Sqrt(MathF.Min(Vector3.DistanceSquared(point, positions[6135]),
                Vector3.DistanceSquared(point, positions[12074])));
            return 1 - SmoothStep(Math.Clamp((distance - .002f) / .003f, 0, 1));
        }

        internal (float Lip, float Eyelid) DirectInfluence(Vector3 hit, Vector3[] positions, bool mouthHit) =>
            (mouthHit ? 1 : Direct(SculptFaceProtection.LipRim, hit, positions, .006f, .021f),
                Direct(SculptFaceProtection.EyelidRim, hit, positions, .004f, .015f));

        private static float Direct(ReadOnlySpan<int> rim, Vector3 hit, Vector3[] positions, float near, float far)
        {
            float minimum = far * far;
            foreach (int vertex in rim)
                minimum = MathF.Min(minimum, Vector3.DistanceSquared(hit, positions[vertex]));
            return 1 - SmoothStep(Math.Clamp((MathF.Sqrt(minimum) - near) / (far - near), 0, 1));
        }

        internal float Influence(int vertex, (float Lip, float Eyelid) direct)
        {
            float lip = MathF.Max(direct.Lip, SmoothStep(lipDistance[vertex] / .015f));
            float eye = MathF.Max(direct.Eyelid, SmoothStep(eyelidDistance[vertex] / .012f));
            return MathF.Min(lip, eye);
        }

        internal float ContactVisibility(int vertex, (float Lip, float Eyelid) direct, bool mouthHit)
        {
            // Move the near side and the back of the lip together when the stroke starts at the mouth.
            // A disconnected back-facing sheet elsewhere continues to respect the visibility test.
            float lip = mouthHit && IsMouthVertex(vertex) ? 1 :
                direct.Lip * (1 - SmoothStep(Math.Clamp(lipDistance[vertex] / .012f, 0, 1)));
            float eye = direct.Eyelid * .65f * (1 - SmoothStep(Math.Clamp(eyelidDistance[vertex] / .006f, 0, 1)));
            return MathF.Max(lip, eye);
        }

        internal void Couple(List<BrushEdit> edits, Vector3[] offsets, float[] mask, float[] protection, Dictionary<int, Prior>? start,
            bool smoothMouth, float cornerInfluence)
        {
            for (int i = 0; i < edits.Count; i++)
            {
                var edit = edits[i];
                editIndices[edit.Vertex] = i;
                changes[edit.Vertex] = edit.Offset - Origin(edit.Vertex);
            }
            if (smoothMouth)
            {
                for (int pass = 0; pass < 3; pass++)
                {
                    foreach (var edit in edits)
                    {
                        int vertex = edit.Vertex;
                        var neighboursAtVertex = neighbours[vertex];
                        if ((!IsMouthVertex(vertex) && lipDistance[vertex] >= .015f) || neighboursAtVertex.Length == 0)
                        {
                            smoothed[vertex] = changes[vertex];
                            continue;
                        }
                        var sum = Vector3.Zero;
                        foreach (int next in neighboursAtVertex)
                            sum += changes[next];
                        float weight = .38f * (1 - mask[vertex]) * protection[vertex];
                        smoothed[vertex] = Vector3.Lerp(changes[vertex], sum / neighboursAtVertex.Length, weight);
                    }
                    foreach (var edit in edits)
                        changes[edit.Vertex] = smoothed[edit.Vertex];
                }
                for (int i = 0; i < edits.Count; i++)
                {
                    var edit = edits[i];
                    if (oralAttenuation is not null)
                        changes[edit.Vertex] *= 1 - cornerInfluence * oralAttenuation[edit.Vertex];
                    edits[i] = edit with { Offset = Origin(edit.Vertex) + changes[edit.Vertex] };
                }
            }
            lips.Couple(changes, mask, protection);
            foreach (var (upper, lower) in LipPairs)
            {
                Update(upper);
                Update(lower);
            }
            foreach (var edit in edits)
            {
                changes[edit.Vertex] = Vector3.Zero;
                editIndices[edit.Vertex] = -1;
            }

            Vector3 Origin(int vertex) => start is not null && start.TryGetValue(vertex, out var prior)
                ? prior.Offset : offsets[vertex];

            void Update(int vertex)
            {
                if (editIndices[vertex] < 0 && changes[vertex] == Vector3.Zero && !(start?.ContainsKey(vertex) ?? false))
                    return;
                var edit = new BrushEdit(vertex, Origin(vertex) + changes[vertex], mask[vertex]);
                if (editIndices[vertex] >= 0)
                    edits[editIndices[vertex]] = edit;
                else
                    edits.Add(edit);
            }
        }

        private static float[] BuildOralAttenuation(DnaSculptBasis basis, SculptMouthSurface mouth, int[][] neighbours,
            CancellationToken token, float transition = .004f)
        {
            // Taper the connected oral wall away from the moving lip. Moving the entire
            // hidden wall with a surface drag can bring it through the fixed teeth.
            var inside = new bool[basis.Positions.Length];
            var outside = new bool[inside.Length];
            for (int triangle = 0; triangle < mouth.Triangles.Length; triangle++)
            {
                if (!mouth.Triangles[triangle])
                    continue;
                var region = mouth.ExteriorTriangles[triangle] ? outside : inside;
                foreach (int vertex in basis.Triangles.AsSpan(triangle * 3, 3))
                    region[vertex] = true;
            }
            var innerRim = Enumerable.Range(0, inside.Length).Where(vertex => inside[vertex] && outside[vertex]).ToArray();
            var distances = SculptFaceProtection.Distances(basis, neighbours, innerRim, transition, token);
            for (int vertex = 0; vertex < distances.Length; vertex++)
                distances[vertex] = inside[vertex] ? SmoothStep(distances[vertex] / transition) : 0;
            return distances;
        }

        private static float[]? BuildLipMobility(DnaSculptBasis basis, bool[] lipTriangles, bool[] lipVertices,
            int[][] neighbours, CancellationToken token)
        {
            if (!lipTriangles.Any(selected => selected))
                return null;
            // Boundary vertices also belong to the other lip, the facial skin or the oral wall.
            // Keep those vertices fixed and blend motion inward through the visible vermilion.
            var boundary = new HashSet<int>();
            for (int triangle = 0; triangle < lipTriangles.Length; triangle++)
            {
                if (lipTriangles[triangle])
                    continue;
                foreach (int vertex in basis.Triangles.AsSpan(triangle * 3, 3))
                    if (lipVertices[vertex])
                        boundary.Add(vertex);
            }
            const float transition = .002f;
            var distance = SculptFaceProtection.Distances(basis, neighbours, boundary.ToArray(), transition, token);
            for (int vertex = 0; vertex < distance.Length; vertex++)
                distance[vertex] = lipVertices[vertex] ? SmoothStep(distance[vertex] / transition) : 0;
            return distance;
        }

        private (float[] Forward, float[] Backward) BuildMouthDepthWeights(DnaSculptBasis basis, int[][] neighbours, CancellationToken token)
        {
            // Keep the two vermilion surfaces moving together. Outside their contour the
            // surrounding skin softens the translation, while the oral wall fades inside.
            const float skinTransition = .025f;
            var distance = SculptFaceProtection.Distances(basis, neighbours, SculptMouthSurface.OuterRim, skinTransition, token);
            var forward = (float[])oralAttenuation!.Clone();
            var backward = BuildOralAttenuation(basis, mouth!, neighbours, token, MouthDepthInwardTransition);
            for (int vertex = 0; vertex < distance.Length; vertex++)
            {
                if (mouth!.UpperLipVertices[vertex] || mouth.LowerLipVertices[vertex])
                    forward[vertex] = backward[vertex] = 1;
                else if (mouth.Vertices[vertex])
                {
                    forward[vertex] = 1 - forward[vertex];
                    backward[vertex] = 1 - backward[vertex];
                }
                else
                    forward[vertex] = backward[vertex] = 1 - SmoothStep(distance[vertex] / skinTransition);
            }
            return (forward, backward);
        }

        internal bool ClearsEye(int vertex, Vector3 point) => eyeByVertex[vertex] is not { } globe ||
            globe.SignedDistance(point) >= minimumEyeDistance[vertex];

        internal static bool KeepsEyeOpening(Vector3 upper, Vector3 lower, Vector3 restGap)
        {
            // Preserve the authored direction of the lid opening, including the near-touching corners.
            float length = restGap.Length();
            return length < .0001f || Vector3.Dot(upper - lower, restGap / length) >= -.00015f;
        }

        private static (int Upper, int Lower)[] BuildEyelidPairs()
        {
            var rim = SculptFaceProtection.EyelidRim;
            var result = new (int, int)[58];
            for (int eye = 0; eye < 2; eye++)
            for (int i = 0; i < 29; i++)
                result[eye * 29 + i] = (rim[eye * 60 + i + 1], rim[eye * 60 + i + 31]);
            return result;
        }

    }
}
