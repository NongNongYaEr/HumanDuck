using System.Text.Json;

namespace HumanDuck;

internal sealed partial class MainForm
{
    private MaterialOverrides? embeddedTextureBaseline, embeddedRenderedTextures;
    private (SurfaceAppearance? Surface, MouthAppearance? Mouth)? embeddedRenderedAppearance;
    private readonly WardrobeLayer?[] embeddedLocalWardrobeLayers = new WardrobeLayer?[6];
    private (int Replace, int Visible)? embeddedLocalWardrobeVisibility;
    private (int Variant, WardrobeChoice? Choice)? embeddedScalpStyle;

    private bool EmbeddedSupportsAppearanceDrafts => embeddedLibrary is { SetAppearance: not null, SetMaterialTexture: not null };
    private bool KeepEmbeddedAppearanceCommit => EmbeddedCharacterMatches && EmbeddedSupportsAppearanceDrafts;

    private unsafe void SyncEmbeddedAppearance(EmbeddedLibrary engine)
    {
        if (!EmbeddedCharacterMatches || dna is not { } head ||
            engine is not { SetAppearance: { } setAppearance, SetMaterialTexture: { } setTexture })
            return;
        embeddedTextureBaseline ??= head.MaterialMaps ?? MaterialOverrides.Empty;
        embeddedRenderedTextures ??= embeddedTextureBaseline;
        var maps = textureEditor?.State ?? surfaceEditor?.Displayed?.Maps ?? head.MaterialMaps ?? MaterialOverrides.Empty;
        var wardrobe = wardrobeEditor?.Rendered ?? head.WardrobeAppearance;
        var editedMouth = (mouthEditor?.Rendered ?? mouthEditor?.State)?.Appearance ?? surfaceEditor?.Displayed?.Mouth ?? head.Appearance;
        SyncEmbeddedEyelashes(engine, editedMouth, wardrobe?.AuthoredGrooms?.Eyelashes is not null);
        var mouth = UnrealCharacterPackage.AuthoredLashAppearance(editedMouth,
            HasEmbeddedLashSelection(editedMouth)
                ? UnrealCharacterPackage.ApplyAuthoredLashVariant(wardrobe?.AuthoredGrooms, editedMouth)
                : wardrobe?.AuthoredGrooms);
        var current = (surfaceEditor?.Rendered ?? head.SurfaceAppearance, mouth);
        bool mapsChanged = maps != embeddedRenderedTextures;
        if (mapsChanged)
        {
            for (int i = 0; i < MaterialOverrides.Slots.Length; i++)
            {
                var (_, region, kind) = MaterialOverrides.Slots[i];
                var next = Active(maps, region, kind);
                var previous = Active(embeddedRenderedTextures, region, kind);
                if (SameImage(next, previous))
                    continue;
                int mode = SameImage(next, Active(embeddedTextureBaseline, region, kind)) ? 0 : next is null ? 1 : 2;
                var bytes = mode == 2 ? next!.Rgba : null;
                int visibility = kind == MaterialTextureKind.Cavity && mode == 2 &&
                    next!.CavityEncoding == MaterialCavityEncoding.Visibility ? 1 : 0;
                fixed (byte* data = bytes)
                    EmbeddedLibrary.Check(engine.SetMaterialTextureWithEncoding is { } encoded
                        ? encoded(i, mode, next?.Width ?? 0, next?.Height ?? 0, data, bytes?.Length ?? 0, visibility)
                        : setTexture(i, mode, next?.Width ?? 0, next?.Height ?? 0, data, bytes?.Length ?? 0),
                        "HumanDuckEmbedded_SetTexture");
            }
        }
        if (mapsChanged || embeddedRenderedAppearance != current)
        {
            string json = UnrealCharacterPackage.LiveAppearance(current.Item2, current.Item1, maps).GetRawText();
            EmbeddedLibrary.Check(setAppearance(json, json.Length), "HumanDuckEmbedded_SetAppearance");
            embeddedRenderedAppearance = current;
            embeddedRenderedTextures = maps;
            if (textureEditor is not null && EmbeddedTextureDiagnostic() is { } warning)
                textureOverridePanel.SetStatus(warning, error: true);
        }

        static MaterialTexture? Active(MaterialOverrides maps, MaterialTextureRegion region, MaterialTextureKind kind) =>
            (region == MaterialTextureRegion.FaceExpression ? maps.ExpressionEnabled : maps.Enabled) ? maps.Get(region, kind) : null;

        static bool SameImage(MaterialTexture? a, MaterialTexture? b) =>
            ReferenceEquals(a, b) || a is not null && b is not null && a.Sha256 == b.Sha256 && a.CavityEncoding == b.CavityEncoding;
    }

    private string? EmbeddedTextureDiagnostic()
    {
        int mask = embeddedLibrary?.GetUnboundTextures?.Invoke() ?? 0;
        if (mask <= 0)
            return null;
        string[] names = ["头部底色", "头部法线", "头部粗糙度", "身体底色", "身体法线", "身体粗糙度",
            "CM1", "CM2", "CM3", "WM1", "WM2", "WM3", "头部凹隙", "身体凹隙"];
        return "当前 UE 细节等级未绑定 · " + string.Join("、", names.Where((_, index) => (mask & (1 << index)) != 0));
    }

    private string? EmbeddedAppearanceDiagnostic()
    {
        int missing = embeddedLibrary?.GetUnboundAppearance?.Invoke() ?? 0;
        if (missing <= 0)
            return null;
        string[] layers = ["妆容", "雀斑", "局部肤色", "身体纹理细节"];
        return "UE 材质无法显示 · " + string.Join("、", layers.Where((_, index) => (missing & (1 << index)) != 0));
    }

    private static WardrobeAppearance EmbeddedScalpSelection(WardrobeAppearance staged, WardrobeAppearance current) =>
        staged with { Hair = current.Hair, AuthoredGrooms = current.AuthoredGrooms };

    private bool EmbeddedLocalWardrobeCanPresent(WardrobeAppearance current)
    {
        if (embeddedLibrary is not { SetLocalMesh: not null, SetLocalMeshVisibility: not null } ||
            embeddedScalpBaseline is not { } staged || current.WornUnrealOutfit != staged.WornUnrealOutfit ||
            current.AuthoredGrooms?.Items().Any(item => staged.AuthoredGrooms?[item.Slot] != item.Link &&
                (item.Slot != AuthoredGroomSlot.Hair ||
                    !TryEmbeddedScalpWardrobe(staged, EmbeddedScalpSelection(staged, current), out _))) == true)
            return false;
        return current.Hair?.Groom is null || current.Hair?.Groom == staged.Hair?.Groom;
    }

    private unsafe void SyncEmbeddedLocalWardrobe(EmbeddedLibrary engine)
    {
        if (!EmbeddedCharacterMatches || embeddedScalpBaseline is not { } staged ||
            engine is not { SetLocalMesh: { } setMesh, SetLocalMeshVisibility: { } setVisibility } ||
            worker?.VisibleScene is not { } visible || uploading)
            return;
        var current = wardrobeEditor?.Rendered ?? dna?.WardrobeAppearance ?? WardrobeAppearance.Empty;
        bool scalp = TryEmbeddedScalpWardrobe(staged, EmbeddedScalpSelection(staged, current), out int variant);
        if (engine.SetScalpGroomStyle is { } setStyle && scalp && variant >= 0 && embeddedScalpStyle != (variant, current.Hair))
        {
            var original = variant == 0 ? staged.Hair :
                WardrobeCatalog.For(WardrobeSlot.Hair).Single(item => item.Id == "long-straight").Choice;
            string json = DescribeEmbeddedScalpStyle(original, current.Hair);
            EmbeddedLibrary.Check(setStyle(json, json.Length), "HumanDuckEmbedded_SetScalpGroomStyle");
            embeddedScalpStyle = (variant, current.Hair);
        }
        int replace = 0, show = 0;
        if (EmbeddedLocalWardrobeCanPresent(current))
        {
            foreach (var slot in Enum.GetValues<WardrobeSlot>())
            {
                if ((slot == WardrobeSlot.Hair && scalp) || current[slot] == staged[slot])
                    continue;
                int index = (int)slot;
                int bit = 1 << index;
                replace |= bit;
                bool enabled = SculptQuickClay
                    ? slot == WardrobeSlot.Hair && sculptHairVisible || slot == WardrobeSlot.Eyebrows && sculptBrowsVisible
                    : EffectiveWardrobeVisibility.HasFlag(slot.UsesBody() ? ViewportWardrobeVisibility.Clothing : ViewportWardrobeVisibility.Grooms)
                        && (!slot.UsesBody() || embeddedShapeIncludesGarments);
                if (slot.IsFacialFiber())
                {
                    AuthoredGroomSlot groomSlot = slot switch
                    {
                        WardrobeSlot.Eyebrows => AuthoredGroomSlot.Eyebrows,
                        WardrobeSlot.Beard => AuthoredGroomSlot.Beard,
                        _ => AuthoredGroomSlot.PeachFuzz
                    };
                    if (current.AuthoredGrooms?[groomSlot] is not null || embeddedHiddenGrooms.Contains(groomSlot))
                        continue;
                }
                else if (slot == WardrobeSlot.Hair && embeddedHiddenGrooms.Contains(AuthoredGroomSlot.Hair))
                    continue;

                var layer = visible.WardrobeLayers.FirstOrDefault(value => value.Piece.Slot == slot);
                if (layer is null || current[slot] is null || !enabled)
                    continue;
                if (!ReferenceEquals(embeddedLocalWardrobeLayers[index], layer))
                {
                    var piece = layer.Piece;
                    var posed = new Vertex[piece.Vertices.Length];
                    for (int i = 0; i < posed.Length; i++)
                        posed[i] = WardrobeRendering.Pose(piece.Vertices[i], piece.Weights[i], layer.Palette);
                    var vertices = BuildEmbeddedLocalVertices(posed);
                    fixed (EmbeddedLibrary.LocalMeshVertex* vertexData = vertices)
                    fixed (uint* indexData = piece.Indices)
                        EmbeddedLibrary.Check(setMesh(index, vertexData, vertices.Length, indexData, piece.Indices.Length),
                            "HumanDuckEmbedded_SetLocalMesh");
                    embeddedLocalWardrobeLayers[index] = layer;
                }
                show |= bit;
            }
        }
        for (int i = 0; i < embeddedLocalWardrobeLayers.Length; i++)
        {
            if ((replace & (1 << i)) != 0 || embeddedLocalWardrobeLayers[i] is null)
                continue;
            EmbeddedLibrary.Check(setMesh(i, null, 0, null, 0), "HumanDuckEmbedded_SetLocalMesh");
            embeddedLocalWardrobeLayers[i] = null;
        }
        if (embeddedLocalWardrobeVisibility != (replace, show))
        {
            EmbeddedLibrary.Check(setVisibility(replace, show), "HumanDuckEmbedded_SetLocalMeshVisibility");
            embeddedLocalWardrobeVisibility = (replace, show);
        }
    }

    private static EmbeddedLibrary.LocalMeshVertex[] BuildEmbeddedLocalVertices(Vertex[] vertices)
    {
        var mapped = new EmbeddedLibrary.LocalMeshVertex[vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
            mapped[i] = MapEmbeddedVertex(vertices[i]);
        return mapped;
    }

    private static EmbeddedLibrary.LocalMeshVertex MapEmbeddedVertex(Vertex vertex)
    {
        var position = NativeOutfitPreview.MetaHumanNormal(vertex.Position) * 100;
        var normal = NativeOutfitPreview.MetaHumanNormal(vertex.Normal);
        return new(position.X, position.Y, position.Z, normal.X, normal.Y, normal.Z, vertex.Color.X, vertex.Color.Y, vertex.Color.Z);
    }

    private static string DescribeEmbeddedScalpStyle(WardrobeChoice? original, WardrobeChoice? current)
    {
        if (current is null || current == original)
            return "{}";
        var basis = current.HairBase;
        var dye = basis?.DyeColor ?? (current.Color != original?.Color ? current.Color : null);
        return JsonSerializer.Serialize(new
        {
            basis,
            dye = dye is { } c ? new { x = c.X, y = c.Y, z = c.Z } : null,
            ombre = current.Ombre is { } o ? new
            {
                color = new { x = o.Color.X, y = o.Color.Y, z = o.Color.Z },
                enabled = o.Enabled ? 1 : 0, shift = o.Shift, contrast = o.Contrast, intensity = o.Intensity
            } : null,
            highlights = current.Highlights is { } h ? new
            {
                color = new { x = h.Color.X, y = h.Color.Y, z = h.Color.Z },
                enabled = h.Enabled ? 1 : 0, melanin = h.Melanin, redness = h.Redness, blending = h.Blending,
                intensity = h.Intensity, variation = (int)h.Variation
            } : null
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }
}
