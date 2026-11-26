using System.Numerics;

namespace HumanDuck;

// Metadata from the scene that was actually submitted to DX12, after visibility and material preparation.
internal sealed record ViewportRenderStatus(int Triangles, bool HeadMesh, bool BodyMesh, int? HeadLod, int? BodyLod,
    bool HasBlendShapes, MaterialOverrides? Maps, ViewportSurfaceUsage Surface)
{
    internal int NativeOutfitSections { get; init; }

    internal static ViewportRenderStatus FromScene(Scene scene, ViewportSurfaceUsage surface)
    {
        var head = scene.FaceRig;
        var body = scene.BodyRig;
        return new(scene.Indices.Length / 3,
            head is not null || HasDnaMesh(scene, "head_lod"),
            body is not null || HasDnaMesh(scene, "body_lod"),
            head?.Lod, body?.Lod, head?.HasBlendShapes == true, scene.MaterialMaps, surface)
        {
            NativeOutfitSections = scene.Parts.Count(part => part.NativeOutfit is not null)
        };
    }

    internal string Describe(bool fusion, ViewportAppearance appearance, ViewportPresentedRendering? rendering = null)
    {
        bool bound = HeadLod.HasValue || BodyLod.HasValue;
        bool usesSkin = appearance is ViewportAppearance.Skin or ViewportAppearance.Unlit or ViewportAppearance.Normals;
        string source = !usesSkin ? "当前模式使用网格" : Surface.HasUserMaps ? "用户覆盖 · 本地预览" :
            HeadMesh || BodyMesh ? "本地预览" : "网格预览";
        var lines = new List<string>(11) { "人物状态", $"贴图来源 · {source}" };
        if (usesSkin && HeadMesh)
            AddSkin(lines, "头部", Surface.Head, Maps?.Face);
        if (usesSkin && BodyMesh)
            AddSkin(lines, "身体", Surface.Body, Maps?.Body);
        if (usesSkin && Surface.ExpressionSlots != 0)
            lines.Add($"表情贴图 · {BitOperations.PopCount((uint)Surface.ExpressionSlots)} 张");
        if (usesSkin && Surface.LocalColorMask)
            lines.Add("肤色蒙版 · 本机 UV");

        string rig = HeadLod.HasValue
            ? BodyLod.HasValue ? "头身绑定" : "头部绑定"
            : BodyLod.HasValue ? "身体绑定" : HeadMesh || BodyMesh ? "几何预览" : "静态模型";
        if (bound)
            rig += HasBlendShapes ? " · 骨骼与形变" : " · 骨骼";
        else if (fusion)
            rig += " · 融合";
        lines.Add($"绑定 · {rig}");

        string lod = HeadLod.HasValue
            ? BodyLod.HasValue && BodyLod != HeadLod ? $"头 LOD {HeadLod} / 身 LOD {BodyLod} · " : $"LOD {HeadLod} · "
            : BodyLod.HasValue ? $"LOD {BodyLod} · " : "";
        lines.Add($"网格 · {lod}{Triangles:N0} 三角面");
        var diagnostic = appearance switch
        {
            ViewportAppearance.Unlit or ViewportAppearance.UnlitClay or ViewportAppearance.UnlitTopology => "无光照",
            ViewportAppearance.Normals or ViewportAppearance.NormalsGeometry => "世界法线",
            ViewportAppearance.Wireframe => "线框",
            _ => null
        };
        if (diagnostic is not null)
            lines.Add($"诊断 · {diagnostic}");
        if (rendering is { } presented)
        {
            string resolution = presented.Scene == presented.Output && presented.Requested.Percent != 100
                ? $"{presented.Requested.Percent}% → 100%" : $"{presented.Requested.Percent}%";
            lines.Add($"渲染 · {resolution} · {presented.Scene.Width}×{presented.Scene.Height}");
            if (presented.ShadowCasterCount != 0)
                lines.Add($"直射阴影 · {presented.ShadowCasterCount} 盏灯");
        }
        return string.Join('\n', lines);
    }

    private static void AddSkin(List<string> lines, string name, ViewportSkinUsage use, MaterialRegionMaps? maps)
    {
        var detail = use.MicroNormal || use.MicroCavity ? SkinMicroDetail.Current : null;
        string color = Size(1, maps?.BaseColor, "材质");
        string normal = Size(2, maps?.Normal, detail?.Normal is { } micro && use.MicroNormal
            ? $"微法线 {Dimensions(micro)}" : "网格");
        string roughness = Size(4, maps?.Roughness, "材质");
        string cavity = Size(SurfaceRendering.CavityChannel, maps?.Cavity,
            detail?.Cavity is { } stock && use.MicroCavity ? $"微凹隙 {Dimensions(stock)}" : "—");
        lines.Add($"{name} · 颜色 {color} · 法线 {normal}");
        lines.Add($"　　　粗糙 {roughness} · 凹隙 {cavity}");

        string Size(int channel, MaterialTexture? texture, string fallback) =>
            (use.UserChannels & channel) != 0 && texture is not null ? Dimensions(texture) : fallback;
    }

    private static string Dimensions(MaterialTexture texture) => $"{texture.Width}×{texture.Height}";

    private static bool HasDnaMesh(Scene scene, string prefix) => scene.Parts.Any(part =>
        part.Material.Equals("DNA", StringComparison.OrdinalIgnoreCase) &&
        part.Node.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
}
