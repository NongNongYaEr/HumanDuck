using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal static class UnrealCharacterPackage
{
    internal const string Extension = ".hdue";
    private const int WardrobeLimit = 96 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        IncludeFields = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal static void Write(string path, string name, DnaDocument head, DnaDocument body, Func<string> scratch,
        CancellationToken token, IProgress<ImportProgress> progress, MouthAppearance? appearance = null,
        SurfaceAppearance? surface = null, bool nativeFacialGrooms = false, MouthAppearance? authoredLashAppearance = null)
    {
        appearance ??= head.Appearance;
        authoredLashAppearance ??= appearance;
        surface ??= head.SurfaceAppearance;
        if (appearance is { IsValid: false } || authoredLashAppearance is { IsValid: false })
            throw new InvalidDataException("牙齿或睫毛外观参数超出范围。");
        if (surface is { IsValid: false })
            throw new InvalidDataException("皮肤、眼睛或妆容外观参数超出范围。");
        var instances = head.MaterialInstances;
        if (instances is { IsValid: false })
            throw new InvalidDataException("UE 材质实例关联无效。");
        string target = Path.GetFullPath(path);
        if (!string.Equals(Path.GetExtension(target), Extension, StringComparison.OrdinalIgnoreCase))
            throw new IOException("UE 角色包的扩展名应为 .hdue。");
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".humanduck-{Guid.NewGuid():N}.tmp");
        try
        {
            token.ThrowIfCancellationRequested();
            using (var stream = new FileStream(temporary, FileMode.CreateNew))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                string headHash = AddDna("head.dna", head, 15, "打包头部 DNA");
                string bodyHash = AddDna("body.dna", body, 60, "打包身体 DNA");
                string? wardrobeHash = null;
                int? wardrobeVersion = null;
                var authored = ApplyAuthoredLashVariant(head.WardrobeAppearance?.AuthoredGrooms, authoredLashAppearance);
                var hair = authored?.Hair is null ? head.WardrobeAppearance?.Hair : null;
                var outfit = head.WardrobeAppearance?.WornUnrealOutfit;
                var groom = DescribeGroom(hair);
                var (authoredHairStyle, authoredLashStyle) = DescribeAuthoredStyles(head.WardrobeAppearance, authored, authoredLashAppearance);
                if (head.WardrobeAppearance is { IsEmpty: false } || authored is { IsEmpty: false })
                {
                    var wardrobe = head.WardrobeAppearance ?? WardrobeAppearance.Empty;
                    progress.Report(new(80, "打包衣橱网格和服饰蒙皮"));
                    wardrobe.ValidateAssets(token);
                    WardrobePiece[] pieces =
                    [
                        .. WardrobeBuild.Face(head, wardrobe, token, includeHair: groom is null && authored?.Hair is null)
                            .Where(piece => authored?.Replaces(piece.Slot) != true),
                        .. (outfit is null ? WardrobeBuild.Body(body, wardrobe, token) : [])
                    ];
                    if (pieces.Length > 0 || authored is { IsEmpty: false })
                    {
                        int format = WardrobeFormat(pieces, nativeFacialGrooms, authored, authoredHairStyle ?? authoredLashStyle);
                        wardrobeVersion = format > 1 ? format : null;
                        using var data = WriteWardrobe(pieces, wardrobeVersion ?? 1, nativeFacialGrooms,
                            authored, authoredHairStyle, authoredLashStyle, token);
                        wardrobeHash = Convert.ToHexString(SHA256.HashData(data.GetBuffer().AsSpan(0, (int)data.Length)));
                        using var output = archive.CreateEntry("wardrobe.json", CompressionLevel.Fastest).Open();
                        data.Position = 0;
                        FitProject.Copy(data, output, data.Length, token);
                    }
                }
                string? textureHash = null;
                if (head.MaterialMaps is { IsEmpty: false } maps)
                {
                    progress.Report(new(88, "打包本地材质贴图"));
                    textureHash = MaterialTextureArchive.Write(archive, maps, token);
                }
                using var manifest = archive.CreateEntry("character.json").Open();
                var look = DescribeAppearance(AuthoredLashAppearance(appearance, authored) ?? MouthAppearance.Default,
                    surface, head.MaterialMaps);
                bool cloth = outfit?.AuthoredCloth == true;
                bool hasHairMaterial = wardrobeVersion == 4 || (groom is not null && hair?.HairBase is not null);
                bool hasEyePalette = UsesEyePalette(surface?.LeftEye) || UsesEyePalette(surface?.RightEye);
                var paletteOverrides = DescribeOutfitPalette(outfit);
                int version = paletteOverrides is not null ? 12 : outfit?.Fitting?.NormalizeSkinWeights is not null ? 11 :
                    outfit?.Fitting?.ResizeUVs is not null ? 10 :
                    outfit?.Fitting?.CustomRegionResizing is not null ? 9 :
                    outfit?.Fitting?.ClampSkinWeights is not null ? 8 :
                    outfit?.Fitting?.HammerSkinWeights is not null ? 7 :
                    outfit?.Fitting is not null ? 6 : outfit?.PruneSkinWeights is not null ? 5 :
                    hasHairMaterial || hasEyePalette ? 4 : instances is not null ? 3 : cloth ? 2 : 1;
                JsonSerializer.Serialize(manifest, new { version, name, head_sha256 = headHash, body_sha256 = bodyHash,
                    look.mouth_appearance, look.lash_pigment, look.surface_appearance, wardrobe_sha256 = wardrobeHash,
                    wardrobe_version = wardrobeVersion,
                    material_texture_sha256 = textureHash, groom_asset = groom,
                    outfit_asset = cloth || outfit is null ? null : new { outfit.Asset, outfit.SourceSize, outfit.PruneSkinWeights },
                    outfit_fitting = outfit?.Fitting, outfit_palette = paletteOverrides,
                    cloth_asset = cloth ? new { asset = outfit!.Asset } : null, material_instances = instances }, JsonOptions);

                string AddDna(string entry, DnaDocument document, int percent, string stage)
                {
                    progress.Report(new(percent, stage));
                    string staged = scratch();
                    try
                    {
                        document.Export(staged, token);
                        using var input = File.OpenRead(staged);
                        using var output = archive.CreateEntry(entry, CompressionLevel.Fastest).Open();
                        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        var buffer = new byte[128 * 1024];
                        int count;
                        while ((count = input.Read(buffer)) > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            hash.AppendData(buffer, 0, count);
                            output.Write(buffer, 0, count);
                        }
                        return Convert.ToHexString(hash.GetHashAndReset());
                    }
                    finally { DnaDocument.DeleteScratch(staged); }
                }
            }
            progress.Report(new(95, "保存 UE 角色包"));
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
        }
        finally { DnaDocument.DeleteScratch(temporary); }
    }

    internal static void WriteLiveWardrobe(Stream output, long revision, Scene scene, WardrobeAppearance appearance,
        bool restore, bool nativeFacialGrooms, CancellationToken token)
    {
        var outfit = appearance.WornUnrealOutfit;
        var authored = restore ? null : ApplyAuthoredLashVariant(appearance.AuthoredGrooms, scene.Appearance);
        var groom = DescribeGroom(authored?.Hair is null ? appearance.Hair : null);
        var (authoredHairStyle, authoredLashStyle) = DescribeAuthoredStyles(appearance, authored, scene.Appearance);
        WardrobePiece[] pieces = restore ? [] : scene.WardrobeLayers.Select(layer => layer.Piece)
            .Where(piece => appearance[piece.Slot] is not null && (piece.Slot != WardrobeSlot.Hair || groom is null) &&
                (!piece.Slot.UsesBody() || outfit is null) && authored?.Replaces(piece.Slot) != true).ToArray();
        using var data = pieces.Length > 0 || authored is { IsEmpty: false }
            ? WriteWardrobe(pieces, WardrobeFormat(pieces, nativeFacialGrooms, authored, authoredHairStyle ?? authoredLashStyle),
                nativeFacialGrooms, authored, authoredHairStyle, authoredLashStyle, token) : null;
        using var document = data is not null ? JsonDocument.Parse(data.GetBuffer().AsMemory(0, (int)data.Length)) : null;
        bool cloth = outfit?.AuthoredCloth == true;
        JsonSerializer.Serialize(output, new
        {
            schema_version = 1, revision, restore_assembled = restore,
            wardrobe = document?.RootElement,
            groom_asset = restore ? null : groom,
            outfit_asset = restore || cloth || outfit is null ? null : new { outfit.Asset, outfit.SourceSize, outfit.PruneSkinWeights },
            outfit_fitting = restore ? null : outfit?.Fitting,
            outfit_palette = restore ? null : DescribeOutfitPalette(outfit),
            cloth_asset = !restore && cloth ? new { asset = outfit!.Asset } : null
        }, JsonOptions);
    }

    private static int WardrobeFormat(WardrobePiece[] pieces, bool nativeFacialGrooms, AuthoredGroomWardrobe? authored,
        GroomStylePayload? authoredStyle) =>
        authoredStyle is not null ? 6 : authored is { IsEmpty: false } ? 5 :
        pieces.Any(piece => piece.FiberRoughness.HasValue) ? 4 :
        pieces.Any(piece => piece.Slot.IsFacialFiber()) ? nativeFacialGrooms ? 3 : 2 : 1;

    internal static MouthAppearance? AuthoredLashAppearance(MouthAppearance? mouth, AuthoredGroomWardrobe? authored) =>
        authored?.Eyelashes is not null && mouth is not null && mouth != MouthAppearance.Default
            ? mouth with { LashesEnabled = false } : mouth;

    internal static AuthoredGroomWardrobe? ApplyAuthoredLashVariant(AuthoredGroomWardrobe? authored, MouthAppearance? appearance)
    {
        if (appearance is not { LashStyleOverride: true })
            return authored;
        string? suffix = appearance.HasExplicitLashes ? EyelashAssetSuffix(appearance.LashStyle) : null;
        if (suffix is null)
            return authored is null ? null : authored with { Eyelashes = null };
        const string root = "/MetaHumanCharacter/Optional/Grooms";
        string name = "Eyelashes_" + suffix;
        return (authored ?? AuthoredGroomWardrobe.Empty) with { Eyelashes = new($"{root}/GroomAssets/Eyelashes/{name}/{name}.{name}",
            Binding: $"{root}/Bindings/Eyelashes/{name}_Binding.{name}_Binding") };
    }

    internal static LashStyle AuthoredLashStyle(AuthoredGroomWardrobe? authored)
    {
        if (authored?.Eyelashes is not { } lashes)
            return LashStyle.None;
        foreach (var style in Enum.GetValues<LashStyle>())
            if (EyelashAssetSuffix(style) is { } suffix &&
                lashes.Groom.Contains("Eyelashes_" + suffix, StringComparison.OrdinalIgnoreCase))
                return style;
        return LashStyle.None;
    }

    private static string? EyelashAssetSuffix(LashStyle style) => style switch
    {
        LashStyle.ShortSparse => "S_Sparse",
        LashStyle.ShortFine => "S_Fine",
        LashStyle.ShortThin => "S_Thin",
        LashStyle.LongSlightCurl => "L_SlightCurl",
        LashStyle.LongCurl => "L_Curl",
        LashStyle.LongThickCurl => "L_ThickCurl",
        _ => null
    };

    private sealed record GroomStylePayload(float[]? hair_color, object? hair_base, object? ombre, object? highlights);

    private static (GroomStylePayload? Hair, GroomStylePayload? Lashes) DescribeAuthoredStyles(
        WardrobeAppearance? wardrobe, AuthoredGroomWardrobe? authored, MouthAppearance? mouth)
    {
        var baseline = MouthAppearance.Default;
        GroomStylePayload? lashes = authored?.Eyelashes is not null && mouth is not null &&
            (mouth.LashDyeColor != baseline.LashDyeColor || mouth.LashRoughness != baseline.LashRoughness ||
                mouth.LashMelanin != baseline.LashMelanin || mouth.LashRedness != baseline.LashRedness)
            ? new(null, new { melanin = mouth.LashMelanin, redness = mouth.LashRedness,
                roughness = mouth.LashRoughness, dye_color = Rgb(mouth.LashDyeColor) }, null, null)
            : null;
        return (DescribeAuthoredHairStyle(wardrobe, authored), lashes);
    }

    private static GroomStylePayload? DescribeAuthoredHairStyle(WardrobeAppearance? wardrobe, AuthoredGroomWardrobe? authored)
    {
        if (authored?.Hair is null || wardrobe?.Hair is not { } hair)
            return null;
        var original = WardrobeCatalog.For(WardrobeSlot.Hair).SingleOrDefault(entry => entry.Id == hair.Style)?.Choice;
        var style = DescribeGroomStyle(hair, includeColor: original is null || original.Color != hair.Color);
        return style is { hair_color: null, hair_base: null, ombre: null, highlights: null } ? null : style;
    }

    private static object? DescribeGroom(WardrobeChoice? hair)
    {
        if (hair?.Groom is not { } link)
            return null;
        var style = DescribeGroomStyle(hair, includeColor: true);
        return new { groom = link.Groom, source_mesh = link.SourceMesh, matching_section = link.MatchingSection,
            style.hair_color, style.hair_base, style.ombre, style.highlights };
    }

    private static GroomStylePayload DescribeGroomStyle(WardrobeChoice hair, bool includeColor) => new(
        includeColor ? Rgb(hair.Color) : null,
        hair.HairBase is { } basis ? new
        {
            basis.Melanin, basis.Redness, basis.Roughness, basis.Whiteness, basis.Lightness,
            dye_color = basis.DyeColor is { } dye ? Rgb(dye) : null
        } : null,
        hair.Ombre is { } gradient ? new
        {
            enabled = gradient.Enabled,
            color = Rgb(gradient.Color),
            shift = gradient.Shift,
            contrast = gradient.Contrast,
            intensity = gradient.Intensity
        } : null,
        hair.Highlights is { } highlight ? new
        {
            enabled = highlight.Enabled,
            color = Rgb(highlight.Color),
            melanin = highlight.Melanin,
            redness = highlight.Redness,
            blending = highlight.Blending,
            intensity = highlight.Intensity,
            variation = (int)highlight.Variation
        } : null);

    private static object? DescribeOutfitPalette(UnrealOutfitAsset? outfit)
    {
        var palette = outfit?.Palette;
        var colors = palette?.Colors.Where(row => row.Override.HasValue).Select(row =>
        {
            var value = row.Override!.Value;
            return new { row.Id, row.Slot, row.Parameter, color = new[] { value.X, value.Y, value.Z, value.W } };
        }).ToArray();
        return colors is { Length: > 0 } ? new { palette!.WardrobeItem, overrides = colors } : null;
    }

    private sealed record AppearancePayload(object? mouth_appearance, object? lash_pigment, object? surface_appearance);

    internal static JsonElement LiveAppearance(MouthAppearance? mouth, SurfaceAppearance? surface, MaterialOverrides? maps = null) =>
        JsonSerializer.SerializeToElement(DescribeAppearance(mouth ?? MouthAppearance.Default, surface, maps), JsonOptions);

    private static AppearancePayload DescribeAppearance(MouthAppearance appearance, SurfaceAppearance? surface, MaterialOverrides? maps)
    {
        object? mouth = appearance == MouthAppearance.Default ? null : new
        {
            teeth_color = Rgb(appearance.TeethColor),
            gum_color = Rgb(appearance.GumColor),
            plaque_color = Rgb(appearance.PlaqueColor),
            plaque_amount = appearance.PlaqueAmount,
            lash_style = (int)appearance.LashStyle,
            lashes_enabled = appearance.LashesEnabled,
            lash_dye_color = Rgb(appearance.EffectiveLashColor),
            lash_roughness = appearance.LashRoughness
        };
        object? pigment = appearance.LashMelanin != 0 || appearance.LashRedness != 0 ? new
        {
            dye_color = Rgb(appearance.LashDyeColor),
            melanin = appearance.LashMelanin,
            redness = appearance.LashRedness
        } : null;
        var (toneTarget, toneSource) = MaterialSkinTone.Read(surface?.Skin, maps);
        object? skin = surface is null || surface == SurfaceAppearance.Default ? null : new
        {
            skin = surface.Skin,
            skin_multiplier = surface.Skin?.ToneMultiplier,
            skin_target = toneTarget,
            skin_source = toneSource,
            left_eye = surface.LeftEye,
            right_eye = surface.RightEye,
            makeup = surface.Makeup?.VisibleLayers
        };
        return new(mouth, pigment, skin);
    }

    private static float[] Rgb(Vector3 value) => [value.X, value.Y, value.Z];

    private static bool UsesEyePalette(EyeAppearance? eye) => eye is not null &&
        (eye.PrimaryPaletteUv.HasValue || eye.SecondaryPaletteUv.HasValue ||
            eye.Tint.X > 1 || eye.Tint.Y > 1 || eye.Tint.Z > 1);

    private static MemoryStream WriteWardrobe(WardrobePiece[] pieces, int version, bool nativeFacialGrooms,
        AuthoredGroomWardrobe? authored, GroomStylePayload? authoredHairStyle, GroomStylePayload? authoredLashStyle,
        CancellationToken token)
    {
        if (pieces.Length > 6 || pieces.Length == 0 && authored is not { IsEmpty: false } ||
            pieces.Select(piece => piece.Slot).Distinct().Count() != pieces.Length || authored?.IsValid == false)
            throw new InvalidDataException("衣橱导出缺少有效服饰。");
        var data = new MemoryStream();
        try
        {
            using var json = new Utf8JsonWriter(data);
            json.WriteStartObject();
            json.WriteNumber("version", version);
            json.WriteStartArray("items");
            if (authored is not null)
            {
                foreach (var (slot, link) in authored.Items())
                {
                    token.ThrowIfCancellationRequested();
                    json.WriteStartObject();
                    json.WriteString("slot", slot.ToString().ToLowerInvariant());
                    json.WriteString("name", link.Groom[(link.Groom.LastIndexOf('.') + 1)..]);
                    json.WritePropertyName("authored_groom");
                    JsonSerializer.Serialize(json, link, JsonOptions);
                    var style = slot switch
                    {
                        AuthoredGroomSlot.Hair => authoredHairStyle,
                        AuthoredGroomSlot.Eyelashes => authoredLashStyle,
                        _ => null
                    };
                    if (style is not null)
                    {
                        json.WritePropertyName("groom_style");
                        JsonSerializer.Serialize(json, style, JsonOptions);
                    }
                    json.WriteEndObject();
                }
            }
            foreach (var piece in pieces)
            {
                token.ThrowIfCancellationRequested();
                json.WriteStartObject();
                json.WriteString("slot", piece.Slot.ToString().ToLowerInvariant());
                json.WriteString("name", piece.Name);
                if (piece.FiberRoughness is { } roughness)
                {
                    if (version < 4 || piece.Slot.UsesBody() || roughness is not (>= 0 and <= 1))
                        throw new InvalidDataException("毛发材质粗糙度超出 UE 角色包支持范围。");
                    json.WriteNumber("fiber_roughness", roughness);
                }
                if (nativeFacialGrooms && piece.Slot.IsFacialFiber())
                    WriteGroomStrands(json, piece, token);
                else
                    WriteMesh();
                json.WriteStartArray("rig_witness");
                string[] witness = piece.Slot.UsesBody()
                    ? ["head", "pelvis", "upperarm_l", "upperarm_r", "hand_l", "hand_r", "foot_l", "foot_r"]
                    : ["head", "neck_01", "neck_02", "FACIAL_C_Jaw", "FACIAL_L_Eye", "FACIAL_R_Eye", "FACIAL_C_Nose"];
                foreach (var joint in piece.Skeleton.Where(joint => witness.Contains(joint.Name, StringComparer.OrdinalIgnoreCase)))
                {
                    var bind = joint.NeutralWorld;
                    json.WriteStartArray();
                    json.WriteStringValue(joint.Name);
                    json.WriteNumberValue(bind[12]);
                    json.WriteNumberValue(bind[13]);
                    json.WriteNumberValue(bind[14]);
                    json.WriteEndArray();
                }
                json.WriteEndArray();
                json.WriteEndObject();
                json.Flush();
                if (data.Length > WardrobeLimit)
                    throw new InvalidDataException("衣橱数据超出 UE 角色包的大小上限。");

                void WriteMesh()
                {
                    if (piece.Vertices.Length != piece.Weights.Length || piece.Vertices.Length is < 3 or > WardrobeLocalAsset.VertexLimit ||
                        piece.Indices.Length is < 3 or > WardrobeLocalAsset.IndexLimit || piece.Indices.Length % 3 != 0)
                        throw new InvalidDataException("服饰网格与蒙皮数据不一致。");
                    WriteVectors("positions", vertex => vertex.Position);
                    WriteVectors("normals", vertex => vertex.Normal);
                    WriteVectors("colors", vertex => vertex.Color);
                    json.WriteStartArray("indices");
                    foreach (uint index in piece.Indices)
                        json.WriteNumberValue(index);
                    json.WriteEndArray();
                    json.WriteStartArray("weights");
                    for (int i = 0; i < piece.Weights.Length; i++)
                    {
                        if ((i & 4095) == 0)
                            token.ThrowIfCancellationRequested();
                        var weights = piece.Weights[i];
                        json.WriteStartArray();
                        float total = 0;
                        for (int influence = 0; influence < WardrobeWeights.Count; influence++)
                        {
                            float weight = weights.Weight(influence);
                            if (weight == 0)
                                continue;
                            int joint = weights.Joint(influence);
                            if (!float.IsFinite(weight) || weight < 0 || weight > 1 || joint >= piece.Skeleton.Length)
                                throw new InvalidDataException("服饰网格包含无效骨骼权重。");
                            json.WriteStartArray();
                            json.WriteStringValue(piece.Skeleton[joint].Name);
                            json.WriteNumberValue(weight);
                            json.WriteEndArray();
                            total += weight;
                        }
                        if (Math.Abs(total - 1) > .005f)
                            throw new InvalidDataException("服饰网格的骨骼权重未归一。");
                        json.WriteEndArray();
                    }
                    json.WriteEndArray();
                }

                void WriteVectors(string property, Func<Vertex, Vector3> get)
                {
                    json.WriteStartArray(property);
                    for (int i = 0; i < piece.Vertices.Length; i++)
                    {
                        if ((i & 4095) == 0)
                            token.ThrowIfCancellationRequested();
                        var value = get(piece.Vertices[i]);
                        json.WriteStartArray();
                        json.WriteNumberValue(value.X);
                        json.WriteNumberValue(value.Y);
                        json.WriteNumberValue(value.Z);
                        json.WriteEndArray();
                    }
                    json.WriteEndArray();
                }
            }
            json.WriteEndArray();
            json.WriteEndObject();
            json.Flush();
            return data;
        }
        catch
        {
            data.Dispose();
            throw;
        }
    }

    private static void WriteGroomStrands(Utf8JsonWriter json, WardrobePiece piece, CancellationToken token)
    {
        if (piece.GroomStrands is not { Length: >= 1 and <= 2000 } strands)
            throw new InvalidDataException($"{piece.Slot.Label()}缺少有效的原生 Groom 毛发曲线。");

        json.WriteStartArray("groom_strands");
        foreach (var strand in strands)
        {
            token.ThrowIfCancellationRequested();
            if (strand.Points.Length is < 3 or > 8 || strand.Widths.Length != strand.Points.Length ||
                !InRange(strand.Color, 0, 1) || !ValidCurve(strand))
                throw new InvalidDataException($"{piece.Slot.Label()}的原生 Groom 曲线超出支持范围。");
            json.WriteStartObject();
            json.WriteStartArray("points");
            foreach (var point in strand.Points)
                WriteVector(point);
            json.WriteEndArray();
            json.WriteStartArray("widths");
            foreach (float width in strand.Widths)
                json.WriteNumberValue(width);
            json.WriteEndArray();
            json.WritePropertyName("color");
            WriteVector(strand.Color);
            json.WriteEndObject();
        }
        json.WriteEndArray();

        static bool ValidCurve(WardrobeGroomStrand strand)
        {
            float length = 0;
            for (int i = 0; i < strand.Points.Length; i++)
            {
                if (!InRange(strand.Points[i], -3, 3) || strand.Widths[i] is not (>= .0000001f and <= .001f))
                    return false;
                if (i > 0)
                {
                    float segment = Vector3.Distance(strand.Points[i - 1], strand.Points[i]);
                    if (segment <= .00001f)
                        return false;
                    length += segment;
                }
            }
            return length <= .015f;
        }

        static bool InRange(Vector3 point, float low, float high) =>
            point.X >= low && point.X <= high && point.Y >= low && point.Y <= high && point.Z >= low && point.Z <= high;

        void WriteVector(Vector3 value)
        {
            json.WriteStartArray();
            json.WriteNumberValue(value.X);
            json.WriteNumberValue(value.Y);
            json.WriteNumberValue(value.Z);
            json.WriteEndArray();
        }
    }
}
