using System.Numerics;

namespace HumanDuck;

internal sealed record NativeOutfitPreviewTargetBone(string Name, int Parent, Matrix4x4 BindMeters);

// Indexed by source Outfit bone. Unused bones have target index -1 and identity correction.
internal sealed record NativeOutfitPreviewBinding(ReadOnlyMemory<int> TargetBones, ReadOnlyMemory<Matrix4x4> RestCorrections);

internal sealed partial record NativeOutfitPreview
{
    // This is the existing local MetaHuman body animation conversion. The actual body bind is
    // independently matched below before this basis is allowed to drive an Outfit.
    private static readonly Matrix4x4 UnrealCmToMetaHumanMeters = new(
        -.01f, 0, 0, 0, 0, 0, .01f, 0, 0, .01f, 0, 0, 0, 0, 0, 1);
    private static readonly Matrix4x4 MetaHumanMetersToUnrealCm = new(
        -100, 0, 0, 0, 0, 0, 100, 0, 0, 100, 0, 0, 0, 0, 0, 1);

    internal static Vector3 MetaHumanPosition(Vector3 positionCm) => Vector3.Transform(positionCm, UnrealCmToMetaHumanMeters);
    internal static Vector3 MetaHumanNormal(Vector3 normal) => new(-normal.X, normal.Z, normal.Y);

    internal static NativeOutfitPreviewBinding BindToMetaHumanBody(NativeOutfitPreviewCase outfit, string headSha256, string bodySha256,
        IReadOnlyList<NativeOutfitPreviewTargetBone> target, int maximumSupportedInfluences = MaximumInfluences,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!outfit.HeadSha256.Equals(headSha256, StringComparison.OrdinalIgnoreCase) ||
            !outfit.BodySha256.Equals(bodySha256, StringComparison.OrdinalIgnoreCase))
            throw Invalid("当前头身 DNA 与服装拟合输入不一致。");
        if (target.Count is < 1 or > MaximumBones || maximumSupportedInfluences is < 1 or > MaximumInfluences)
            throw Invalid("目标骨架或影响数量超出限制。");

        var lookup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < target.Count; i++)
        {
            var bone = target[i];
            if (string.IsNullOrWhiteSpace(bone.Name) || bone.Name.Length > 128 || bone.Name.Any(char.IsControl) ||
                (i == 0 ? bone.Parent != -1 : bone.Parent < 0 || bone.Parent >= i) ||
                !lookup.TryAdd(bone.Name, i) || !IsFiniteAffine(bone.BindMeters))
                throw Invalid("目标 DNA 的骨名、父级或参考绑定无效。");
        }
        var offsets = outfit.SkinOffsets.Span;
        for (int i = 1; i < offsets.Length; i++)
            if (offsets[i] - offsets[i - 1] > maximumSupportedInfluences)
                throw Invalid("目标渲染路径无法保留这个 Outfit 的全部骨骼影响。");
        var source = outfit.Bones.Span;
        var indices = Enumerable.Repeat(-1, source.Length).ToArray();
        var corrections = Enumerable.Repeat(Matrix4x4.Identity, source.Length).ToArray();
        foreach (var influence in outfit.SkinInfluences.Span)
        {
            int index = influence.BoneIndex;
            if (indices[index] >= 0)
                continue;
            token.ThrowIfCancellationRequested();
            var bone = source[index];
            if (!lookup.TryGetValue(bone.Name, out int found) || bone.BodyBindCm is not { } bodyBind)
                throw Invalid($"目标 DNA 缺少服装使用的骨 {bone.Name}。");
            int targetParent = target[found].Parent;
            if (bone.Parent < 0 ? targetParent >= 0 : targetParent < 0 ||
                !source[bone.Parent].Name.Equals(target[targetParent].Name, StringComparison.OrdinalIgnoreCase))
                throw Invalid($"目标骨 {bone.Name} 的父级与服装不匹配。");
            if (Vector3.DistanceSquared(MetaHumanPosition(bodyBind.Translation), target[found].BindMeters.Translation) > .0001f * .0001f)
                throw Invalid($"目标骨 {bone.Name} 与 UE 领导身体的参考关节位置不匹配。");
            if (!Matrix4x4.Invert(bone.OutfitBindCm, out var inverseOutfit))
                throw Invalid($"服装骨 {bone.Name} 的参考绑定不可逆。");
            // Outfit and leader share UE bone-local conventions. Cancel that convention
            // before applying the local DNA skin delta, which is already in preview axes.
            var correction = ToMeters(inverseOutfit * bodyBind);
            if (!IsFiniteAffine(correction))
                throw Invalid($"服装骨 {bone.Name} 的绑定校正无效。");
            indices[index] = found;
            corrections[index] = correction;
        }
        return new(indices, corrections);
    }

    private static Matrix4x4 ToMeters(Matrix4x4 unreal) => MetaHumanMetersToUnrealCm * unreal * UnrealCmToMetaHumanMeters;

    private static bool IsFiniteAffine(Matrix4x4 matrix)
    {
        float determinant = MathF.Abs(matrix.GetDeterminant());
        return float.IsFinite(determinant) && determinant is >= 1e-6f and <= 1e6f &&
            MathF.Abs(matrix.M14) <= 1e-5f && MathF.Abs(matrix.M24) <= 1e-5f && MathF.Abs(matrix.M34) <= 1e-5f &&
            MathF.Abs(matrix.M44 - 1) <= 1e-5f && Finite(matrix.Translation, 100) &&
            Finite(new Vector3(matrix.M11, matrix.M12, matrix.M13), 100) && Finite(new Vector3(matrix.M21, matrix.M22, matrix.M23), 100) &&
            Finite(new Vector3(matrix.M31, matrix.M32, matrix.M33), 100);
    }
}
