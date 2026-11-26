using System.Security.Cryptography;
using System.Text.Json;

namespace HumanDuck;

internal sealed partial class CharacterLibrary
{
    internal SkinLibrary Skins => new(Path.Combine(directory, "SkinLibrary"));
}

internal sealed record SkinSlot(string Slot, string File, string Hash, int Width, int Height, MaterialCavityEncoding Cavity);
internal sealed record SkinTone(float Light, float Warmth, bool Calibrated)
{
    internal static SkinTone From(SkinAppearance skin) => new(skin.ToneU, skin.ToneV, skin.CalibratedTone);
    internal SkinAppearance Apply(SkinAppearance skin) => skin with { ToneU = Light, ToneV = Warmth, CalibratedTone = Calibrated };
}

internal sealed record SkinPack(int Version, Guid Id, string Name, string Tags, string Uv, SkinTone? Tone, SkinSlot[] Slots)
{
    internal const string Layout = "Human鸭标准头身 UV";
    internal const string ToneKey = "skin_tone";
    internal string Coverage => string.Join("＋", Slots.Select(s => SkinLibrary.Slot(s.Slot).Region).Distinct().Order()
        .Select(region => region switch { MaterialTextureRegion.Body => "身体", MaterialTextureRegion.FaceExpression => "表情", _ => "面部" }));
    internal string Resolution => Slots.Max(s => Math.Max(s.Width, s.Height)) switch
        { >= 8192 => "8K", >= 4096 => "4K", >= 2048 => "2K", var n => n + " px" };

    internal bool Valid => Version == 1 && Id != Guid.Empty && Uv == Layout && !string.IsNullOrWhiteSpace(Name) &&
        Name.Length <= 80 && !Name.Any(char.IsControl) && Tags is { Length: <= 160 } && !Tags.Any(char.IsControl) &&
        (Tone is null || SurfaceValues.Unit(Tone.Light, Tone.Warmth)) && Slots is { Length: > 0 and <= MaterialOverrides.SlotCount } &&
        Slots.All(s => s is not null && MaterialOverrides.Slots.Any(k => k.Name == s.Slot &&
            (s.Cavity == MaterialCavityEncoding.Visibility || k.Kind == MaterialTextureKind.Cavity && s.Cavity == MaterialCavityEncoding.CreatorPacked)) &&
            !string.IsNullOrWhiteSpace(s.File) && s.File.Length <= 180 && s.File.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
            s.Hash is { Length: 64 } && s.Hash.All(Uri.IsHexDigit) && s.Width is > 0 and <= MaterialTexture.DimensionLimit &&
            s.Height is > 0 and <= MaterialTexture.DimensionLimit) && Slots.DistinctBy(s => s.Slot).Count() == Slots.Length &&
        Slots.Sum(s => 4L * s.Width * s.Height) <= MaterialOverrides.DecodedLimit;
}

internal sealed partial class SkinLibrary(string root)
{
    private string Blob(string hash) => Path.Combine(root, "Textures", hash.ToUpperInvariant());
    internal string Preview(Guid id) => Path.Combine(root, "Covers", id.ToString("N") + ".png");
    private string Entries => Path.Combine(root, "Packs");
    internal static (string Name, MaterialTextureRegion Region, MaterialTextureKind Kind) Slot(string name) =>
        MaterialOverrides.Slots.Single(k => k.Name == name);
    internal static bool IsDetail(MaterialTextureKind kind) =>
        kind is MaterialTextureKind.Normal or MaterialTextureKind.Roughness or MaterialTextureKind.Cavity;
    internal static string Label(string key)
    {
        if (key == SkinPack.ToneKey) return "套装肤色";
        var (_, region, kind) = Slot(key);
        string where = region switch { MaterialTextureRegion.Body => "身体", MaterialTextureRegion.FaceExpression => "表情", _ => "面部" };
        string what = kind switch { MaterialTextureKind.BaseColor => "底色", MaterialTextureKind.Normal => "法线",
            MaterialTextureKind.Roughness => "粗糙度", MaterialTextureKind.Cavity => "凹隙",
            >= MaterialTextureKind.DeltaColor1 and <= MaterialTextureKind.DeltaColor3 => "色变 " + (1 + (int)kind - (int)MaterialTextureKind.DeltaColor1),
            _ => "皱纹 " + (1 + (int)kind - (int)MaterialTextureKind.DeltaNormal1) };
        return where + " · " + what;
    }

    internal IReadOnlyList<SkinPack> List(out int skipped)
    {
        skipped = 0;
        var found = new List<SkinPack>();
        if (Directory.Exists(Entries))
            foreach (string file in Directory.EnumerateFiles(Entries, "*.json"))
                try
                {
                    var pack = JsonSerializer.Deserialize<SkinPack>(ReadLimited(file, 24 * 1024));
                    if (pack?.Valid != true || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id) || id != pack.Id)
                        throw new InvalidDataException();
                    found.Add(pack);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
                { skipped++; }
        return found.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Id).ToArray();
    }

    internal SkinPack Import(string name, string tags, SkinTone? tone, IReadOnlyDictionary<string, string> paths,
        IReadOnlyDictionary<string, MaterialCavityEncoding> cavity, Func<MaterialOverrides, byte[]> makeCover, CancellationToken token)
    {
        var slots = new List<SkinSlot>();
        var maps = MaterialOverrides.Empty;
        long decoded = 0;
        foreach (var (key, path) in paths)
        {
            token.ThrowIfCancellationRequested();
            var (_, region, kind) = Slot(key);
            byte[] bytes = ReadLimited(path, MaterialTexture.FileLimit);
            var (_, w, h) = MaterialTexture.ReadHeader(bytes);
            CheckSize(w, h);
            decoded += 4L * w * h;
            CheckBudget(decoded);
            var image = MaterialTexture.Decode(Path.GetFileName(path), bytes, token,
                kind == MaterialTextureKind.Cavity ? cavity.GetValueOrDefault(key) : MaterialCavityEncoding.Visibility);
            maps = maps.With(region, kind, image);
            slots.Add(new(key, image.FileName, image.Sha256, w, h, image.CavityEncoding));
        }
        var pack = new SkinPack(1, Guid.NewGuid(), name.Trim(), tags.Trim(), SkinPack.Layout, tone, [.. slots]);
        if (!pack.Valid) throw new InvalidDataException("请填写套装名称，并至少分配一张有效贴图。");
        byte[] cover = makeCover(maps);
        foreach (var image in maps.Textures().DistinctBy(i => i.Sha256))
        {
            token.ThrowIfCancellationRequested();
            WriteAtomic(Blob(image.Sha256), image.Encoded, shared: true);
        }
        token.ThrowIfCancellationRequested();
        WriteAtomic(Preview(pack.Id), cover);
        try { WriteAtomic(Path.Combine(Entries, pack.Id.ToString("N") + ".json"), JsonSerializer.SerializeToUtf8Bytes(pack)); }
        catch { File.Delete(Preview(pack.Id)); throw; }
        return pack;
    }

    internal MaterialEditLook Fit(SkinPack pack, HashSet<string> selected, bool whole, MaterialEditLook baseline,
        MaterialOverrides? sourceMaps, CancellationToken token)
    {
        if (!pack.Valid) throw new InvalidDataException("这份皮肤套装的清单无效。");
        var original = baseline.Maps ?? sourceMaps ?? MaterialOverrides.Empty;
        var wanted = pack.Slots.Where(s => selected.Contains(s.Slot) && (whole || Slot(s.Slot).Region != MaterialTextureRegion.Body))
            .ToDictionary(s => s.Slot);
        var tone = selected.Contains(SkinPack.ToneKey) ? pack.Tone : null;
        if (wanted.Count == 0 && tone is null) throw new InvalidDataException("当前人物没有可试用的所选项目。");
        bool useBase = wanted.Values.Any(s => Slot(s.Slot).Region != MaterialTextureRegion.FaceExpression);
        bool useExpression = wanted.Values.Any(s => Slot(s.Slot).Region == MaterialTextureRegion.FaceExpression);
        long decoded = 0;
        foreach (var (key, region, kind) in MaterialOverrides.Slots)
        {
            var old = original.Get(region, kind);
            if (wanted.TryGetValue(key, out var s)) decoded += 4L * s.Width * s.Height;
            else if (old is not null)
            {
                if (region == MaterialTextureRegion.FaceExpression ? useExpression && !original.ExpressionEnabled : useBase && !original.Enabled)
                    throw new InvalidDataException("人物有已停用的贴图。请先在「纹理与材质重载」中确认覆盖开关，再试用部分槽位。");
                decoded += old.Rgba.Length;
            }
        }
        CheckBudget(decoded);
        var maps = original with { Enabled = useBase || original.Enabled, ExpressionEnabled = useExpression || original.ExpressionEnabled };
        foreach (var (key, slot) in wanted)
        {
            token.ThrowIfCancellationRequested();
            var (_, region, kind) = Slot(key);
            var old = original.Get(region, kind);
            if (old is not null && old.Sha256 == slot.Hash && old.CavityEncoding == slot.Cavity) continue;
            byte[] bytes = ReadLimited(Blob(slot.Hash), MaterialTexture.FileLimit);
            var (_, w, h) = MaterialTexture.ReadHeader(bytes);
            if (w != slot.Width || h != slot.Height || Convert.ToHexString(SHA256.HashData(bytes)) != slot.Hash)
                throw new InvalidDataException("套装贴图损坏：" + slot.File);
            maps = maps.With(region, kind, MaterialTexture.Decode(slot.File, bytes, token, slot.Cavity));
        }
        var surface = baseline.Surface;
        if (tone is not null && tone != SkinTone.From(surface.Skin ?? SkinAppearance.Default))
            surface = surface with { Skin = tone.Apply(surface.Skin ?? SkinAppearance.Default) };
        return baseline with { Surface = surface, Maps = maps == original ? baseline.Maps : maps };
    }

    private static void CheckSize(int width, int height)
    {
        if (width is < 1 or > MaterialTexture.DimensionLimit || height is < 1 or > MaterialTexture.DimensionLimit)
            throw new InvalidDataException("单张贴图尺寸超出范围。");
    }
    private static void CheckBudget(long size)
    {
        if (size > MaterialOverrides.DecodedLimit) throw new InvalidDataException("当前组合超过 384 MiB 的贴图解码预算，请减少槽位或降低分辨率。");
    }
    internal static byte[] ReadLimited(string path, int limit)
    {
        using var file = File.OpenRead(path);
        if (file.Length < 1 || file.Length > limit) throw new InvalidDataException("文件大小无效：" + Path.GetFileName(path));
        var data = new byte[(int)file.Length];
        file.ReadExactly(data);
        return data;
    }
    private static void WriteAtomic(string path, byte[] data, bool shared = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (shared && File.Exists(path) && SHA256.HashData(ReadLimited(path, MaterialTexture.FileLimit)).AsSpan().SequenceEqual(SHA256.HashData(data)))
            return;
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(tmp, data); File.Move(tmp, path, overwrite: shared); }
        finally { File.Delete(tmp); }
    }
}
