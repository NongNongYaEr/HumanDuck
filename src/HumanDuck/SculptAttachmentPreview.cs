using System.Numerics;

namespace HumanDuck;

internal static class SculptAttachmentPreview
{
    internal static byte[] Branches(SceneRigPose rig, int first, int second, Func<string, byte>? classify = null)
    {
        var branches = new byte[rig.Joints.Length];
        for (int joint = 0; joint < branches.Length; joint++)
        {
            for (int current = joint; (uint)current < (uint)branches.Length;)
            {
                byte branch = current == first ? (byte)1 : current == second ? (byte)2 : classify?.Invoke(rig.Joints[current].Name) ?? 0;
                if (branch != 0)
                {
                    branches[joint] = branch;
                    break;
                }
                int parent = rig.Joints[current].Parent;
                if (parent == current)
                    break;
                current = parent;
            }
        }
        return branches;
    }

    internal static Scene Apply(Scene scene, DccSkinWeights skin, byte[] branches,
        Vector3 firstShift, Vector3 secondShift, Func<int, Vector3> offset, bool posed)
    {
        if (scene.FaceRig is not { } rig)
            return scene;
        var palette = posed ? rig.SkinTransforms : null;
        var jointPositions = (Vector3[])rig.Positions.Clone();
        var rebase = palette is null ? null : new Vector3[branches.Length];
        var updatedPalette = palette is null ? rig.SkinTransforms : (Matrix4x4[])palette.Clone();
        for (int joint = 0; joint < branches.Length; joint++)
        {
            if (branches[joint] == 0)
                continue;
            bool useFirst = branches[joint] == 1;
            var shift = useFirst ? firstShift : secondShift;
            var motion = ParentMotion(joint, shift);
            jointPositions[joint] += motion;
            if (rebase is null)
                continue;
            rebase[joint] = motion - Vector3.TransformNormal(shift, palette![joint]);
            updatedPalette![joint].Translation += rebase[joint];
        }

        var vertices = (Vertex[])scene.Vertices.Clone();
        var rest = scene.RestPositions.Length == vertices.Length ? (Vector3[])scene.RestPositions.Clone() : scene.RestPositions;
        var layout = scene.LiveFace;
        var liveRest = layout is null ? null : (Vector3[])layout.Rest.Clone();
        int start = layout?.VertexStart ?? 0;
        var minimum = scene.Minimum;
        var maximum = scene.Maximum;
        for (int i = 0; i < skin.Offsets.Length - 1; i++)
        {
            var bindShift = offset(i);
            var motion = bindShift;
            if (rebase is not null)
            {
                var blended = Vector3.Zero;
                float total = 0;
                foreach (var influence in skin.At(i))
                {
                    blended += (Vector3.TransformNormal(bindShift, palette![influence.Joint]) + rebase[influence.Joint]) * influence.Weight;
                    total += influence.Weight;
                }
                if (total > 0)
                    motion = blended / total;
            }
            if (motion == Vector3.Zero && bindShift == Vector3.Zero)
                continue;
            int vertex = start + i;
            var position = vertices[vertex].Position + motion;
            vertices[vertex] = vertices[vertex] with { Position = position };
            minimum = Vector3.Min(minimum, position);
            maximum = Vector3.Max(maximum, position);
            if (rest.Length == vertices.Length)
                rest[vertex] += bindShift;
            if (liveRest is not null)
                liveRest[i] += bindShift;
        }
        return scene with
        {
            Vertices = vertices, RestPositions = rest, Minimum = minimum, Maximum = maximum,
            LiveFace = layout is not null && liveRest is not null ? layout with { Rest = liveRest } : layout,
            FaceRig = rig with { Positions = jointPositions, SkinTransforms = updatedPalette }
        };

        Vector3 ParentMotion(int joint, Vector3 shift)
        {
            if (palette is null || shift == Vector3.Zero)
                return shift;
            byte branch = branches[joint];
            int parent = rig.Joints[joint].Parent;
            while (parent >= 0 && parent != joint && branches[parent] == branch)
            {
                joint = parent;
                parent = rig.Joints[joint].Parent;
            }
            return parent >= 0 && parent != joint ? Vector3.TransformNormal(shift, palette[parent]) : shift;
        }
    }
}
