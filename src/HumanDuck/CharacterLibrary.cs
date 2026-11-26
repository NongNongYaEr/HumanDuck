using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace HumanDuck;

internal sealed record LibraryCharacter(Guid Id, Guid Revision, string Name, DateTimeOffset SavedAt)
{
    internal bool HasSculptDraft { get; init; }
}
internal sealed record LumenLibraryRole(Guid Id, Guid Revision, string PackageSha256, bool NativeFacialGrooms);
internal sealed record FusionBaseSnapshot(LibraryCharacter Entry, byte[] Archive);
internal sealed record LibraryHeadFit(FitComparison Fit, DnaDocument? Initial, ProjectAnchor[] Anchors);
internal sealed record OpenedLibraryCharacter(LibraryCharacter Entry, DnaDocument Head, WholeCharacter Character,
    Scene Face, Scene Preview, float[] FacePose, BodyPose BodyPose, LibraryHeadFit? HeadFit, ViewportLight ViewportLook,
    ViewportDisplaySettings ViewportDisplay, string? NativeOutfitPreviewIssue = null) : IDisposable
{
    internal string? PackageSha256 { get; init; }
    internal Scene? NeutralLumenPreview { get; init; }
    internal SculptDraft? SculptDraft { get; init; }

    internal LumenLibraryRole? LumenRole(bool nativeFacialGrooms, bool allowAuthoredGrooms = false) => PackageSha256 is { } sha &&
        Head.MaterialInstances is null && Head.WardrobeAppearance?.Hair?.Groom is null &&
        Head.WardrobeAppearance?.WornUnrealOutfit is null &&
        (allowAuthoredGrooms || Head.WardrobeAppearance?.AuthoredGrooms is not { IsEmpty: false })
        ? new(Entry.Id, Entry.Revision, sha, nativeFacialGrooms) : null;

    public void Dispose()
    {
        Character.Dispose();
        Head.Dispose();
        HeadFit?.Initial?.Dispose();
        HeadFit?.Fit.DeleteSource();
    }
}

internal sealed partial class CharacterLibrary(string directory)
{
    internal static string DefaultDirectory => Path.Combine(
        WorkspacePaths.UserData, "Characters");

    private const string Extension = ".hduckchar";
    private const string ManifestFile = "character.json", FaceFile = "head.dna",
        BodyFile = "body.dna", SourceFile = "source.glb", HeadProjectFile = "head.hduck",
        BodySourceFile = "body-source.glb",
        FusionBaseFile = "fusion-base.hduckchar", HeadResidualFile = "head-fit-residual.bin",
        IdentityReferenceFile = "identity-full-head.dna", IdentitySculptFile = "identity-head-sculpt.json",
        SculptDraftFile = "surface-sculpt.bin";
    private const int ManifestLimit = 128 * 1024;
    private const int FusionBaseLimit = 256 * 1024 * 1024;
    private const int FileIdInfo = 18;
    private const long FileLimit = FitProject.BaseFileLimit + 3L * FitProject.AssetLimit + WardrobeRecipeArchive.SizeLimit +
        MaterialTextureArchive.SizeLimit + FusionBaseLimit + HeadFitResidual.SizeLimit + NativeOutfitPreviewArchive.SizeLimit +
        SculptDraft.SizeLimit + 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { IncludeFields = true };

    private sealed record Manifest(
        [property: JsonRequired] int Version,
        [property: JsonRequired] Guid Revision,
        [property: JsonRequired] string Name,
        [property: JsonRequired] DateTimeOffset SavedAt,
        [property: JsonRequired] float[] FacePose,
        [property: JsonRequired] BodyPose BodyPose,
        [property: JsonRequired] float BeforeMm,
        WholeFitReference? Reference,
        FusionOrigin? Fusion,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MouthAppearance? Appearance,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SurfaceAppearance? Surface,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WardrobeSha256,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MaterialTextureSha256 = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UnrealMaterialInstances? MaterialInstances = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FusionBaseLink? EmbeddedBase = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? SnapshotId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HeadResidualLink? GlobalFitResidual = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IdentitySculptLink? IdentitySculpt = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ViewportLight? ViewportLook = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ViewportDisplaySettings? ViewportDisplay = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NativeOutfitPreviewArchive.Link? NativeOutfitPreview = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SculptDraftLink? SculptDraft = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool MatchedToImportedHead = false);

    private sealed record FusionBaseLink(Guid Id, Guid Revision, int Length, string Sha256);
    private sealed record SculptDraftLink([property: JsonRequired] int Length, [property: JsonRequired] string Sha256);
    private sealed record HeadResidualLink([property: JsonRequired] int Length, [property: JsonRequired] string Sha256,
        [property: JsonRequired] float Value);
    private sealed record IdentitySculptLink([property: JsonRequired] long ReferenceLength, [property: JsonRequired] string ReferenceSha256,
        [property: JsonRequired] int RecipeLength, [property: JsonRequired] string RecipeSha256,
        [property: JsonRequired] string ActiveSha256);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileIdentity(ulong Volume, Guid Id);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileIdentity information, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);

    internal static bool ValidName(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 80 &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.EndsWith('.');

    private string PathFor(Guid id) => Path.Combine(directory, $"{id:N}{Extension}");

    internal (LibraryCharacter[] Entries, int Unreadable) List(CancellationToken token)
    {
        if (!Directory.Exists(directory))
            return ([], 0);
        lock (indexGate)
        {
            var next = new Dictionary<Guid, IndexedPreset>();
            int unreadable = 0;
            foreach (string path in Directory.EnumerateFiles(directory, $"*{Extension}"))
            {
                token.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out Guid id))
                    continue;
                try
                {
                    var file = new FileInfo(path);
                    var length = file.Length;
                    var modified = file.LastWriteTimeUtc;
                    if (!presetIndex.TryGetValue(id, out var cached) || cached.Length != length || cached.Modified != modified)
                    {
                        using var archive = OpenArchive(path);
                        cached = new(length, modified, ToEntry(id, ReadManifest(archive, token, out _)));
                    }
                    next[id] = cached;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
                {
                    unreadable++;
                }
            }
            presetIndex = next;
            return (next.Values.Select(item => item.Entry).OrderByDescending(entry => entry.SavedAt)
                .ThenBy(entry => entry.Name).ToArray(), unreadable);
        }
    }

    internal LibraryCharacter ImportPreset(string path, Func<string> scratch, CancellationToken token,
        IProgress<ImportProgress> progress)
    {
        token.ThrowIfCancellationRequested();
        string sourcePath = Path.GetFullPath(path);
        if (!Path.GetExtension(sourcePath).Equals(Extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 Human鸭 人物包（.hduckchar）。");

        progress.Report(new(5, "读取本地人物包"));
        using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = input.Length;
        if (length is < 22 or > FileLimit)
            throw new InvalidDataException("人物包大小超出支持范围。");
        Guid? namedId = PresetId(sourcePath);
        Guid? resolvedId = PresetId(ResolveOpenedPath(input.SafeFileHandle));
        if (FindExistingId(input.SafeFileHandle, namedId, resolvedId) is { } existingId)
        {
            using var existing = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
            return ValidateImportedPreset(existingId, existing, sourcePath, scratch, token, progress);
        }

        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $".humanduck-import-{Guid.NewGuid():N}.tmp");
        Guid id = resolvedId ?? namedId ?? Guid.NewGuid();
        try
        {
            using (var staged = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                FitProject.Copy(input, staged, length, token);
                staged.Flush(flushToDisk: true);
            }

            progress.Report(new(18, "检查导入包的头身 DNA 与绑定"));
            LibraryCharacter entry;
            using (var archive = OpenArchive(temporary))
                entry = ValidateImportedPreset(id, archive, temporary, scratch, token, progress);

            progress.Report(new(95, "将人物预设加入当前库"));
            for (int attempt = 0; attempt < 16; attempt++, id = Guid.NewGuid())
            {
                token.ThrowIfCancellationRequested();
                string target = PathFor(id);
                if (File.Exists(target) || Directory.Exists(target))
                    continue;
                try
                {
                    File.Move(temporary, target, overwrite: false);
                    return entry with { Id = id };
                }
                catch (IOException error) when (error.HResult is unchecked((int)0x80070050) or unchecked((int)0x800700B7) ||
                                                File.Exists(target) || Directory.Exists(target))
                {
                    // Another writer can claim a candidate ID after the existence check.
                }
            }
            throw new IOException("无法为导入的人物包分配空闲标识。");
        }
        finally { DnaDocument.DeleteScratch(temporary); }
    }

    private LibraryCharacter ValidateImportedPreset(Guid id, ZipArchive archive, string path, Func<string> scratch,
        CancellationToken token, IProgress<ImportProgress> progress)
    {
        using var opened = ReadPackage(id, archive, path, scratch, token, new Stage(progress, 18, 72));
        if (opened.Character.FusionBase is { } snapshot)
        {
            using var baseCharacter = ReadFusionBase(snapshot, scratch, token, new Stage(progress, 72, 94));
        }
        token.ThrowIfCancellationRequested();
        return opened.Entry;
    }

    private Guid? FindExistingId(SafeFileHandle source, Guid? namedId, Guid? resolvedId)
    {
        if (!ReadFileIdentity(source, out var identity))
            return null;
        if (resolvedId is { } resolved && Matches(resolved))
            return resolved;
        return namedId is { } named && named != resolvedId && Matches(named) ? named : null;

        bool Matches(Guid id)
        {
            try
            {
                using var target = new FileStream(PathFor(id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return ReadFileIdentity(target.SafeFileHandle, out var candidate) && candidate == identity;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    private static bool ReadFileIdentity(SafeFileHandle file, out FileIdentity identity) =>
        GetFileInformationByHandleEx(file, FileIdInfo, out identity, (uint)Marshal.SizeOf<FileIdentity>()) && identity.Id != Guid.Empty;

    private static string? ResolveOpenedPath(SafeFileHandle file)
    {
        var path = new StringBuilder(512);
        uint length = GetFinalPathNameByHandle(file, path, (uint)path.Capacity, 0);
        if (length >= path.Capacity && length <= 32_768)
        {
            path.EnsureCapacity((int)length);
            length = GetFinalPathNameByHandle(file, path, (uint)path.Capacity, 0);
        }
        return length > 0 && length < path.Capacity ? path.ToString() : null;
    }

    private static Guid? PresetId(string? path)
    {
        string? name = Path.GetFileNameWithoutExtension(path);
        return (Guid.TryParseExact(name, "N", out Guid id) || Guid.TryParseExact(name, "D", out id)) && id != Guid.Empty
            ? id : null;
    }

    internal LibraryCharacter Save(LibraryCharacter? previous, string name, DnaDocument head, WholeCharacter character,
        float[] facePose, BodyPose bodyPose, LibraryHeadFit? headFit, Func<string> scratch,
        CancellationToken token, IProgress<ImportProgress> progress, MouthAppearance? appearance = null,
        SurfaceAppearance? surface = null, ViewportLight? viewportLook = null, ViewportDisplaySettings viewportDisplay = default,
        SculptDraft? sculptDraft = null)
    {
        if (viewportLook is { IsValid: false })
            throw new InvalidDataException("视口灯光或背景参数超出范围。");
        if (!viewportDisplay.IsValid)
            throw new InvalidDataException("视口材质或显示模式超出范围。");
        var manifest = CreateManifest(name, head, character, facePose, bodyPose, appearance, surface);
        if (viewportLook is not null && viewportLook != ViewportLight.CreatorDefault)
            manifest = manifest with { ViewportLook = viewportLook };
        if (viewportDisplay != default)
            manifest = manifest with { ViewportDisplay = viewportDisplay };
        var residual = head.GlobalFitResidual;
        bool hasGlbResidual = residual?.IsGlb == true || headFit?.Initial?.GlobalFitResidual?.IsGlb == true;
        if ((head.IdentitySculptBaseline is not null) != (residual?.Version == 1 && head.GlobalFitSculptRecipe is not null) ||
            head.IdentitySculptBaseline is not null && headFit is not null)
            throw new InvalidDataException("Identity 雕刻与完整参考 DNA 不匹配。");
        if (hasGlbResidual)
        {
            if (headFit is null)
                throw new InvalidDataException("离线拟合残差缺少可保存的拟合工程。");
            residual = null; // The nested project owns both the residual and its full DNA reference.
        }
        if (residual is not null)
        {
            if (!residual.IsValid)
                throw new InvalidDataException("拟合残差的大小、版本或缩放值无效。");
            residual = residual with { Samples = (byte[])residual.Samples.Clone() };
        }
        var snapshot = character.FusionBase;
        if ((manifest.Fusion?.EmbeddedBase == true) != (snapshot is not null))
            throw new InvalidDataException("混合来源与内嵌底图不匹配。");
        if (snapshot is not null)
        {
            if (manifest.Fusion is not { IsValid: true, DonorRevisions: { } revisions } fusion ||
                fusion.First != snapshot.Entry.Id || revisions.First != snapshot.Entry.Revision)
                throw new InvalidDataException("内嵌底图的标识或修订号与混合来源不匹配。");
            using var snapshotArchive = OpenSnapshotArchive(snapshot.Archive);
            var source = ReadManifest(snapshotArchive, token, out _, snapshot: true);
            ValidateSnapshotEntry(snapshot.Entry, source);
            var link = new FusionBaseLink(snapshot.Entry.Id, snapshot.Entry.Revision, snapshot.Archive.Length,
                PayloadHash(snapshot.Archive, token));
            manifest = manifest with { Version = 3, EmbeddedBase = link };
        }
        if (hasGlbResidual)
            manifest = manifest with { Version = 5 };
        if (manifest.Reference is { Split: { } split } reference)
        {
            if (residual is not null)
                throw new InvalidDataException("头身分件 GLB 来源与 Identity 残差不匹配。");
            if (!ValidSplitSource(split.Head) || !ValidSplitSource(split.Body) || reference.SourceName != split.Head.Name)
                throw new InvalidDataException("头身源 GLB 的文件名、大小或来源索引无效。");
            manifest = manifest with { Version = 7 };
        }
        if (manifest.Reference is { BodyOnly: { } bodyOnly } bodyReference)
        {
            if (!ValidBodySource(bodyReference, bodyOnly) || residual is not null || headFit is not null ||
                manifest.Fusion is not null || manifest.EmbeddedBase is not null)
                throw new InvalidDataException("仅身体 GLB 来源与人物的头部工程或来源索引不匹配。");
            WholeCharacterFit.ValidateBodyOnlyDnaPair(head, character.Body,
                head.Evaluate(head.NeutralControls()), character.NeutralBody, token);
            manifest = manifest with { Version = 8 };
        }
        token.ThrowIfCancellationRequested();
        progress.Report(new(5, "校验当前表情和身体姿势"));
        character.Evaluate(head, facePose, bodyPose);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        Guid id = previous?.Id ?? Guid.NewGuid();
        string target = PathFor(id);
        string temporary = Path.Combine(directory, $".humanduck-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew))
                WritePackage(stream, manifest, head, character, headFit, snapshot, scratch, token, progress, residual, sculptDraft);

            progress.Report(new(95, "提交人物库记录"));
            using var guard = new FileStream(target + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (previous is not null)
            {
                using var old = OpenArchive(target);
                if (ReadManifest(old, token, out _).Revision != previous.Revision)
                    throw new IOException("该人物已在另一个窗口中保存。请重新打开最新版本，或另存为新人物。");
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: previous is not null);
            return ToEntry(id, manifest) with { HasSculptDraft = sculptDraft is not null };
        }
        finally { DnaDocument.DeleteScratch(temporary); }
    }

    internal static FusionBaseSnapshot CaptureFusionBase(Guid id, string name, DnaDocument head, WholeCharacter character,
        Func<string> scratch, CancellationToken token, IProgress<ImportProgress> progress)
    {
        token.ThrowIfCancellationRequested();
        if (id == Guid.Empty)
            throw new ArgumentException("内嵌底图标识不能为空。", nameof(id));
        var manifest = CreateManifest(name, head, character, head.NeutralControls(), default, null, null) with
        {
            Version = 3,
            Reference = null,
            Fusion = null,
            SnapshotId = id
        };
        string path = scratch();
        try
        {
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
                WritePackage(stream, manifest, head, character, null, null, scratch, token, progress);
            using var input = File.OpenRead(path);
            return new(ToEntry(id, manifest), ReadSnapshotBytes(input, input.Length, token));
        }
        finally { DnaDocument.DeleteScratch(path); }
    }

    private static Manifest CreateManifest(string name, DnaDocument head, WholeCharacter character,
        float[] facePose, BodyPose bodyPose, MouthAppearance? appearance, SurfaceAppearance? surface)
    {
        if (!ValidName(name))
            throw new InvalidDataException("人物名称须为 1 至 80 个字符，且可用作文件名。");
        ValidatePose(head, facePose, bodyPose);
        appearance ??= head.Appearance;
        surface ??= head.SurfaceAppearance;
        if (appearance is { IsValid: false })
            throw new InvalidDataException("牙齿或睫毛外观参数超出范围。");
        if (surface is { IsValid: false })
            throw new InvalidDataException("皮肤、眼睛或妆容外观参数超出范围。");
        if (head.MaterialInstances is { IsValid: false })
            throw new InvalidDataException("UE 材质实例关联无效。");
        return new(head.MaterialInstances is null ? 1 : 2, Guid.NewGuid(), name, DateTimeOffset.UtcNow, facePose, bodyPose,
            character.BeforeMm, character.Review?.Reference, character.Fusion,
            appearance == MouthAppearance.Default ? null : appearance,
            surface == SurfaceAppearance.Default ? null : surface, null, MaterialInstances: head.MaterialInstances,
            MatchedToImportedHead: character.MatchedToImportedHead);
    }

    private static void WritePackage(Stream stream, Manifest manifest, DnaDocument head, WholeCharacter character,
        LibraryHeadFit? headFit, FusionBaseSnapshot? snapshot, Func<string> scratch, CancellationToken token,
        IProgress<ImportProgress> progress, HeadFitResidual? residual = null, SculptDraft? sculptDraft = null)
    {
        var wardrobeAppearance = head.WardrobeAppearance;
        var wardrobe = WardrobeRecipeArchive.Encode(wardrobeAppearance, token);
        var outfitSelection = wardrobeAppearance?.UnrealOutfit;
        var outfitCache = manifest.SnapshotId.HasValue || wardrobe is null ? null : head.OutfitCacheForSave(outfitSelection);
        bool hashDna = outfitCache is not null;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        var identityReference = residual?.Version == 1 ? head.IdentitySculptBaseline : null;
        string? headHash = null;
        if (identityReference is not null)
        {
            progress.Report(new(12, "保存 Identity 雕刻后的头部 DNA"));
            headHash = AddFile(FaceFile, head.Source, FitProject.AssetLimit, CompressionLevel.Fastest, hashDna: hashDna);
        }
        else if (headFit is null)
            headHash = AddDna(FaceFile, head, 12, "保存头部 DNA 与绑定");
        else
        {
            string seed = scratch();
            string staged = Path.ChangeExtension(seed, FitProject.Extension);
            try
            {
                headHash = FitProject.Save(staged, headFit.Fit, headFit.Initial ?? head, head, headFit.Anchors, token,
                    new Stage(progress, 10, 48), includeMaterialMaps: false, hashActiveDna: hashDna);
                AddFile(HeadProjectFile, staged, FitProject.FileLimit, CompressionLevel.NoCompression);
            }
            finally
            {
                DnaDocument.DeleteScratch(staged);
                DnaDocument.DeleteScratch(seed);
            }
        }
        string? bodyHash = AddDna(BodyFile, character.Body, 55, "保存身体 DNA 与绑定");
        if (manifest.Reference is { } reference)
        {
            if (character.Review is not { } review || review.Reference != reference ||
                (reference.Split is null) != (review.BodySourceFile is null))
                throw new InvalidDataException("头身源 GLB 对照与人物记录不匹配。");
            if (reference.BodyOnly is { } bodyOnly)
            {
                progress.Report(new(80, "保存原始身体 GLB"));
                AddFile(BodySourceFile, review.SourceFile, FitProject.AssetLimit, CompressionLevel.Fastest, bodyOnly.Source);
            }
            else
            {
                progress.Report(new(80, reference.Split is null ? "保存原始整身 GLB" : "保存两份原始头身 GLB"));
                AddFile(SourceFile, review.SourceFile, FitProject.AssetLimit, CompressionLevel.Fastest, reference.Split?.Head);
            }
            if (reference.Split is { } split)
            {
                VerifySplitHeadProject(headFit, reference, token);
                AddFile(BodySourceFile, review.BodySourceFile!, FitProject.AssetLimit, CompressionLevel.Fastest, split.Body);
            }
        }
        if (snapshot is not null)
        {
            progress.Report(new(84, "保存内嵌混合底图"));
            using var input = new MemoryStream(snapshot.Archive, writable: false);
            using var output = archive.CreateEntry(FusionBaseFile, CompressionLevel.NoCompression).Open();
            FitProject.Copy(input, output, snapshot.Archive.Length, token);
        }
        if (wardrobe is not null)
        {
            progress.Report(new(90, "保存衣橱款式与本地服饰"));
            WardrobeRecipeArchive.Write(archive, wardrobe, token);
            manifest = manifest with { WardrobeSha256 = wardrobe.Sha256 };
        }
        if (outfitCache is not null)
        {
            if (headHash is not null && bodyHash is not null && outfitCache.Matches(outfitSelection, headHash, bodyHash))
            {
                progress.Report(new(91, "保存原生 Outfit 本地预览缓存"));
                outfitCache.Write(archive, token);
                manifest = manifest with { NativeOutfitPreview = outfitCache.Descriptor };
            }
            else
                progress.Report(new(91, "当前头身 DNA 已变化，Outfit 处方已保存，预览待重新生成"));
        }
        if (head.MaterialMaps is { IsEmpty: false } maps)
        {
            progress.Report(new(92, "保存本地材质贴图"));
            manifest = manifest with { MaterialTextureSha256 = MaterialTextureArchive.Write(archive, maps, token) };
        }
        if (residual is not null)
        {
            if (!residual.IsValid)
                throw new InvalidDataException("拟合残差的大小、版本或缩放值无效。");
            using (var input = new MemoryStream(residual.Samples, writable: false))
            using (var output = archive.CreateEntry(HeadResidualFile, CompressionLevel.Fastest).Open())
                FitProject.Copy(input, output, residual.Samples.Length, token);
            manifest = manifest with { Version = 4, GlobalFitResidual = new(residual.Samples.Length,
                PayloadHash(residual.Samples, token), residual.Value) };
            if (identityReference is not null)
            {
                var recipe = head.GlobalFitSculptRecipe!;
                string referenceHash = FitProject.HashFile(identityReference.Source, token);
                recipe.ValidateHashes(referenceHash, manifest.GlobalFitResidual.Sha256);
                byte[] bytes = recipe.Encode();
                manifest = manifest with { Version = 6, IdentitySculpt = new(new FileInfo(identityReference.Source).Length,
                    referenceHash, bytes.Length, PayloadHash(bytes, token), FitProject.HashFile(head.Source, token)) };
                progress.Report(new(93, "保存 Identity 的完整参考与局部雕刻配方"));
                AddFile(IdentityReferenceFile, identityReference.Source, FitProject.AssetLimit, CompressionLevel.Fastest);
                using var recipeInput = new MemoryStream(bytes, writable: false);
                using var recipeOutput = archive.CreateEntry(IdentitySculptFile, CompressionLevel.Fastest).Open();
                FitProject.Copy(recipeInput, recipeOutput, bytes.Length, token);
            }
        }
        if (sculptDraft is not null)
        {
            progress.Report(new(94, "保存整人雕刻稿与遮罩"));
            byte[] payload = sculptDraft.Encode();
            using (var entry = archive.CreateEntry(SculptDraftFile, CompressionLevel.Fastest).Open())
                entry.Write(payload);
            manifest = manifest with { SculptDraft = new(payload.Length, PayloadHash(payload, token)) };
        }
        token.ThrowIfCancellationRequested();
        using (var entry = archive.CreateEntry(ManifestFile).Open())
            JsonSerializer.Serialize(entry, manifest, JsonOptions);

        string? AddFile(string entry, string path, long limit, CompressionLevel compression,
            WholeFitSourcePart? source = null, bool hashDna = false)
        {
            using var input = File.OpenRead(path);
            if (input.Length < 7 || input.Length > limit)
                throw new InvalidDataException($"人物库内的 {entry} 大小超出范围。");
            string? sha256 = null;
            if (source is not null || hashDna)
            {
                token.ThrowIfCancellationRequested();
                sha256 = Convert.ToHexString(SHA256.HashData(input));
                if (source is not null && (input.Length != source.Length || !sha256.Equals(source.Sha256, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException($"人物库内的 {entry} 与原始来源校验值不匹配。");
                input.Position = 0;
            }
            using var output = archive.CreateEntry(entry, compression).Open();
            FitProject.Copy(input, output, input.Length, token);
            return sha256;
        }

        string? AddDna(string entry, DnaDocument document, int percent, string label)
        {
            progress.Report(new(percent, label));
            string staged = scratch();
            try
            {
                document.Export(staged, token);
                return AddFile(entry, staged, FitProject.AssetLimit, CompressionLevel.Fastest, hashDna: hashDna);
            }
            finally { DnaDocument.DeleteScratch(staged); }
        }
    }

    internal OpenedLibraryCharacter Read(Guid id, Func<string> scratch, CancellationToken token,
        IProgress<ImportProgress> progress, bool identifyForLumen = false)
    {
        token.ThrowIfCancellationRequested();
        progress.Report(new(5, "读取人物库记录"));
        string path = PathFor(id);
        using var input = OpenPackageStream(path);
        string? fingerprint = identifyForLumen ? Fingerprint(input, token) : null;
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        var opened = ReadPackage(id, archive, path, scratch, token, progress, packageSha256: fingerprint);
        return opened;
    }

    internal bool MatchesLumenRole(LumenLibraryRole role, CancellationToken token)
    {
        try
        {
            using var file = OpenPackageStream(PathFor(role.Id));
            return Fingerprint(file, token) == role.PackageSha256;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    internal OpenedLibraryCharacter ReadFusionBase(FusionBaseSnapshot snapshot, Func<string> scratch,
        CancellationToken token, IProgress<ImportProgress> progress)
    {
        token.ThrowIfCancellationRequested();
        progress.Report(new(5, "读取内嵌混合底图"));
        using var archive = OpenSnapshotArchive(snapshot.Archive);
        return ReadPackage(snapshot.Entry.Id, archive, null, scratch, token, progress, snapshot.Entry);
    }

    private static OpenedLibraryCharacter ReadPackage(Guid id, ZipArchive archive, string? path,
        Func<string> scratch, CancellationToken token, IProgress<ImportProgress> progress, LibraryCharacter? snapshot = null,
        string? packageSha256 = null)
    {
        var temporary = new List<string>();
        DnaDocument? head = null, body = null;
        WholeCharacter? character = null;
        LibraryHeadFit? headFit = null;
        try
        {
            var manifest = ReadManifest(archive, token, out var maps, snapshot: snapshot is not null);
            if (snapshot is not null)
                ValidateSnapshotEntry(snapshot, manifest);
            var fusionBase = manifest.EmbeddedBase is { } link ? ReadEmbeddedBase(Require(FusionBaseFile), link, token) : null;
            var residual = manifest.GlobalFitResidual is { } residualLink ?
                ReadHeadResidual(Require(HeadResidualFile), residualLink, token) : null;
            progress.Report(new(12, "恢复头部 DNA 与绑定"));
            if (archive.GetEntry(HeadProjectFile) is { } project)
            {
                var fitted = FitProject.Read(Extract(project, 22, FitProject.FileLimit), scratch, token,
                    new Stage(progress, 12, 48), path);
                head = fitted.Active;
                headFit = new(fitted.Fit, fitted.Initial, fitted.Anchors);
            }
            else
                head = OpenDna(Require(FaceFile), isBody: false);
            head.Appearance = manifest.Appearance ?? MouthAppearance.Default;
            head.SurfaceAppearance = manifest.Surface;
            head.MaterialInstances = manifest.MaterialInstances;
            bool hasGlbResidual = head.GlobalFitResidual?.IsGlb == true || headFit?.Initial?.GlobalFitResidual?.IsGlb == true;
            if (manifest.Version != 7 && (manifest.Version == 5) != hasGlbResidual)
                throw new InvalidDataException("人物库记录与拟合工程的残差版本不匹配。");
            if (residual is not null)
                head.GlobalFitResidual = residual;
            if (manifest.IdentitySculpt is { } sculpt)
            {
                progress.Report(new(42, "验证 Identity 局部雕刻与完整参考"));
                ReadIdentitySculpt(head, residual!, sculpt);
            }
            if (manifest.WardrobeSha256 is { } wardrobeHash)
                head.WardrobeAppearance = WardrobeRecipeArchive.Read(Require(WardrobeRecipeArchive.FileName), wardrobeHash, token);
            if (maps is not null)
            {
                progress.Report(new(50, "恢复本地材质贴图"));
                head.MaterialMaps = MaterialTextureArchive.Read(archive, maps, token);
            }
            if (headFit?.Initial is { } initial)
            {
                initial.Appearance = head.Appearance;
                initial.SurfaceAppearance = head.SurfaceAppearance;
                initial.MaterialInstances = head.MaterialInstances;
                initial.WardrobeAppearance = head.WardrobeAppearance;
                initial.MaterialMaps = head.MaterialMaps;
            }
            ValidatePose(head, manifest.FacePose, manifest.BodyPose);
            progress.Report(new(53, "恢复身体 DNA 并检查领口绑定"));
            body = OpenDna(Require(BodyFile), isBody: true);
            var neutralHead = head.Evaluate(head.NeutralControls());
            var neutralBody = body.Evaluate(body.NeutralControls());
            float gap = manifest.Reference?.BodyOnly is null ? WholeCharacter.SeamGapMm(neutralBody, neutralHead, token) :
                WholeCharacterFit.ValidateBodyOnlyDnaPair(head, body, neutralHead, neutralBody, token);
            if (!float.IsFinite(gap) || gap > WholeCharacter.SeamToleranceMm)
                throw new InvalidDataException($"入库头身 DNA 的领口间隙为 {gap:0.00} mm，无法恢复绑定。");
            string? outfitPreviewIssue = null;
            if (manifest.NativeOutfitPreview is { } outfitLink)
            {
                progress.Report(new(62, "校验并恢复原生 Outfit 本地预览"));
                try
                {
                    var outfit = head.WardrobeAppearance?.UnrealOutfit;
                    var cache = NativeOutfitPreviewArchive.Read(Require(NativeOutfitPreviewArchive.FileName), outfitLink, token);
                    if (outfit is null || !cache.Matches(outfit, FitProject.HashFile(head.Source, token), FitProject.HashFile(body.Source, token)))
                        throw new InvalidDataException("当前 Outfit 处方或头身 DNA 与本地预览缓存不一致。");
                    head.PrepareNativeOutfitPreview(body, outfit, cache, token);
                }
                catch (InvalidDataException error)
                {
                    outfitPreviewIssue = error.Message;
                }
            }
            character = new(body, neutralBody, null, manifest.BeforeMm, gap)
            {
                Fusion = manifest.Fusion, FusionBase = fusionBase, MatchedToImportedHead = manifest.MatchedToImportedHead
            };
            body = null;
            if (manifest.Reference is { } reference)
            {
                var bodyOnly = reference.BodyOnly;
                progress.Report(new(73, bodyOnly is not null ? "恢复原始身体 GLB" : reference.Split is null ?
                    "恢复原始整身 GLB 与拟合对照" : "恢复两份原始头身 GLB"));
                string source = Extract(Require(bodyOnly is null ? SourceFile : BodySourceFile), 28, FitProject.AssetLimit);
                if (bodyOnly is not null &&
                    !FitProject.HashFile(source, token).Equals(bodyOnly.Source.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("身体源 GLB 的内容校验失败。");
                string? bodySource = null;
                if (reference.Split is { } split)
                {
                    bodySource = Extract(Require(BodySourceFile), 28, FitProject.AssetLimit);
                    if (!FitProject.HashFile(source, token).Equals(split.Head.Sha256, StringComparison.OrdinalIgnoreCase) ||
                        !FitProject.HashFile(bodySource, token).Equals(split.Body.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("头身源 GLB 的内容校验失败。");
                    VerifySplitHeadProject(headFit, reference, token);
                }
                var original = GlbReader.Read(source, token);
                if (bodyOnly is not null)
                    SplitSourceCollar.ReadBodySourceCollar(original, token);
                if (bodySource is not null)
                {
                    var originalBody = GlbReader.Read(bodySource, token);
                    SplitSourceCollar.Validate(original, originalBody, token);
                    original = WholeCharacter.Assemble(original, originalBody);
                }
                character.Review = new(WholeCharacterFit.Translate(original, reference.Offset, token), source, reference, bodySource);
                temporary.Remove(source);
                if (bodySource is not null)
                    temporary.Remove(bodySource);
            }
            progress.Report(new(87, "恢复保存的表情和身体姿势"));
            bool neutralPose = manifest.BodyPose == default && manifest.FacePose.All(value => value == 0);
            var (face, preview) = manifest.NativeOutfitPreview is null && neutralPose
                ? (neutralHead, character.Assemble(neutralHead))
                : character.Evaluate(head, manifest.FacePose, manifest.BodyPose);
            token.ThrowIfCancellationRequested();
            SculptDraft? sculptDraft = null;
            if (manifest.SculptDraft is { } sculptLink)
            {
                byte[] bytes = new byte[sculptLink.Length];
                using (var sculptInput = Require(SculptDraftFile).Open())
                    sculptInput.ReadExactly(bytes);
                if (!PayloadHash(bytes, token).Equals(sculptLink.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("雕刻稿内容校验失败。");
                sculptDraft = SculptDraft.Decode(bytes, token);
                sculptDraft.Head.CheckBasis(head.ReadSculptBasis(token));
                sculptDraft.Body.CheckBasis(character.Body.ReadSculptBasis(token));
            }
            var result = new OpenedLibraryCharacter(ToEntry(id, manifest), head, character,
                face, preview, manifest.FacePose, manifest.BodyPose, headFit, manifest.ViewportLook ?? ViewportLight.CreatorDefault,
                manifest.ViewportDisplay.GetValueOrDefault(), outfitPreviewIssue)
            {
                PackageSha256 = packageSha256,
                NeutralLumenPreview = neutralPose ? preview : null,
                SculptDraft = sculptDraft
            };
            head = null;
            character = null;
            headFit = null;
            return result;

            ZipArchiveEntry Require(string name) => archive.GetEntry(name) ??
                throw new InvalidDataException($"人物库记录缺少 {name}。");

            string Extract(ZipArchiveEntry entry, int minimum, long maximum)
            {
                if (entry.Length < minimum || entry.Length > maximum)
                    throw new InvalidDataException($"人物库内的 {entry.Name} 大小超出范围。");
                string staged = scratch();
                temporary.Add(staged);
                using var input = entry.Open();
                using var output = File.Create(staged);
                FitProject.Copy(input, output, entry.Length, token);
                return staged;
            }

            DnaDocument OpenDna(ZipArchiveEntry entry, bool isBody)
            {
                string staged = Extract(entry, 7, FitProject.AssetLimit);
                string[] protectedInputs = path is null ? [] : [path];
                var document = isBody ? DnaDocument.OpenBody(staged, ownsSource: true, protectedInputs: protectedInputs) :
                    DnaDocument.Open(staged, ownsSource: true, protectedInputs: protectedInputs);
                temporary.Remove(staged);
                return document;
            }

            void ReadIdentitySculpt(DnaDocument active, HeadFitResidual residual, IdentitySculptLink sculpt)
            {
                if (!FitProject.HashFile(active.Source, token).Equals(sculpt.ActiveSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Identity 雕刻后的头部 DNA 校验失败。");
                var bytes = new byte[sculpt.RecipeLength];
                using (var input = Require(IdentitySculptFile).Open())
                using (var output = new MemoryStream(bytes, writable: true))
                    FitProject.Copy(input, output, bytes.Length, token);
                if (!PayloadHash(bytes, token).Equals(sculpt.RecipeSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Identity 雕刻配方的内容校验失败。");
                var recipe = HeadSculptResidualRecipe.Decode(bytes);
                recipe.ValidateHashes(sculpt.ReferenceSha256, manifest.GlobalFitResidual!.Sha256);
                DnaDocument? baseline = OpenDna(Require(IdentityReferenceFile), isBody: false);
                try
                {
                    baseline.GlobalFitResidual = residual with { Value = 1 };
                    recipe.ValidateReference(baseline, token);
                    string purePath = scratch();
                    temporary.Add(purePath);
                    using var pure = baseline.ApplyGlobalFitResidual(purePath, residual.Value, token);
                    string replayPath = scratch();
                    temporary.Add(replayPath);
                    using var replay = recipe.Replay(pure, active, replayPath, residual.Value, token);
                    if (!FitProject.HashFile(replay.Source, token).Equals(sculpt.ActiveSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Identity 雕刻配方无法重放为相同的 DNA。");
                    active.GlobalFitSculptRecipe = recipe;
                    active.OwnIdentitySculptBaseline(baseline);
                    baseline = null;
                }
                finally { baseline?.Dispose(); }
            }
        }
        finally
        {
            body?.Dispose();
            character?.Dispose();
            head?.Dispose();
            headFit?.Initial?.Dispose();
            headFit?.Fit.DeleteSource();
            foreach (string file in temporary)
                DnaDocument.DeleteScratch(file);
        }
    }

    private static ZipArchive OpenArchive(string path)
    {
        var file = OpenPackageStream(path);
        try
        {
            return new(file, ZipArchiveMode.Read);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static FileStream OpenPackageStream(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length <= FileLimit)
            return file;
        file.Dispose();
        throw new InvalidDataException("人物库记录超出大小上限。");
    }

    private static string Fingerprint(FileStream file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string sha = Convert.ToHexString(SHA256.HashData(file));
        token.ThrowIfCancellationRequested();
        file.Position = 0;
        return sha;
    }

    private static ZipArchive OpenSnapshotArchive(byte[] bytes)
    {
        if (bytes is not { Length: >= 22 and <= FusionBaseLimit })
            throw new InvalidDataException("内嵌混合底图超出大小上限。");
        return new(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
    }

    private static byte[] ReadSnapshotBytes(Stream input, long length, CancellationToken token)
    {
        if (length is < 22 or > FusionBaseLimit)
            throw new InvalidDataException("内嵌混合底图超出大小上限。");
        token.ThrowIfCancellationRequested();
        var bytes = new byte[(int)length];
        using var output = new MemoryStream(bytes, writable: true);
        FitProject.Copy(input, output, bytes.Length, token);
        return bytes;
    }

    private static string PayloadHash(byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        token.ThrowIfCancellationRequested();
        return hash;
    }

    private static HeadFitResidual ReadHeadResidual(ZipArchiveEntry entry, HeadResidualLink link, CancellationToken token)
    {
        var bytes = new byte[link.Length];
        using var input = entry.Open();
        using var output = new MemoryStream(bytes, writable: true);
        FitProject.Copy(input, output, bytes.Length, token);
        var residual = new HeadFitResidual(bytes, link.Value);
        if (!residual.IsValid || residual.Version != 1 ||
            !PayloadHash(bytes, token).Equals(link.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("拟合残差的内容校验失败。");
        return residual;
    }

    private static FusionBaseSnapshot ReadEmbeddedBase(ZipArchiveEntry entry, FusionBaseLink link, CancellationToken token)
    {
        using var input = entry.Open();
        byte[] bytes = ReadSnapshotBytes(input, link.Length, token);
        if (!PayloadHash(bytes, token).Equals(link.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("内嵌混合底图的内容校验失败。");
        using var archive = OpenSnapshotArchive(bytes);
        var manifest = ReadManifest(archive, token, out _, snapshot: true);
        if (manifest.SnapshotId != link.Id || manifest.Revision != link.Revision)
            throw new InvalidDataException("内嵌底图的标识或修订号与混合来源不匹配。");
        return new(ToEntry(link.Id, manifest), bytes);
    }

    private static void ValidateSnapshotEntry(LibraryCharacter entry, Manifest manifest)
    {
        if (manifest.SnapshotId != entry.Id || ToEntry(entry.Id, manifest) != entry)
            throw new InvalidDataException("内嵌底图与预设条目的标识、修订号或名称不一致。");
    }

    private static Manifest ReadManifest(ZipArchive archive, CancellationToken token, out MaterialTextureArchive.Index? maps,
        bool snapshot = false)
    {
        var entry = archive.GetEntry(ManifestFile);
        if (entry is null || entry.Length is < 2 or > ManifestLimit)
            throw new InvalidDataException("人物库记录缺少有效的配置。");
        using var input = entry.Open();
        using var data = new MemoryStream((int)entry.Length);
        FitProject.Copy(input, data, entry.Length, token);
        data.Position = 0;
        var manifest = JsonSerializer.Deserialize<Manifest>(data, JsonOptions);
        if (manifest is null || !SupportedManifest(manifest, snapshot))
            throw new InvalidDataException("人物库记录版本不受支持。");
        if (!ValidName(manifest.Name) || manifest.Revision == Guid.Empty || manifest.SavedAt == default ||
            manifest.FacePose is not { Length: > 0 and <= 4096 } || !manifest.BodyPose.IsSupported() ||
            !float.IsFinite(manifest.BeforeMm) || manifest.BeforeMm < 0 || manifest.Fusion is { IsValid: false } ||
            manifest.Appearance is { IsValid: false } || manifest.Surface is { IsValid: false } ||
            manifest.MaterialInstances is { IsValid: false } || manifest.ViewportLook is { IsValid: false } ||
            manifest.ViewportDisplay is { IsValid: false })
            throw new InvalidDataException("人物库记录的配置无效。");
        bool hasHeadProject = archive.GetEntry(HeadProjectFile) is not null;
        if (manifest.Version == 5 && !hasHeadProject)
            throw new InvalidDataException("人物库记录缺少拟合工程。");
        if (manifest.Version is 6 or 8 && hasHeadProject)
            throw new InvalidDataException("该人物档包含额外的 GLB 拟合工程。");
        if (snapshot && (hasHeadProject || archive.GetEntry(FaceFile) is not { Length: >= 7 and <= FitProject.AssetLimit } ||
                         archive.GetEntry(BodyFile) is not { Length: >= 7 and <= FitProject.AssetLimit }))
            throw new InvalidDataException("内嵌混合底图必须只保存已拟合的头身 DNA 和外观。");
        string[] required = [ManifestFile, BodyFile, hasHeadProject ? HeadProjectFile : FaceFile];
        if (manifest.SculptDraft is { } sculptDraft)
        {
            if (sculptDraft.Length is < 96 or > SculptDraft.SizeLimit || !ValidHash(sculptDraft.Sha256) ||
                archive.GetEntry(SculptDraftFile)?.Length != sculptDraft.Length)
                throw new InvalidDataException("人物库雕刻稿的长度或校验值无效。");
            required = [.. required, SculptDraftFile];
        }
        if (manifest.GlobalFitResidual is { } residual)
        {
            if (residual.Length is < 12 or > HeadFitResidual.SizeLimit || !float.IsFinite(residual.Value) ||
                residual.Value is < 0 or > 1 || residual.Sha256 is not { Length: 64 } || !residual.Sha256.All(Uri.IsHexDigit) ||
                archive.GetEntry(HeadResidualFile)?.Length != residual.Length)
                throw new InvalidDataException("拟合残差的长度、校验值或缩放记录无效。");
            required = [.. required, HeadResidualFile];
        }
        if (manifest.IdentitySculpt is { } sculpt)
        {
            if (sculpt.ReferenceLength is < 7 or > FitProject.AssetLimit ||
                sculpt.RecipeLength is <= 0 or > HeadSculptResidualRecipe.SizeLimit ||
                !ValidHash(sculpt.ReferenceSha256) || !ValidHash(sculpt.RecipeSha256) || !ValidHash(sculpt.ActiveSha256) ||
                archive.GetEntry(IdentityReferenceFile)?.Length != sculpt.ReferenceLength ||
                archive.GetEntry(IdentitySculptFile)?.Length != sculpt.RecipeLength)
                throw new InvalidDataException("Identity 雕刻配方或完整参考的长度和校验记录无效。");
            required = [.. required, IdentityReferenceFile, IdentitySculptFile];
        }
        if (manifest.EmbeddedBase is { } link)
        {
            if (manifest.Fusion is not { DonorRevisions: { } revisions } fusion ||
                link.Id != fusion.First || link.Revision != revisions.First ||
                link.Length is < 22 or > FusionBaseLimit || link.Sha256 is not { Length: 64 } ||
                !link.Sha256.All(Uri.IsHexDigit) || archive.GetEntry(FusionBaseFile)?.Length != link.Length)
                throw new InvalidDataException("内嵌混合底图的来源或长度无效。");
            required = [.. required, FusionBaseFile];
        }
        if (manifest.WardrobeSha256 is { } wardrobeHash)
        {
            if (!WardrobeRecipeArchive.ValidEntry(archive.GetEntry(WardrobeRecipeArchive.FileName), wardrobeHash))
                throw new InvalidDataException("人物库记录的衣橱配置无效。");
            required = [.. required, WardrobeRecipeArchive.FileName];
        }
        if (manifest.NativeOutfitPreview is { } outfit)
        {
            if (manifest.WardrobeSha256 is null || !NativeOutfitPreviewArchive.ValidEntry(archive.GetEntry(NativeOutfitPreviewArchive.FileName), outfit))
                throw new InvalidDataException("人物库原生 Outfit 缓存的配置或结构无效。");
            required = [.. required, NativeOutfitPreviewArchive.FileName];
        }
        if (manifest.Reference is { } reference)
        {
            if (string.IsNullOrWhiteSpace(reference.SourceName) || reference.SourceName.Length > 255 ||
                string.IsNullOrWhiteSpace(reference.HeadRecognition) || reference.HeadRecognition.Length > 160 ||
                !float.IsFinite(reference.Offset.X) || !float.IsFinite(reference.Offset.Y) || !float.IsFinite(reference.Offset.Z) ||
                !ValidDimensions(reference.Source) || !ValidDimensions(reference.Template) || !ValidDimensions(reference.Fitted))
                throw new InvalidDataException("人物库记录的原始 GLB 对照数据无效。");
            if (reference.BodyOnly is { } bodyOnly)
            {
                if (!ValidBodySource(reference, bodyOnly) || archive.GetEntry(BodySourceFile)?.Length != bodyOnly.Source.Length)
                    throw new InvalidDataException("身体源 GLB 的文件名、大小或来源索引无效。");
                required = [.. required, BodySourceFile];
            }
            else
                required = [.. required, SourceFile];
            if (reference.Split is { } split)
            {
                if (!ValidSplitSource(split.Head) || !ValidSplitSource(split.Body) || reference.SourceName != split.Head.Name ||
                    archive.GetEntry(SourceFile)?.Length != split.Head.Length ||
                    archive.GetEntry(BodySourceFile)?.Length != split.Body.Length)
                    throw new InvalidDataException("头身源 GLB 的文件名、大小或来源索引无效。");
                required = [.. required, BodySourceFile];
            }
        }
        maps = MaterialTextureArchive.ReadIndex(archive, manifest.MaterialTextureSha256, token);
        if (maps is not null)
            required = [.. required, .. maps.Files];
        if (archive.Entries.Count != required.Length || required.Any(name => archive.GetEntry(name) is null))
            throw new InvalidDataException("人物库记录的文件结构无效。");
        return manifest;
    }

    private static bool SupportedManifest(Manifest manifest, bool snapshot)
    {
        if (snapshot)
            return manifest is { Version: 3, SnapshotId: { } id, Reference: null, Fusion: null, EmbeddedBase: null,
                GlobalFitResidual: null, IdentitySculpt: null, ViewportLook: null, ViewportDisplay: null, NativeOutfitPreview: null,
                SculptDraft: null } && id != Guid.Empty;
        if (manifest.SnapshotId.HasValue || (manifest.Fusion?.EmbeddedBase == true) != (manifest.EmbeddedBase is not null) ||
            (manifest.Version is 4 or 6) != (manifest.GlobalFitResidual is not null) ||
            (manifest.Version == 6) != (manifest.IdentitySculpt is not null) ||
            (manifest.Version == 7) != (manifest.Reference?.Split is not null) ||
            (manifest.Version == 8) != (manifest.Reference?.BodyOnly is not null))
            return false;
        return manifest.Version switch
        {
            1 => manifest.EmbeddedBase is null && manifest.MaterialInstances is null,
            2 => manifest.EmbeddedBase is null && manifest.MaterialInstances is not null,
            3 => manifest.EmbeddedBase is not null,
            4 or 5 or 6 or 7 => true,
            8 => manifest is { Fusion: null, EmbeddedBase: null },
            _ => false
        };
    }

    private static bool ValidHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

    private static bool ValidSplitSource(WholeFitSourcePart? source) =>
        source is { Name.Length: > 0 and <= 255, Length: >= 28 and <= FitProject.AssetLimit } &&
        source.Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        Path.GetExtension(source.Name).Equals(".glb", StringComparison.OrdinalIgnoreCase) && ValidHash(source.Sha256);

    private static bool ValidBodySource(WholeFitReference reference, WholeFitBodySource body) =>
        reference.Split is null && ValidSplitSource(body.Source) && reference.SourceName == body.Source.Name &&
        reference.Offset.LengthSquared() <= WholeCharacterFit.BodyOnlyMaximumSourceOffset * WholeCharacterFit.BodyOnlyMaximumSourceOffset &&
        float.IsFinite(body.HeadPlacement.LengthSquared()) && body.HeadPlacement.LengthSquared() <= 4 &&
        float.IsFinite(body.SourceCollarGapMm) && body.SourceCollarGapMm is >= 0 and <= 4;

    private static void VerifySplitHeadProject(LibraryHeadFit? headFit, WholeFitReference reference, CancellationToken token)
    {
        if (headFit?.Fit is not { } fit || reference.Split is not { } split)
            return;
        if (fit.SourceName != split.Head.Name || fit.Stats.YawDegrees != 0 || fit.Regions.InputCenter != Vector3.Zero ||
            fit.Regions.InputToCm != 100 || fit.Regions.AlignedCenter != reference.Offset * 100 ||
            new FileInfo(fit.SourceFile).Length != split.Head.Length ||
            !FitProject.HashFile(fit.SourceFile, token).Equals(split.Head.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("头部拟合工程与头身分件来源不匹配。");
    }

    private static LibraryCharacter ToEntry(Guid id, Manifest manifest) =>
        new(id, manifest.Revision, manifest.Name, manifest.SavedAt) { HasSculptDraft = manifest.SculptDraft is not null };

    private static bool ValidDimensions(BodyDimensions value) =>
        ValidLength(value.ShoulderMm) && ValidLength(value.TorsoMm) && ValidLength(value.LeftArmMm) &&
        ValidLength(value.RightArmMm) && ValidLength(value.LegMm);

    private static bool ValidLength(float value) => float.IsFinite(value) && value > 0;

    private static void ValidatePose(DnaDocument head, float[] face, BodyPose body)
    {
        var channels = head.Metadata.Controls;
        if (!body.IsSupported() || face.Length != channels.Length || face.Length is 0 or > 4096)
            throw new InvalidDataException("保存的姿势与头身 DNA 不匹配。");
        for (int i = 0; i < face.Length; i++)
        {
            var channel = channels[i];
            if (!float.IsFinite(face[i]) || face[i] != 0 && (face[i] < channel.Minimum || face[i] > channel.Maximum))
                throw new InvalidDataException($"面部控制通道 {channel.Name} 的值超出范围。");
        }
    }

    private sealed class Stage(IProgress<ImportProgress> output, int from, int to) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => output.Report(new(from + value.Percent * (to - from) / 100, value.Stage));
    }
}
