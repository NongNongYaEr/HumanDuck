using System.Buffers;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal sealed record ProjectAnchor(int Corner, FitAnchor Point);
internal sealed record FitResidualLink(
    [property: JsonRequired] int Length,
    [property: JsonRequired] string Sha256,
    [property: JsonRequired] string BaselineSha256,
    [property: JsonRequired] float? ActiveValue);
internal sealed record FitSculptLink(
    [property: JsonRequired] int Length,
    [property: JsonRequired] string Sha256,
    [property: JsonRequired] string ActiveSha256);
internal sealed record FaceTrackingLink(
    [property: JsonRequired] int Length,
    [property: JsonRequired] string Sha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AppliedHeadSha256 = null);

internal sealed record FitProjectManifest(
    [property: JsonRequired] int Version,
    [property: JsonRequired] string SourceName,
    [property: JsonRequired] GlbFitStats Stats,
    [property: JsonRequired] GlbFitReview Regions,
    [property: JsonRequired] ProjectAnchor[] Anchors,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MouthAppearance? Mouth = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SurfaceAppearance? Surface = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WardrobeSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MaterialTextureSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UnrealMaterialInstances? MaterialInstances = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FitResidualLink? Residual = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FitSculptLink? Sculpt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FaceTrackingLink? FaceTracking = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] NoseOcclusionFitOutcome NoseOcclusion = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BodySha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SurfaceDraftSha256 = null);

internal sealed record ProjectFileVersion(long Length, DateTime Written)
{
    internal static ProjectFileVersion? Read(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new(file.Length, file.LastWriteTimeUtc) : null;
    }
}

internal static class FitProject
{
    internal const string Extension = ".hduck";
    internal const int ReadingMeshesPercent = 30;
    internal const string Filter = "Human鸭 拟合工程 (*.hduck)|*.hduck";
    private const string ManifestEntry = "fit.json", SourceEntry = "source.glb",
        BaselineEntry = "baseline.dna", CorrectedEntry = "corrected.dna", ResidualEntry = "head-fit-residual.bin",
        SculptEntry = "head-sculpt-recipe.json", FaceTrackingEntry = "face-tracking.json", BodyEntry = "body.dna";
    internal const int AssetLimit = 256 * 1024 * 1024;
    internal const long BaseFileLimit = 3L * AssetLimit + WardrobeRecipeArchive.SizeLimit +
        HeadFitResidual.SizeLimit + FaceTrackingArchive.SizeLimit + 1024 * 1024;
    private const string SurfaceDraftEntry = "surface-sculpt.bin";
    internal const long FileLimit = BaseFileLimit + MaterialTextureArchive.SizeLimit + AssetLimit + SculptDraft.SizeLimit;

    // Vector3 exposes its coordinates as fields.
    private static readonly JsonSerializerOptions JsonOptions = new() { IncludeFields = true };

    internal static bool IsProject(string path) =>
        string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase);

    internal static void SnapshotSource(string source, string scratch, CancellationToken token)
    {
        using var input = File.OpenRead(source);
        if (input.Length is < 28 or > AssetLimit)
            throw new InvalidDataException("GLB 文件大小超出支持范围（256 MiB）。");
        using var output = File.Create(scratch);
        Copy(input, output, input.Length, token);
    }

    internal static string? Save(string path, FitComparison fit, DnaDocument initial, DnaDocument active,
        ProjectAnchor[] anchors, CancellationToken token, IProgress<ImportProgress> progress, bool includeMaterialMaps = true,
        DnaDocument? matchedBody = null, bool hashActiveDna = false, SculptDraft? surfaceDraft = null,
        ProjectFileVersion? expectedVersion = null, Action<ProjectFileVersion>? committed = null)
    {
        if (!IsProject(path))
            throw new IOException("拟合工程文件名需要以 .hduck 结尾。");
        if (active.MaterialInstances is { IsValid: false })
            throw new InvalidDataException("UE 材质实例关联无效。");
        string target = Path.GetFullPath(path);
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".humanduck-{Guid.NewGuid():N}.tmp");
        try
        {
            token.ThrowIfCancellationRequested();
            var wardrobe = WardrobeRecipeArchive.Encode(active.WardrobeAppearance, token);
            string? activeHash;
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                if (wardrobe is not null)
                    WardrobeRecipeArchive.Write(archive, wardrobe, token);
                var tracking = fit.FaceTracking;
                bool appliedTracking = tracking?.AppliedEdits is not null;
                if (appliedTracking && initial == active)
                    throw new InvalidDataException("已应用的面部曲线需要保存原始与修正后的头部 DNA。");
                var activeResidual = active.GlobalFitResidual is { IsGlb: true } selected ? selected : null;
                var fullResidual = initial.GlobalFitResidual is { IsGlb: true } full ? full : null;
                var recipe = active.GlobalFitSculptRecipe;
                string? trackedSourceHash = AddFile(SourceEntry, fit.SourceFile, 12, "保存原始 GLB", tracking is not null);
                string? baselineHash = AddFile(BaselineEntry, initial.Source, 40, "保存初始拟合 DNA",
                    fullResidual is not null || initial == active && hashActiveDna);
                activeHash = initial == active ? baselineHash : AddFile(CorrectedEntry, active.Source, 70, "保存调整后的 DNA",
                    appliedTracking || recipe is not null || hashActiveDna);
                if (recipe is not null && (initial == active || initial.GlobalFitSculptRecipe is not null || activeResidual is null))
                    throw new InvalidDataException("局部雕刻缺少独立的完整拟合参考。");
                if (activeResidual is not null && (fullResidual is null || !activeResidual.IsValid ||
                    !ReferenceEquals(activeResidual.Samples, fullResidual.Samples) ||
                    recipe is null && (initial == active) != (activeResidual.Value == 1)))
                    throw new InvalidDataException("拟合残差和完整参考 DNA 不匹配。");
                FitResidualLink? residualLink = null;
                if (fullResidual is not null)
                {
                    if (!fullResidual.IsValid || fullResidual.Value != 1 || activeResidual is null && active.GlobalFitResidual is not null)
                        throw new InvalidDataException("拟合工程的完整残差参考无效。");
                    residualLink = new(fullResidual.Samples.Length, Convert.ToHexString(SHA256.HashData(fullResidual.Samples)),
                        baselineHash!, activeResidual?.Value);
                    using var input = new MemoryStream(fullResidual.Samples, writable: false);
                    using var output = archive.CreateEntry(ResidualEntry, CompressionLevel.Fastest).Open();
                    Copy(input, output, input.Length, token);
                }
                FitSculptLink? sculptLink = null;
                if (recipe is not null && residualLink is not null)
                {
                    recipe.ValidateHashes(residualLink.BaselineSha256, residualLink.Sha256);
                    byte[] bytes = recipe.Encode();
                    sculptLink = new(bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), activeHash!);
                    using var input = new MemoryStream(bytes, writable: false);
                    using var output = archive.CreateEntry(SculptEntry, CompressionLevel.Fastest).Open();
                    Copy(input, output, input.Length, token);
                }
                string? textureHash = null;
                if (includeMaterialMaps && active.MaterialMaps is { IsEmpty: false } maps)
                {
                    progress.Report(new(85, "保存本地材质贴图"));
                    textureHash = MaterialTextureArchive.Write(archive, maps, token);
                }
                FaceTrackingLink? trackingLink = null;
                if (tracking is not null)
                {
                    byte[] bytes = tracking.Encode(trackedSourceHash!);
                    trackingLink = new(bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), appliedTracking ? activeHash : null);
                    using var input = new MemoryStream(bytes, writable: false);
                    using var output = archive.CreateEntry(FaceTrackingEntry, CompressionLevel.Fastest).Open();
                    Copy(input, output, input.Length, token);
                }
                string? bodyHash = matchedBody is null ? null : AddFile(BodyEntry, matchedBody.Source, 90, "保存已匹配的身体 DNA", hash: true);
                string? draftHash = null;
                if (surfaceDraft is not null)
                {
                    if (matchedBody is null)
                        throw new InvalidDataException("整人雕刻稿需要随工程保存身体 DNA。");
                    using var input = new MemoryStream(surfaceDraft.Encode(), writable: false);
                    using var output = archive.CreateEntry(SurfaceDraftEntry, CompressionLevel.Fastest).Open();
                    draftHash = Copy(input, output, input.Length, token, hash: true);
                }
                using (var entry = archive.CreateEntry(ManifestEntry).Open())
                    JsonSerializer.Serialize(entry, new FitProjectManifest(appliedTracking ? 6 : trackingLink is not null ? 5 : sculptLink is not null ? 4 :
                        residualLink is not null ? 3 : active.MaterialInstances is null ? 1 : 2,
                        fit.SourceName, fit.Stats, fit.Regions,
                        anchors, active.Appearance == MouthAppearance.Default ? null : active.Appearance,
                        active.SurfaceAppearance, wardrobe?.Sha256, textureHash, active.MaterialInstances,
                        residualLink, sculptLink, trackingLink, fit.NoseOcclusion, bodyHash, draftHash), JsonOptions);

                string? AddFile(string name, string source, int percent, string stage, bool hash = false)
                {
                    progress.Report(new(percent, stage));
                    using var input = File.OpenRead(source);
                    using var output = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
                    return Copy(input, output, input.Length, token, hash);
                }
            }
            progress.Report(new(95, "写入拟合工程"));
            token.ThrowIfCancellationRequested();
            // Serialize just the commit. Two open windows can prepare their snapshots concurrently.
            var key = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(target.ToUpperInvariant()));
            using var gate = new Mutex(false, "HumanDuck.FitProject." + Convert.ToHexString(key));
            try { gate.WaitOne(); } catch (AbandonedMutexException) { }
            try
            {
                token.ThrowIfCancellationRequested();
                if (expectedVersion is not null && ProjectFileVersion.Read(target) != expectedVersion)
                    throw new IOException("原工程已在其他位置修改或移动。请用「拟合工程 → 另存工程为…」保留当前修改。");
                var version = committed is null ? null : ProjectFileVersion.Read(temporary);
                File.Move(temporary, target, overwrite: true);
                if (version is not null) committed!(version);
            }
            finally { gate.ReleaseMutex(); }
            return activeHash;
        }
        finally
        {
            DnaDocument.DeleteScratch(temporary);
        }
    }

    internal static (DnaDocument Active, Scene Preview, FitComparison Fit, DnaDocument? Initial, ProjectAnchor[] Anchors)
        Read(string path, Func<string> createScratch, CancellationToken token, IProgress<ImportProgress> progress,
            string? protectedArchive = null, Action<WholeCharacter>? receiveBody = null, string? publishedPath = null,
            Action<SculptDraft>? receiveDraft = null, Action<ProjectFileVersion>? opened = null)
    {
        string source = createScratch();
        DnaDocument? initial = null, corrected = null;
        try
        {
            token.ThrowIfCancellationRequested();
            progress.Report(new(8, "读取拟合工程"));
            using var file = File.OpenRead(path);
            if (file.Length > FileLimit)
                throw new InvalidDataException("拟合工程文件超出大小上限。");
            using var archive = new ZipArchive(file, ZipArchiveMode.Read);
            var wardrobeEntry = archive.GetEntry(WardrobeRecipeArchive.FileName);
            bool hasCorrection = archive.GetEntry(CorrectedEntry) is not null;
            var manifest = ReadManifest(RequireEntry(ManifestEntry));
            var residualEntry = manifest.Residual is null ? null : RequireEntry(ResidualEntry);
            var sculptEntry = manifest.Sculpt is null ? null : RequireEntry(SculptEntry);
            var trackingEntry = manifest.FaceTracking is null ? null : RequireEntry(FaceTrackingEntry);
            var bodyEntry = manifest.BodySha256 is null ? null : RequireEntry(BodyEntry);
            var draftEntry = manifest.SurfaceDraftSha256 is null ? null : RequireEntry(SurfaceDraftEntry);
            if (draftEntry is not null && (bodyEntry is null || protectedArchive is not null ||
                draftEntry.Length is < 96 or > SculptDraft.SizeLimit || !IsHash(manifest.SurfaceDraftSha256)))
                throw new InvalidDataException("工程雕刻稿的长度或校验信息无效。");
            if (bodyEntry is not null && (protectedArchive is not null || !IsHash(manifest.BodySha256) || bodyEntry.Length is < 7 or > AssetLimit))
                throw new InvalidDataException("拟合工程内的身体 DNA 索引无效。");
            var textureIndex = MaterialTextureArchive.ReadIndex(archive, manifest.MaterialTextureSha256, token);
            if (protectedArchive is not null && textureIndex is not null)
                throw new InvalidDataException("人物库的本地贴图须保存在人物记录中。");
            if (sculptEntry is not null && !hasCorrection ||
                archive.Entries.Count != 3 + (hasCorrection ? 1 : 0) + (wardrobeEntry is null ? 0 : 1) +
                    (residualEntry is null ? 0 : 1) + (sculptEntry is null ? 0 : 1) + (trackingEntry is null ? 0 : 1) +
                    (textureIndex is null ? 0 : 1 + textureIndex.Items.Length) + (bodyEntry is null ? 0 : 1) + (draftEntry is null ? 0 : 1) ||
                archive.Entries.Select(entry => entry.FullName).Distinct(StringComparer.Ordinal).Count() != archive.Entries.Count)
                throw new InvalidDataException("拟合工程内的文件结构无效。");
            if (manifest.WardrobeSha256 is null ? wardrobeEntry is not null :
                !WardrobeRecipeArchive.ValidEntry(wardrobeEntry, manifest.WardrobeSha256))
                throw new InvalidDataException("拟合工程的服饰配置索引无效。");
            var wardrobe = wardrobeEntry is null ? null : WardrobeRecipeArchive.Read(wardrobeEntry, manifest.WardrobeSha256!, token);
            var materialMaps = MaterialTextureArchive.Read(archive, textureIndex, token);
            string? sourceHash = Extract(RequireEntry(SourceEntry), source, 28, token, hash: trackingEntry is not null);
            FaceTrackingArchive? tracking = null;
            if (manifest.FaceTracking is { } trackingLink)
            {
                if (trackingEntry!.Length != trackingLink.Length)
                    throw new InvalidDataException("面部追踪草稿与长度记录不匹配。");
                var bytes = new byte[trackingLink.Length];
                using (var input = trackingEntry.Open())
                using (var output = new MemoryStream(bytes, writable: true))
                    Copy(input, output, bytes.Length, token);
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(trackingLink.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("面部追踪草稿的内容校验失败。");
                tracking = FaceTrackingArchive.Decode(bytes, sourceHash!);
                if ((tracking.AppliedEdits is not null) != (manifest.Version == 6))
                    throw new InvalidDataException("面部追踪草稿的应用状态与拟合工程版本不符。");
            }
            progress.Report(new(ReadingMeshesPercent, "恢复原始 GLB 和初始拟合"));
            var original = GlbReader.Read(source, token, readBaseColor: tracking?.CreatorCustomHead == true && materialMaps?.Face?.BaseColor is not null, headReference: true);
            original = GlbBaseColors.Preview(original, token);
            var aligned = manifest.Regions.AlignSource(original, manifest.Stats.YawDegrees, token);
            if (!IsFinite(aligned.Minimum) || !IsFinite(aligned.Maximum))
                throw new InvalidDataException("工程中的原头对齐参数无效。");
            initial = OpenDna(RequireEntry(BaselineEntry), manifest.Residual is not null, out var baselineHash);
            var neutral = initial.Evaluate(initial.NeutralControls());
            foreach (var anchor in manifest.Anchors)
            {
                var fitted = anchor.Point.Fitted;
                var input = anchor.Point.Source;
                if (!ValidPoint(fitted, neutral) || !ValidPoint(input, aligned) ||
                    !neutral.Parts.Any(part => part.Node == "head_lod0_mesh" && fitted.Triangle >= part.FirstIndex &&
                        fitted.Triangle < part.FirstIndex + part.IndexCount) ||
                    !(Vector3.Distance(fitted.Position(neutral), input.Position(aligned)) <= 0.015f))
                    throw new InvalidDataException("拟合工程中的锚点与网格不匹配。");
            }

            Scene preview = neutral;
            string? correctedHash = null;
            if (hasCorrection)
            {
                progress.Report(new(68, "恢复调整后的 DNA"));
                corrected = OpenDna(RequireEntry(CorrectedEntry), manifest.FaceTracking?.AppliedHeadSha256 is not null || sculptEntry is not null, out correctedHash);
                preview = corrected.Evaluate(corrected.NeutralControls());
                if (initial.Metadata.LodCount != corrected.Metadata.LodCount ||
                    !initial.Metadata.Controls.SequenceEqual(corrected.Metadata.Controls) ||
                    neutral.Vertices.Length != preview.Vertices.Length || !neutral.Parts.SequenceEqual(preview.Parts) ||
                    !neutral.Indices.AsSpan().SequenceEqual(preview.Indices))
                    throw new InvalidDataException("工程中的初始和修正 DNA 拓扑或面部通道不匹配。");
            }
            if (manifest.FaceTracking?.AppliedHeadSha256 is { } appliedHead &&
                !string.Equals(correctedHash, appliedHead, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("已应用的面部曲线与当前头部 DNA 不匹配。");
            if (manifest.Residual is { } residualLink)
            {
                if (residualEntry!.Length != residualLink.Length ||
                    sculptEntry is null && (corrected is null) != (residualLink.ActiveValue == 1) ||
                    !string.Equals(baselineHash, residualLink.BaselineSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("拟合残差和完整参考 DNA 不匹配。");
                var samples = new byte[residualLink.Length];
                using var input = residualEntry.Open();
                using var output = new MemoryStream(samples, writable: true);
                Copy(input, output, samples.Length, token);
                var residual = new HeadFitResidual(samples, 1);
                if (residual is not { IsGlb: true, IsValid: true } ||
                    !Convert.ToHexString(SHA256.HashData(samples)).Equals(residualLink.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("拟合残差的内容校验失败。");
                initial.GlobalFitResidual = residual;
                if (corrected is not null && residualLink.ActiveValue is { } value)
                    corrected.GlobalFitResidual = residual with { Value = value };
            }
            if (manifest.Sculpt is { } sculpt)
            {
                if (sculptEntry!.Length != sculpt.Length || corrected?.GlobalFitResidual is not { } activeResidual ||
                    !string.Equals(correctedHash, sculpt.ActiveSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("局部雕刻和当前结果的校验值不匹配。");
                var bytes = new byte[sculpt.Length];
                using (var input = sculptEntry.Open())
                using (var output = new MemoryStream(bytes, writable: true))
                    Copy(input, output, bytes.Length, token);
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(sculpt.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("局部雕刻配方的内容校验失败。");
                var recipe = HeadSculptResidualRecipe.Decode(bytes);
                recipe.ValidateHashes(manifest.Residual!.BaselineSha256, manifest.Residual.Sha256);
                progress.Report(new(83, "验证局部雕刻重放"));
                string purePath = createScratch();
                string? replayPath = null;
                try
                {
                    using var pure = initial.ApplyGlobalFitResidual(purePath, activeResidual.Value, token);
                    replayPath = createScratch();
                    using var replay = recipe.Replay(pure, corrected, replayPath, activeResidual.Value, token);
                    if (!HashFile(replay.Source, token).Equals(sculpt.ActiveSha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("当前头部和局部雕刻配方无法重放为相同的 DNA。");
                    corrected.GlobalFitSculptRecipe = recipe;
                }
                finally
                {
                    DnaDocument.DeleteScratch(purePath);
                    if (replayPath is not null)
                        DnaDocument.DeleteScratch(replayPath);
                }
            }
            token.ThrowIfCancellationRequested();
            SculptDraft? surfaceDraft = null;
            if (draftEntry is not null)
            {
                using var input = draftEntry.Open();
                var bytes = new byte[checked((int)draftEntry.Length)];
                using var output = new MemoryStream(bytes, writable: true);
                if (Copy(input, output, bytes.Length, token, hash: true) != manifest.SurfaceDraftSha256)
                    throw new InvalidDataException("工程雕刻稿内容校验失败。");
                surfaceDraft = SculptDraft.Decode(bytes, token);
                surfaceDraft.Head.CheckBasis((corrected ?? initial).ReadSculptBasis(token));
            }
            if (bodyEntry is not null)
            {
                string? bodyPath = receiveBody is null ? null : createScratch();
                DnaDocument? body = null;
                try
                {
                    string? bodyHash = Extract(bodyEntry, bodyPath, 7, token, hash: true);
                    if (!string.Equals(bodyHash, manifest.BodySha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("拟合工程内的身体 DNA 校验失败。");
                    if (receiveBody is not null)
                    {
                        body = DnaDocument.OpenBody(bodyPath!, ownsSource: true, protectedInputs: [publishedPath ?? path]);
                        surfaceDraft?.Body.CheckBasis(body.ReadSculptBasis(token));
                        var character = WholeCharacter.FromMatchedBody(corrected ?? initial, body, preview, token);
                        receiveBody(character);
                        body = null;
                        bodyPath = null;
                    }
                }
                finally
                {
                    body?.Dispose();
                    if (bodyPath is not null) DnaDocument.DeleteScratch(bodyPath);
                }
            }
            if (surfaceDraft is not null) receiveDraft?.Invoke(surfaceDraft);
            opened?.Invoke(new(file.Length, File.GetLastWriteTimeUtc(path)));
            return (corrected ?? initial, preview, new(aligned, neutral, manifest.Stats, manifest.Regions, source,
                manifest.SourceName, tracking, manifest.NoseOcclusion), corrected is null ? null : initial, manifest.Anchors);

            ZipArchiveEntry RequireEntry(string name) => archive.GetEntry(name) ??
                throw new InvalidDataException($"拟合工程缺少 {name}。");

            DnaDocument OpenDna(ZipArchiveEntry entry, bool hash, out string? digest)
            {
                string scratch = createScratch();
                try
                {
                    digest = Extract(entry, scratch, 7, token, hash);
                    var document = DnaDocument.Open(scratch, ownsSource: true,
                        protectedInputs: protectedArchive is null ? [publishedPath ?? path] : [path, protectedArchive]);
                    document.Appearance = manifest.Mouth ?? MouthAppearance.Default;
                    document.SurfaceAppearance = manifest.Surface;
                    document.WardrobeAppearance = wardrobe;
                    document.MaterialMaps = materialMaps;
                    document.MaterialInstances = manifest.MaterialInstances;
                    return document;
                }
                catch
                {
                    DnaDocument.DeleteScratch(scratch);
                    throw;
                }
            }
        }
        catch
        {
            corrected?.Dispose();
            initial?.Dispose();
            DnaDocument.DeleteScratch(source);
            throw;
        }
    }

    private static FitProjectManifest ReadManifest(ZipArchiveEntry entry)
    {
        if (entry.Length is < 2 or > 64 * 1024)
            throw new InvalidDataException("拟合工程的配置大小无效。");
        using var stream = entry.Open();
        using var data = new MemoryStream();
        Copy(stream, data, entry.Length, CancellationToken.None);
        data.Position = 0;
        var manifest = JsonSerializer.Deserialize<FitProjectManifest>(data, JsonOptions);
        if (manifest is not { Version: >= 1 and <= 6 } ||
            (manifest.Version >= 5) != (manifest.FaceTracking is not null) ||
            manifest.Version < 5 && ((manifest.Version >= 3) != (manifest.Residual is not null) ||
                (manifest.Version == 4) != (manifest.Sculpt is not null) ||
                manifest.Version < 3 && (manifest.Version == 2) != (manifest.MaterialInstances is not null)))
            throw new InvalidDataException("不支持此拟合工程版本。");
        if (manifest.FaceTracking is { } tracking && (tracking.Length is < 2 or > FaceTrackingArchive.SizeLimit ||
            !IsHash(tracking.Sha256) || (manifest.Version == 6) != IsHash(tracking.AppliedHeadSha256) ||
            manifest.Version == 5 && tracking.AppliedHeadSha256 is not null))
            throw new InvalidDataException("面部追踪草稿的长度或校验值无效。");
        if (manifest.Residual is { } residual &&
            (residual.Length is < 64 or > HeadFitResidual.SizeLimit ||
            !IsHash(residual.Sha256) || !IsHash(residual.BaselineSha256) ||
            residual.ActiveValue is { } value && (!float.IsFinite(value) || value is < 0 or > 1)))
            throw new InvalidDataException("拟合残差的长度、校验值或缩放值无效。");
        if (manifest.Sculpt is { } sculpt &&
            (sculpt.Length is <= 0 or > HeadSculptResidualRecipe.SizeLimit || !IsHash(sculpt.Sha256) ||
            !IsHash(sculpt.ActiveSha256) || manifest.Residual?.ActiveValue is null))
            throw new InvalidDataException("局部雕刻的长度、校验值或缩放记录无效。");
        if (manifest.Mouth?.IsValid == false || manifest.Surface?.IsValid == false || manifest.MaterialInstances?.IsValid == false)
            throw new InvalidDataException("拟合工程的材质设置无效。");
        if (string.IsNullOrWhiteSpace(manifest.SourceName) || manifest.SourceName.Length > 255 ||
            manifest.SourceName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            manifest.Anchors is null || manifest.Anchors.Length > FitReviewPanel.AnchorNames.Length ||
            manifest.Anchors.Any(anchor => anchor is null || (uint)anchor.Corner >= FitReviewPanel.AnchorNames.Length) ||
            manifest.Anchors.Select(anchor => anchor.Corner).Distinct().Count() != manifest.Anchors.Length ||
            manifest.Stats.YawDegrees is not (0 or 90 or 180 or 270) || !Enum.IsDefined(manifest.NoseOcclusion) ||
            !IsFinite(manifest.Regions.InputCenter) || !IsFinite(manifest.Regions.AlignedCenter) ||
            !float.IsFinite(manifest.Regions.InputToCm) || manifest.Regions.InputToCm <= 0)
            throw new InvalidDataException("拟合工程的配置无效。");
        return manifest;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

    internal static (DnaDocument Active, Scene Preview, FitComparison Fit, DnaDocument? Initial, ProjectAnchor[] Anchors)
        ReadRematchedCopy(string source, string destination, string templates, Func<string> scratch, bool preserveHeadSize,
            CancellationToken token, IProgress<ImportProgress> progress, Action<WholeCharacter> receiveBody)
    {
        string target = Path.GetFullPath(destination);
        if (!IsProject(target) || File.Exists(target) || string.Equals(Path.GetFullPath(source), target, StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择尚未使用的 .hduck 文件名来保存配身副本。");
        string staging = Path.Combine(Path.GetDirectoryName(target)!, $".humanduck-{Guid.NewGuid():N}{Extension}");
        try
        {
            WriteCopy();
            WholeCharacter? character = null;
            var verified = Read(staging, scratch, token, new MappedImportProgress(progress, 76, 95),
                receiveBody: value => character = value, publishedPath: target);
            try
            {
                if (character is null)
                    throw new InvalidDataException("配身副本缺少身体 DNA。");
                token.ThrowIfCancellationRequested();
                File.Move(staging, target, overwrite: false);
                receiveBody(character);
                return verified;
            }
            catch
            {
                character?.Dispose();
                verified.Initial?.Dispose();
                verified.Active.Dispose();
                verified.Fit.DeleteSource();
                throw;
            }
        }
        finally { DnaDocument.DeleteScratch(staging); }

        void WriteCopy()
        {
            var input = Read(source, scratch, token, new MappedImportProgress(progress, 0, 22));
            using var head = input.Active;
            using var initial = input.Initial;
            try
            {
                var result = ImportedHeadAssembly.Match(head, initial, input.Fit, templates, scratch, token,
                    new MappedImportProgress(progress, 22, 58), preserveHeadSize);
                using var character = result.Character;
                using var newHead = ReferenceEquals(head, result.Head) ? null : result.Head;
                using var newInitial = ReferenceEquals(initial, result.Initial) ? null : result.Initial;
                Save(staging, result.Fit!, result.Initial ?? result.Head, result.Head, input.Anchors,
                    token, new MappedImportProgress(progress, 58, 76), matchedBody: character.Body);
            }
            finally { input.Fit.DeleteSource(); }
        }
    }

    internal static string HashFile(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = File.OpenRead(path);
        return Copy(input, Stream.Null, input.Length, token, hash: true)!;
    }

    private static bool ValidPoint(SurfacePoint point, Scene mesh) =>
        point.Triangle >= 0 && point.Triangle % 3 == 0 && point.Triangle <= mesh.Indices.Length - 3 &&
        IsFinite(point.Weights) && point.Weights.X >= -1e-6f && point.Weights.Y >= -1e-6f && point.Weights.Z >= -1e-6f &&
        MathF.Abs(point.Weights.X + point.Weights.Y + point.Weights.Z - 1) <= 0.0001f;

    private static string? Extract(ZipArchiveEntry entry, string? path, int minimum, CancellationToken token, bool hash)
    {
        if (entry.Length < minimum || entry.Length > AssetLimit)
            throw new InvalidDataException($"拟合工程内的 {entry.Name} 大小无效。");
        using var input = entry.Open();
        using var output = path is null ? null : File.Create(path);
        return Copy(input, output ?? Stream.Null, entry.Length, token, hash);
    }

    internal static string? Copy(Stream source, Stream destination, long length, CancellationToken token, bool hash = false)
    {
        token.ThrowIfCancellationRequested();
        using var digest = hash ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Clamp(length, 1, 128 * 1024));
        try
        {
            while (length > 0)
            {
                token.ThrowIfCancellationRequested();
                int read = source.Read(buffer, 0, (int)Math.Min(length, buffer.Length));
                if (read == 0)
                    throw new InvalidDataException("输入文件提前结束。");
                digest?.AppendData(buffer, 0, read);
                destination.Write(buffer, 0, read);
                length -= read;
            }
            token.ThrowIfCancellationRequested();
            if (source.ReadByte() != -1)
                throw new InvalidDataException("输入文件长度与记录不符。");
            return digest is null ? null : Convert.ToHexString(digest.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
