using System.Diagnostics;
using System.Drawing;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal sealed record UnrealLumenRenderInfo(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("sha256")] string? Sha256,
    [property: JsonPropertyName("engine_version")] string? EngineVersion,
    [property: JsonPropertyName("renderer")] string? Renderer,
    [property: JsonPropertyName("rhi")] string? Rhi,
    [property: JsonPropertyName("components")] string[]? Components,
    [property: JsonPropertyName("character_lods")] Dictionary<string, int>? CharacterLods,
    [property: JsonPropertyName("skin_materials")] JsonElement? SkinMaterials,
    [property: JsonPropertyName("face_materials")] Dictionary<string, string[]>? FaceMaterials,
    [property: JsonPropertyName("creator_environment")] JsonElement? CreatorEnvironment,
    [property: JsonPropertyName("light_count")] int LightCount,
    [property: JsonPropertyName("warnings")] string[]? Warnings,
    [property: JsonPropertyName("renderer_settings")] JsonElement? RendererSettings,
    [property: JsonPropertyName("error")] string? Error)
{
    public double ElapsedSeconds { get; init; }
}

internal static class UnrealLumenPreview
{
    private const string HostPrefix = "HumanDuck-Lumen-";
    private const string ResultName = "render-result.json";
    private const string ImageName = "render.png";
    private static string BundledModules => Path.Combine(AppContext.BaseDirectory, "UE", "HumanDuckOffline", "Binaries", "Win64", "UnrealEditor.modules");

    internal static string? FindEditor(string? preferred)
    {
        if (MatchesReceiver(preferred))
            return preferred;
        var standard = UnrealIdentityImport.FindLocalEditor(null);
        return MatchesReceiver(standard) ? standard : null;
    }

    internal static bool MatchesReceiver(string? editor)
    {
        if (!HasRenderer(editor))
            return false;
        try { return ReadEngineBuildId(editor!) == UnrealIdentityImport.ReadBuildId(BundledModules); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { return false; }
    }

    private static bool HasRenderer(string? editor) => UnrealIdentityImport.IsEditor(editor) &&
        File.Exists(Path.Combine(Path.GetDirectoryName(editor)!, "UnrealEditor.exe"));

    private static string ReadEngineBuildId(string editor) =>
        UnrealIdentityImport.ReadBuildId(Path.Combine(Path.GetDirectoryName(editor)!, "UnrealEditor.modules"));

    internal static async Task<(Bitmap Image, UnrealLumenRenderInfo Info)> RenderAsync(string editor, UnrealLumenScene scene,
        DnaDocument head, WholeCharacter character, string name, bool nativeFacialGrooms, Func<string> createScratch,
        IProgress<ImportProgress> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var elapsed = Stopwatch.StartNew();
        var host = CreateHost();
        try
        {
            var (target, request, output) = await PrepareHostAsync(host, editor, scene, head, character, name,
                nativeFacialGrooms, createScratch, progress, token).ConfigureAwait(false);
            progress.Report(new(60, "本机 UE 正在离屏渲染 Lumen"));
            try
            {
                await UnrealCharacterTransfer.RenderLumenAsync(target, request, output, token).ConfigureAwait(false);
            }
            catch (IOException error)
            {
                var details = TryReadResult(output)?.Error ?? UnrealIdentityImport.LastLogError(Path.Combine(output, "Unreal-Lumen.log"));
                if (string.IsNullOrWhiteSpace(details))
                    throw;
                throw new IOException("本机 UE 未生成 Lumen 预览。\n" + details, error);
            }
            token.ThrowIfCancellationRequested();
            var report = TryReadResult(output);
            if (report is not { SchemaVersion: 1, Success: true, Width: > 0 and <= 2048, Height: > 0 and <= 2048 } ||
                report.Components is not { } components || !components.Contains("Face") || !components.Contains("Body") ||
                report.Renderer != "lumen-hardware-raytracing" || report.Rhi != "D3D12 SM6" ||
                report.Width != scene.Resolution.Width || report.Height != scene.Resolution.Height)
                throw new InvalidDataException("UE 没有返回完整的整人 Lumen 预览报告。");
            if (scene.Lighting.CreatorEnvironment is { } environment)
            {
                if (report.CreatorEnvironment is not { ValueKind: JsonValueKind.Object } readback ||
                    !readback.TryGetProperty("name", out var loadedEnvironment) || loadedEnvironment.GetString() != environment ||
                    report.LightCount < 1)
                    throw new InvalidDataException("UE 没有加载所选的 Creator 灯光关卡。");
            }
            else if (report.LightCount != scene.Lighting.Lights.Length)
                throw new InvalidDataException("UE 没有装配完整的预览灯光。");
            if (report.CharacterLods is not { } lods || !lods.TryGetValue("Face", out int faceLod) ||
                faceLod != scene.CharacterLod || !lods.TryGetValue("Body", out int bodyLod) ||
                bodyLod != character.BodyLodForPreview(scene.CharacterLod))
                throw new InvalidDataException("UE 预览未使用完整的头身细节级别。");

            progress.Report(new(96, "正在读回 Lumen 预览图"));
            using var stream = File.OpenRead(Path.Combine(output, ImageName));
            if (stream.Length is < 32 or > 32 * 1024 * 1024 ||
                !Convert.ToHexString(SHA256.HashData(stream)).Equals(report.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("UE 返回的预览图校验失败。");
            stream.Position = 0;
            using var image = Image.FromStream(stream, useEmbeddedColorManagement: true, validateImageData: true);
            if (image.Width != report.Width || image.Height != report.Height)
                throw new InvalidDataException("UE 返回的预览图尺寸与报告不一致。");
            var bitmap = new Bitmap(image);
            if (scene.Camera.MirrorHorizontally)
                bitmap.RotateFlip(RotateFlipType.RotateNoneFlipX);
            return (bitmap, report with { ElapsedSeconds = elapsed.Elapsed.TotalSeconds });
        }
        finally { await DeleteHostAsync(host).ConfigureAwait(false); }
    }

    internal static DirectoryInfo CreateHost() => Directory.CreateTempSubdirectory(HostPrefix);

    private static async Task<(UnrealTarget Target, string Request, string Output)> PrepareHostAsync(
        DirectoryInfo host, string editor, UnrealLumenScene scene, DnaDocument head, WholeCharacter character,
        string name, bool nativeFacialGrooms, Func<string> createScratch, IProgress<ImportProgress> progress,
        CancellationToken token)
    {
        VerifyPreviewEditor(editor);
        string package = Path.Combine(host.FullName, "Character.hdue");
        progress.Report(new(4, "准备 Lumen 人物快照"));
        var packageProgress = new Progress<ImportProgress>(value => progress.Report(new(4 + value.Percent / 5, value.Stage)));
        await Task.Run(() => UnrealCharacterPackage.Write(package, name, head, character.Body, createScratch, token,
            packageProgress, nativeFacialGrooms: nativeFacialGrooms), token).ConfigureAwait(false);
        return await AssemblePackagedHostAsync(host, editor, scene, package, progress, live: false, token).ConfigureAwait(false);
    }

    internal static string VerifyPreviewEditor(string editor)
    {
        if (!HasRenderer(editor))
            throw new FileNotFoundException("找不到本机 UE 渲染程序，请选择 UnrealEditor-Cmd.exe 所在的完整 UE 安装。");
        string receiver = UnrealIdentityImport.ReadBuildId(BundledModules);
        string engine = ReadEngineBuildId(editor);
        if (receiver != engine)
            throw new InvalidDataException($"Lumen 预览使用的 UE BuildId 为 {engine}，当前角色装配插件对应 {receiver}。请选择匹配的 UE 安装。");
        return engine;
    }

    internal static async Task<(UnrealTarget Target, string Request, string Output)> AssemblePackagedHostAsync(
        DirectoryInfo host, string editor, UnrealLumenScene scene, string package, IProgress<ImportProgress> progress,
        bool live, CancellationToken token, UnrealLumenAssemblyCache? cache = null, string? materialProject = null)
    {
        var projectHost = cache?.Host ?? host;
        string contentRequest = Path.Combine(projectHost.FullName, "HumanDuck-PreviewProject.json");
        string? previewSource = Environment.GetEnvironmentVariable("HUMANDUCK_PREVIEW_SOURCE_PROJECT");
        if (previewSource is null || !Path.IsPathFullyQualified(previewSource) ||
            !string.Equals(Path.GetExtension(previewSource), ".uproject", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(previewSource))
            previewSource = UnrealCharacterTransfer.ReadTarget()?.Project;
        string? sourceProject = materialProject ?? previewSource;
        if (sourceProject is not null)
        {
            await File.WriteAllTextAsync(contentRequest, JsonSerializer.Serialize(new
            {
                schema_version = 1, source_project = sourceProject, dependency_project = materialProject is null ? null : previewSource
            }), token).ConfigureAwait(false);
        }
        else if (File.Exists(contentRequest))
            File.Delete(contentRequest);

        UnrealTarget target;
        string blueprint;
        if (cache is not null && cache.TryGetAssembly(out var cachedProject, out blueprint))
        {
            target = new(cachedProject, editor);
            progress.Report(new(55, "已读取本机 UE 人物装配缓存"));
        }
        else
        {
            string project = Path.Combine(projectHost.FullName, $"HumanDuckLumen{Guid.NewGuid():N}.uproject");
            target = new(project, editor);
            WriteProject(project, receiverEnabled: true);
            var config = Directory.CreateDirectory(Path.Combine(projectHost.FullName, "Config"));
            string settings = "[HTTP]\nbEnableHttp=false\n[Analytics]\nbEnabled=false\n";
            if (live)
                settings += "[/Script/EngineSettings.GameMapsSettings]\nEditorStartupMap=/Engine/Maps/Entry\n";
            File.WriteAllText(Path.Combine(config.FullName, "DefaultEngine.ini"), settings);
            progress.Report(new(25, "正在后台装配头身和材质"));
            await UnrealCharacterTransfer.EnsurePluginAsync(target, token).ConfigureAwait(false);
            blueprint = await UnrealCharacterTransfer.ImportAsync(target, package, token, disableEos: true).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!live)
                WriteProject(project, receiverEnabled: false);
            cache?.MarkAssemblyReady(project, blueprint);
        }
        token.ThrowIfCancellationRequested();
        string request = Path.Combine(host.FullName, "render-request.json");
        await File.WriteAllTextAsync(request, JsonSerializer.Serialize(scene with { Blueprint = blueprint }), token).ConfigureAwait(false);
        return (target, request, Path.Combine(host.FullName, "Render"));
    }

    private static void WriteProject(string path, bool receiverEnabled)
    {
        var plugins = new[] { "PythonScriptPlugin", "EditorScriptingUtilities", "MetaHumanCharacter", "MetaHumanSDK",
            "MetaHumanCoreTech", "RigLogic" }.Select(name => new { Name = name, Enabled = true });
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            FileVersion = 3,
            EngineAssociation = "5.8",
            Plugins = plugins.Concat([
                new { Name = "HumanDuckOffline", Enabled = receiverEnabled },
                new { Name = "Fab", Enabled = false },
                new { Name = "Bridge", Enabled = false },
                new { Name = "UdpMessaging", Enabled = false },
                new { Name = "TcpMessaging", Enabled = false }
            ])
        }));
    }

    private static UnrealLumenRenderInfo? TryReadResult(string output)
    {
        try
        {
            var file = new FileInfo(Path.Combine(output, ResultName));
            return file.Exists && file.Length is > 0 and <= 64 * 1024
                ? JsonSerializer.Deserialize<UnrealLumenRenderInfo>(File.ReadAllText(file.FullName)) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static async Task<bool> DeleteHostAsync(DirectoryInfo host)
    {
        if (host.Parent is null || !host.Parent.FullName.TrimEnd(Path.DirectorySeparatorChar).Equals(
            Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
            !host.Name.StartsWith(HostPrefix, StringComparison.Ordinal))
            return false;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                host.Refresh();
                if (!host.Exists)
                    return true;
                if ((host.Attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
                await Task.Run(() => host.Delete(recursive: true)).ConfigureAwait(false);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A just-exited editor, shader worker or log reader may release its handle shortly.
                await Task.Delay((attempt + 1) * 200).ConfigureAwait(false);
            }
        }
        return !Directory.Exists(host.FullName);
    }
}
