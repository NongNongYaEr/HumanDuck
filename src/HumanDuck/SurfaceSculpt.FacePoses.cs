using System.Numerics;

namespace HumanDuck;

internal sealed partial class SurfaceSculpt
{
    internal sealed class FacePoses
    {
        private static readonly string[][] ControlNames =
        [
            ["CTRL_L_eye_blink.ty", "CTRL_R_eye_blink.ty"],
            ["CTRL_C_jaw.ty"],
            ["CTRL_L_mouth_cornerPull.ty", "CTRL_R_mouth_cornerPull.ty"]
        ];
        private static readonly string[] HalfPurseControls =
        ["CTRL_L_mouth_purseU.ty", "CTRL_R_mouth_purseU.ty", "CTRL_L_mouth_purseD.ty", "CTRL_R_mouth_purseD.ty"];

        private sealed record Pose(Vector3[] Positions, Matrix4x4[] OffsetTransforms, Vector3[] TriangleNormals);

        private readonly Pose[] poses;
        private readonly Pose? halfPurse;

        private FacePoses(Pose[] poses, Pose? halfPurse) => (this.poses, this.halfPurse) = (poses, halfPurse);

        internal static FacePoses Build(DnaDocument document, DnaSculptBasis basis, CancellationToken token)
        {
            var rawToRender = new int[basis.Positions.Length];
            Array.Fill(rawToRender, -1);
            for (int render = 0; render < basis.RenderToRaw.Length; render++)
            {
                int raw = basis.RenderToRaw[render];
                if (raw >= 0 && rawToRender[raw] < 0)
                    rawToRender[raw] = render;
            }
            if (basis.Triangles.Any(raw => rawToRender[raw] < 0))
                throw new InvalidDataException("雕刻动作检查缺少面部网格顶点。");

            var weights = document.ReadDccSkinWeights(token);
            var channelNames = document.Metadata.Controls;
            var poses = new Pose[ControlNames.Length];
            for (int poseIndex = 0; poseIndex < poses.Length; poseIndex++)
                poses[poseIndex] = BuildPose(ControlNames[poseIndex], 1f);
            Pose? halfPurse = SculptFaceProtection.Supports(basis) &&
                HalfPurseControls.All(name => channelNames.Any(control => control.Name == name))
                ? BuildPose(HalfPurseControls, .5f) : null;
            return new(poses, halfPurse);

            Pose BuildPose(string[] names, float amplitude)
            {
                token.ThrowIfCancellationRequested();
                var controls = document.NeutralControls();
                for (int i = 0; i < controls.Length; i++)
                {
                    var control = channelNames[i];
                    controls[i] = Math.Clamp(Array.IndexOf(names, control.Name) >= 0 ? amplitude : 0f,
                        control.Minimum, control.Maximum);
                }

                var scene = document.EvaluateWardrobe(controls, null, token);
                var skin = scene.FaceRig?.SkinTransforms ?? throw new InvalidDataException("雕刻动作检查缺少面部蒙皮矩阵。");
                var positions = new Vector3[rawToRender.Length];
                var transforms = new Matrix4x4[rawToRender.Length];
                for (int raw = 0; raw < rawToRender.Length; raw++)
                {
                    int render = rawToRender[raw];
                    if (render < 0)
                        continue;
                    positions[raw] = scene.Vertices[render].Position;
                    transforms[raw] = OffsetTransform(weights.At(render), skin);
                }

                var normals = new Vector3[basis.Triangles.Length / 3];
                for (int triangle = 0; triangle < normals.Length; triangle++)
                {
                    int start = triangle * 3;
                    normals[triangle] = FaceNormal(positions, basis.Triangles[start], basis.Triangles[start + 1], basis.Triangles[start + 2]);
                }
                return new(positions, transforms, normals);
            }
        }

        internal bool PreservesTriangle(int triangle, int a, int b, int c, Vector3 offsetA, Vector3 offsetB, Vector3 offsetC,
            bool includeHalfPurse)
        {
            foreach (var pose in poses)
                if (!Preserves(pose))
                    return false;

            // Rolling the vermilion can pinch the folded lip before the purse reaches full strength.
            return !includeHalfPurse || halfPurse is null || Preserves(halfPurse);

            bool Preserves(Pose pose)
            {
                var original = pose.TriangleNormals[triangle];
                float area = original.LengthSquared();
                if (area <= 1e-18f)
                    return true;
                var first = pose.Positions[a] + Vector3.TransformNormal(offsetA, pose.OffsetTransforms[a]);
                var second = pose.Positions[b] + Vector3.TransformNormal(offsetB, pose.OffsetTransforms[b]);
                var third = pose.Positions[c] + Vector3.TransformNormal(offsetC, pose.OffsetTransforms[c]);
                var candidate = Vector3.Cross(second - first, third - first);
                return Vector3.Dot(original, candidate) > 0 && candidate.LengthSquared() >= area * .01f;
            }
        }

        private static Matrix4x4 OffsetTransform(ReadOnlySpan<DccSkinInfluence> influences, Matrix4x4[] skin)
        {
            // The neutral offset enters before the existing shape deltas and skinning.
            // Blend just the linear transforms, without joint translation.
            Matrix4x4 result = default;
            float total = 0;
            foreach (var influence in influences)
            {
                result += skin[influence.Joint] * influence.Weight;
                total += influence.Weight;
            }
            return total > 0 ? result * (1 / total) : Matrix4x4.Identity;
        }
    }
}
