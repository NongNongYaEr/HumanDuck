using System.Numerics;

namespace HumanDuck;

internal sealed partial class SurfaceSculpt
{
    private sealed class FaceShapeCheck(DnaSculptBasis basis, int[][] incident, int[][] neighbours, FaceContacts? contacts,
        FacePoses poses)
    {
        private readonly Vector3[] restNormals = BuildRestNormals(basis);
        private readonly Vector3[] targets = new Vector3[basis.Positions.Length];
        private readonly Vector3[] origins = new Vector3[basis.Positions.Length];
        private readonly bool[] edited = new bool[basis.Positions.Length];
        private readonly float[] factors = new float[basis.Positions.Length];
        private readonly HashSet<int> triangles = [];
        private readonly HashSet<int> failing = [];
        private readonly List<int> buffer = [];

        internal bool Protect(List<BrushEdit> edits, Vector3[] positions, Vector3[] offsets, Dictionary<int, Prior>? start,
            bool includeHalfPurse, bool preserveField = false, Stroke? broadGrab = null)
        {
            triangles.Clear();
            foreach (var edit in edits)
            {
                var origin = start is not null && start.TryGetValue(edit.Vertex, out var prior) ? prior.Offset : offsets[edit.Vertex];
                if (edit.Offset == origin && start is null)
                    continue;
                targets[edit.Vertex] = edit.Offset;
                origins[edit.Vertex] = origin;
                edited[edit.Vertex] = true;
                factors[edit.Vertex] = 1;
                if (edit.Offset == origin)
                    continue;
                foreach (int triangle in incident[edit.Vertex])
                    triangles.Add(triangle);
            }

            bool limited = FindFailures(1);
            float fraction = 1;
            if (broadGrab is not null)
            {
                const float knee = .65f, headroom = .27f;
                float upper = limited ? 1 : 1 / knee;
                if (limited || FindFailures(upper))
                {
                    float safe = SafeScale(upper);
                    // Ease into resistance without changing individual vertices.
                    // Keep room for a later stroke near the same fold.
                    fraction = safe > 0
                        ? safe * (knee + headroom * (1 - MathF.Exp(-(1 / safe - knee) / headroom)))
                        : 0;
                    // A fold far from the anchor can stall a wide drag. Taper its outer
                    // reach before reducing the motion at the cursor.
                    const float stalledDistance = .00075f;
                    float wideTravel = safe >= headroom ? stalledDistance :
                        fraction * MathF.Sqrt(edits.Max(edit => Vector3.DistanceSquared(targets[edit.Vertex], origins[edit.Vertex])));
                    if (wideTravel < stalledDistance)
                    {
                        float localMaximum = fraction + (knee - fraction) * (1 - SmoothStep(wideTravel / stalledDistance));
                        float taper = 1 - SmoothStep(safe / headroom);
                        var centre = broadGrab.Hit.Position;
                        var mirror = broadGrab.MirroredDab?.Position ?? centre;
                        foreach (var edit in edits)
                        {
                            var point = StartPosition(edit.Vertex);
                            float distance = MathF.Sqrt(MathF.Min(Vector3.DistanceSquared(point, centre),
                                Vector3.DistanceSquared(point, mirror))) / broadGrab.Settings.RadiusMetres;
                            factors[edit.Vertex] = 1 - taper * SmoothStep(Math.Clamp((distance - .18f) / .23f, 0, 1));
                        }
                        if (FindFailures(1, collectAll: true))
                            ReduceFailingVertices(keepBlockedVertices: true);
                        float local = FindFailures(localMaximum) ? SafeScale(localMaximum) : localMaximum;
                        if (local > fraction)
                            fraction = local;
                        else
                            foreach (var edit in edits)
                                factors[edit.Vertex] = 1;
                    }
                    limited = true;
                }
            }
            else if (limited && preserveField)
            {
                // Keep both lips moving together to preserve their closed contour.
                fraction = SafeScale(1);
            }
            else if (limited)
            {
                ReduceFailingVertices();
                while (failing.Count > 0 && fraction >= 1f / 128)
                {
                    fraction *= .5f;
                    FindFailures(fraction);
                }
                if (failing.Count > 0)
                    fraction = 0;
            }
            for (int i = 0; i < edits.Count; i++)
            {
                var edit = edits[i];
                if (edited[edit.Vertex] && limited)
                    edits[i] = edit with { Offset = CandidateOffset(edit.Vertex, fraction) };
                edited[edit.Vertex] = false;
            }
            return limited;

            void ReduceFailingVertices(bool keepBlockedVertices = false)
            {
                int passes = keepBlockedVertices ? 20 : 12;
                for (int pass = 0; pass < passes; pass++)
                {
                    buffer.Clear();
                    buffer.AddRange(failing);
                    foreach (int vertex in buffer)
                        factors[vertex] = keepBlockedVertices && pass >= 8 ? 0 : factors[vertex] * .72f;
                    foreach (int vertex in buffer)
                    {
                        float adjacentFactor = (1 + factors[vertex]) * .5f;
                        foreach (int next in neighbours[vertex])
                            if (edited[next])
                                factors[next] = MathF.Min(factors[next], adjacentFactor);
                    }
                    if (contacts is not null)
                        foreach (var (upper, lower) in contacts.LipPairs)
                            if (edited[upper] && edited[lower])
                                factors[upper] = factors[lower] = MathF.Min(factors[upper], factors[lower]);
                    if (!FindFailures(1, collectAll: true))
                        break;
                }
            }

            float SafeScale(float upper)
            {
                float safe = 0;
                for (int step = 0; step < 9; step++)
                {
                    float guess = (safe + upper) * .5f;
                    if (FindFailures(guess))
                        upper = guess;
                    else
                        safe = guess;
                }
                return safe;
            }

            bool FindFailures(float weight, bool collectAll = false)
            {
                failing.Clear();
                foreach (int triangle in triangles)
                {
                    var original = restNormals[triangle / 3];
                    // Same minimum triangle area and relative area as DNA write validation, expressed in metres.
                    float area = original.LengthSquared();
                    int a = basis.Triangles[triangle], b = basis.Triangles[triangle + 1], c = basis.Triangles[triangle + 2];
                    var start = Candidate(a, weight);
                    var edgeB = Candidate(b, weight) - start;
                    var edgeC = Candidate(c, weight) - start;
                    var next = Vector3.Cross(edgeB, edgeC);
                    bool foldsAtRest = area > 1e-18f && !(Vector3.Dot(original, next) > 0 && next.LengthSquared() >= area * .01f);
                    if (foldsAtRest ||
                        broadGrab is not null && ExcessFaceStrain(original, next, a, b, c, edgeB, edgeC) ||
                        !poses.PreservesTriangle(triangle / 3, a, b, c, CurrentOffset(a, weight), CurrentOffset(b, weight),
                            CurrentOffset(c, weight), includeHalfPurse))
                    {
                        AddFailure(a);
                        AddFailure(b);
                        AddFailure(c);
                        if (preserveField && !collectAll && failing.Count > 0)
                            return true;
                    }
                }
                if (contacts is not null)
                {
                    foreach (int vertex in SculptFaceProtection.EyelidRim)
                        if (IsMoving(vertex) && !contacts.ClearsEye(vertex, Candidate(vertex, weight)))
                            AddFailure(vertex);
                    foreach (var (upper, lower) in contacts.EyelidPairs)
                        if ((IsMoving(upper) || IsMoving(lower)) && !FaceContacts.KeepsEyeOpening(Candidate(upper, weight),
                            Candidate(lower, weight), basis.Positions[upper] - basis.Positions[lower]))
                        {
                            AddFailure(upper);
                            AddFailure(lower);
                        }
                }
                return failing.Count > 0;
            }

            bool IsMoving(int vertex) => edited[vertex] && factors[vertex] > 0 && targets[vertex] != origins[vertex];
            void AddFailure(int vertex)
            {
                if (IsMoving(vertex))
                    failing.Add(vertex);
            }

            Vector3 Candidate(int vertex, float weight) => !edited[vertex] ? positions[vertex] :
                basis.Positions[vertex] + CandidateOffset(vertex, weight);

            Vector3 CurrentOffset(int vertex, float weight) => edited[vertex] ? CandidateOffset(vertex, weight) : offsets[vertex];

            bool ExcessFaceStrain(Vector3 restNormal, Vector3 nextNormal, int a, int b, int c, Vector3 edgeB, Vector3 edgeC)
            {
                var restB = basis.Positions[b] - basis.Positions[a];
                var restC = basis.Positions[c] - basis.Positions[a];
                var first = StartPosition(a);
                var originB = StartPosition(b) - first;
                var originC = StartPosition(c) - first;
                // Allow recovery from a previously deformed draft. Only reject
                // a new stretch or fold beyond the existing distortion.
                if (OutsideEdgeRange(restB, originB, edgeB) || OutsideEdgeRange(restC, originC, edgeC) ||
                    OutsideEdgeRange(restC - restB, originC - originB, edgeC - edgeB))
                    return true;
                if (restNormal.LengthSquared() < 1e-16f)
                    return false;
                var direction = Vector3.Normalize(restNormal);
                float cosine = Vector3.Dot(direction, Unit(nextNormal, direction));
                float originCosine = Vector3.Dot(direction, Unit(Vector3.Cross(originB, originC), direction));
                return cosine < MathF.Min(.7071f, originCosine) - .0001f;
            }

            Vector3 StartPosition(int vertex) => basis.Positions[vertex] + (edited[vertex] ? origins[vertex] : offsets[vertex]);

            Vector3 CandidateOffset(int vertex, float weight)
            {
                float factor = weight * factors[vertex];
                return factor switch
                {
                    0 => origins[vertex],
                    1 => targets[vertex],
                    _ => Vector3.Lerp(origins[vertex], targets[vertex], factor)
                };
            }
        }

        private static bool OutsideEdgeRange(Vector3 rest, Vector3 origin, Vector3 next)
        {
            float restLength = rest.LengthSquared();
            if (restLength < 1e-7f)
                return false;
            float originRatio = origin.LengthSquared() / restLength;
            float ratio = next.LengthSquared() / restLength;
            return ratio < MathF.Min(.6f * .6f, originRatio) - .0001f ||
                ratio > MathF.Max(1.55f * 1.55f, originRatio) + .0001f;
        }

        private static Vector3[] BuildRestNormals(DnaSculptBasis basis)
        {
            var normals = new Vector3[basis.Triangles.Length / 3];
            for (int triangle = 0; triangle < normals.Length; triangle++)
            {
                int i = triangle * 3;
                normals[triangle] = FaceNormal(basis.Positions, basis.Triangles[i], basis.Triangles[i + 1], basis.Triangles[i + 2]);
            }
            return normals;
        }
    }
}
