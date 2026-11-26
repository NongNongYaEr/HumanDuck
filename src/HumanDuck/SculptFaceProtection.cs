using System.Numerics;

namespace HumanDuck;

internal static class SculptFaceProtection
{
    // MetaHuman head_lod0_mesh raw position IDs, verified against the UE 5.8
    // MetaHumanAnimator MeshFitting/Template/curves_config.json curves.
    private const ulong FaceTopology = 0xCE9FC5D71D13E37B;
    private const ulong FaceTopologyReversed = 0x626DB5FD2B66B725;

    internal static ReadOnlySpan<int> LipRim =>
    [
        // Upper left and right, lower left and right. Shared center and corner IDs occur once.
        2884, 6731, 3421, 6726, 3414, 6712, 3413, 6710, 3409, 6702, 3405, 6694, 3401, 6686,
        3397, 6678, 3393, 6670, 3389, 6662, 3388, 6660, 3387, 6658, 3386, 6657, 6135,
        12692, 350, 12684, 343, 12671, 342, 12668, 338, 12660, 334, 12652, 330, 12644,
        326, 12636, 322, 12628, 318, 12620, 317, 12618, 316, 12616, 315, 12613, 12074,
        2904, 6461, 3284, 6455, 3279, 6445, 3272, 6432, 3273, 6844, 3264, 6417, 3259,
        6407, 3254, 6397, 3249, 6387, 3237, 6361, 3236, 6359, 3235, 6357, 3234, 6354,
        12412, 213, 12402, 208, 12392, 201, 12382, 202, 12808, 193, 12364, 188, 12354,
        183, 12344, 178, 12334, 166, 12308, 165, 12306, 164, 12304, 163, 12303
    ];

    internal static ReadOnlySpan<int> EyelidRim =>
    [
        // Upper and lower left, then upper and lower right. Each eye corner occurs once.
        4009, 7896, 4079, 7863, 4076, 7857, 4067, 7841, 4064, 7839, 4059, 7831, 4060, 8696, 4025,
        7776, 4024, 9121, 3980, 7700, 3979, 7707, 3985, 8749, 4087, 7889, 3909, 7595, 3908, 8767, 3896,
        7748, 4006, 7742, 4001, 7735, 3999, 7732, 3997, 7727, 3996, 8702, 3976, 7696, 3973, 7692,
        3972, 7689, 3971, 8760, 3942, 7645, 3941, 7644, 3903, 7588, 3902, 8763, 3897, 7581,
        938, 13874, 1008, 13842, 1005, 13838, 996, 13820, 993, 13816, 988, 13811, 989, 14675, 954,
        13756, 953, 15102, 909, 13680, 908, 13686, 914, 14729, 1016, 13867, 838, 13573, 837, 14746, 825,
        13725, 935, 13721, 930, 13716, 928, 13709, 926, 13707, 925, 14681, 905, 13676, 902, 13673,
        901, 13670, 900, 14739, 871, 13625, 870, 13621, 832, 13567, 831, 14742, 826, 13560
    ];

    internal static bool Supports(DnaSculptBasis basis) => basis.Positions.Length == 24_049 &&
        basis.TopologySignature is FaceTopology or FaceTopologyReversed;

    internal static float[] Distances(DnaSculptBasis basis, int[][] neighbours, ReadOnlySpan<int> rim, float radius,
        CancellationToken token)
    {
        var distances = new float[basis.Positions.Length];
        Array.Fill(distances, radius);
        var queue = new PriorityQueue<int, float>();
        foreach (int vertex in rim)
        {
            distances[vertex] = 0;
            queue.Enqueue(vertex, 0);
        }
        while (queue.TryDequeue(out int vertex, out float distance))
        {
            token.ThrowIfCancellationRequested();
            if (distance != distances[vertex])
                continue;
            foreach (int next in neighbours[vertex])
            {
                float nextDistance = distance + Vector3.Distance(basis.Positions[vertex], basis.Positions[next]);
                if (nextDistance >= distances[next])
                    continue;
                distances[next] = nextDistance;
                queue.Enqueue(next, nextDistance);
            }
        }
        return distances;
    }
}
