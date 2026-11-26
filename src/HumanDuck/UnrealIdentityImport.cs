using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace HumanDuck;

internal enum IdentityHeadImportKind { Embedded, ConformedDonor }
internal readonly record struct IdentityFitOptions(bool UseEyeMeshes, bool UseTeethMesh, bool UseMetricScale);
internal readonly record struct IdentityHeadExport(IdentityHeadImportKind Kind, HeadFitResidual? Residual);

internal static partial class UnrealIdentityImport
{
    private const string EditorName = "UnrealEditor-Cmd.exe";
    private const string HostPrefix = "HumanDuck-Identity-";
    private const string ProjectFile = "IdentityBridge.uproject";
    private const string HostConfig = "Config/DefaultEngine.ini";
    private const string ModuleManifest = "Binaries/Win64/UnrealEditor.modules";
    private const string ModuleFile = "Binaries/Win64/UnrealEditor-HumanDuckIdentityBridge.dll";
    private const string HeadFile = "Identity-Head.dna";
    private const string ResidualFile = "Identity-Head-Delta.bin";
    private const string ReportFile = "Identity-DNA.json";

    internal static string? FindLocalEditor(string? configured)
    {
        if (IsEditor(configured))
            return configured;
        string standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Epic Games", "UE_5.8", "Engine", "Binaries", "Win64", EditorName);
        return IsEditor(standard) ? standard : null;
    }

    internal static bool IsEditor(string? path) => path is not null && Path.IsPathFullyQualified(path) &&
        Path.GetFileName(path).Equals(EditorName, StringComparison.OrdinalIgnoreCase) && File.Exists(path);

    internal static async Task<IdentityHeadExport> ExportHeadAsync(string identityAsset, string editor, string? donor,
        string? body, string destination, CancellationToken token, IdentityFitOptions options = default)
    {
        if (!IsEditor(editor))
            throw new InvalidDataException("请选择本机 UE 的 UnrealEditor-Cmd.exe。");
        var (content, package) = LocateAsset(identityAsset);
        var host = PrepareHost(editor, token);
        try
        {
            string output = Directory.CreateDirectory(Path.Combine(host.FullName, "Output")).FullName;
            string log = Path.Combine(host.FullName, "IdentityBridge.log");
            var start = new ProcessStartInfo(editor) { WorkingDirectory = host.FullName,
                UseShellExecute = false, CreateNoWindow = true };
            foreach (string argument in new[] { Path.Combine(host.FullName, ProjectFile), "-run=HumanDuckIdentityExport",
                "-abslog=" + log, "-IdentityPackage=" + package, "-Output=" + output, "-unattended", "-nullrhi", "-nop4",
                "-nosplash", "-nosound", "-NoLiveCoding", "-NoTraceServer", "-NoTelemetry", "-NoAnalytics", "-NoMessageBus",
                "-NoCrashDialog", "-DDC=NoShared", "-DDC-ForceMemoryCache", "-NoZenAutoLaunch", "-NoEpicPortal",
                "-ini:Engine:[HTTP]:bEnableHttp=false" })
                start.ArgumentList.Add(argument);
            if (donor is not null)
            {
                start.ArgumentList.Add("-HeadDonor=" + Path.GetFullPath(donor));
                start.ArgumentList.Add("-ExportGlobalDelta");
            }
            if (body is not null)
                start.ArgumentList.Add("-BodyReference=" + Path.GetFullPath(body));
            if (options.UseEyeMeshes)
                start.ArgumentList.Add("-UseEyeMeshes");
            if (options.UseTeethMesh)
                start.ArgumentList.Add("-UseTeethMesh");
            if (options.UseMetricScale)
                start.ArgumentList.Add("-UseMetricScale");
            start.ArgumentList.Add("-SourceContent=" + content);
            token.ThrowIfCancellationRequested();
            int exitCode = await RunEditorAsync(start, token).ConfigureAwait(false);
            var report = ReadReport(Path.Combine(output, ReportFile));
            if (exitCode != 0 || !report.Success)
                throw new InvalidDataException(ExportFailure(report.Status, report.Message, log, exitCode));
            var kind = report.Mode switch
            {
                null or "embedded" => IdentityHeadImportKind.Embedded,
                "conformed_donor" => IdentityHeadImportKind.ConformedDonor,
                _ => throw new InvalidDataException("UE 桥接返回了未知的 Identity 导入方式。")
            };
            if (kind == IdentityHeadImportKind.ConformedDonor && (report.Options.HasValue || options != default) &&
                report.Options != options)
                throw new InvalidDataException("Identity 桥接未确认所选拟合选项。请为本机 UE 重建 Identity 桥接后重试。");
            var head = new FileInfo(Path.Combine(output, HeadFile));
            if (!head.Exists || head.Length is < 7 or > FitProject.AssetLimit)
                throw new InvalidDataException("UE 没有返回有效大小的 Identity 头部 DNA。");
            HeadFitResidual? residual = null;
            if (kind == IdentityHeadImportKind.ConformedDonor && report.Residual.HasValue)
            {
                var (name, length, value) = report.Residual.Value;
                string path = Path.Combine(output, ResidualFile);
                if (name != ResidualFile || length is < 12 or > HeadFitResidual.SizeLimit ||
                    !File.Exists(path) || new FileInfo(path).Length != length)
                    throw new InvalidDataException("UE 返回的拟合残差记录不完整。");
                residual = new HeadFitResidual(File.ReadAllBytes(path), value);
                if (!residual.IsValid || residual.Version != 1)
                    throw new InvalidDataException("UE 返回的拟合残差格式无效。");
            }
            File.Copy(head.FullName, destination, overwrite: true);
            return new(kind, residual);
        }
        finally { DeleteHost(host); }
    }

    private static readonly string[] HostFiles = [ProjectFile, HostConfig, ModuleManifest, ModuleFile];

    internal static string ValidateHostBundle(string editor)
    {
        string bundle = Path.Combine(AppContext.BaseDirectory, "UE", "IdentityBridge");
        if (HostFiles.Any(relative => !File.Exists(Path.Combine(bundle, relative))))
            throw new FileNotFoundException("当前开发版缺少 Identity 桥接模块。请为本机 UE 构建桥接后再构建 Human鸭。");
        string bridgeId = ReadBuildId(Path.Combine(bundle, ModuleManifest));
        string engineId = ReadBuildId(Path.Combine(Path.GetDirectoryName(editor)!, "UnrealEditor.modules"));
        if (!bridgeId.Equals(engineId, StringComparison.Ordinal))
            throw new InvalidDataException($"Identity 桥接 BuildId {bridgeId} 与本机 UE 的 {engineId} 不一致。请用所选 UE 重建桥接。");
        return bundle;
    }

    private static DirectoryInfo PrepareHost(string editor, CancellationToken token)
    {
        string bundle = ValidateHostBundle(editor);
        token.ThrowIfCancellationRequested();
        var host = Directory.CreateTempSubdirectory(HostPrefix);
        try
        {
            foreach (string relative in HostFiles)
            {
                token.ThrowIfCancellationRequested();
                string target = Path.Combine(host.FullName, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(bundle, relative), target);
            }
            return host;
        }
        catch
        {
            DeleteHost(host);
            throw;
        }
    }

    private static async Task<int> RunEditorAsync(ProcessStartInfo start, CancellationToken token)
    {
        using var process = Process.Start(start) ?? throw new IOException("无法启动本机 UE 命令行编辑器。");
        try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }

        token.ThrowIfCancellationRequested();
        return process.ExitCode;
    }

    internal static (string Content, string Package) LocateAsset(string asset)
    {
        if (!Path.IsPathFullyQualified(asset) || !Path.GetExtension(asset).Equals(".uasset", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(asset))
            throw new InvalidDataException("请选择 UE 项目 Content 目录中的 Identity .uasset。");
        asset = Path.GetFullPath(asset);
        for (var folder = new FileInfo(asset).Directory; folder is not null; folder = folder.Parent)
        {
            if (!folder.Name.Equals("Content", StringComparison.OrdinalIgnoreCase) || folder.Parent is not { } project ||
                !project.EnumerateFiles("*.uproject", SearchOption.TopDirectoryOnly).Any())
                continue;
            string relative = Path.GetRelativePath(folder.FullName, asset);
            string package = "/Game/" + Path.ChangeExtension(relative, null)!.Replace('\\', '/');
            return (folder.FullName, package);
        }
        throw new InvalidDataException("找不到此 Identity 所属项目的 Content 目录和 .uproject。请在原项目 Content 中选择该资产。");
    }

    internal static string ReadBuildId(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > 2 * 1024 * 1024)
            throw new InvalidDataException("无法读取 UE 或 Identity 桥接模块的 BuildId。");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (!document.RootElement.TryGetProperty("BuildId", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { Length: > 0 } value)
            throw new InvalidDataException("UE 模块记录缺少 BuildId。");
        return value;
    }

    private static (bool Success, string? Status, string? Message, string? Mode, IdentityFitOptions? Options,
        (string? Name, int Length, float Value)? Residual) ReadReport(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > 64 * 1024)
            return default;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return default;
            return (root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True,
                ReadString("status"), ReadString("message"), ReadString("mode"), ReadOptions(), ReadResidual());

            string? ReadString(string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;

            IdentityFitOptions? ReadOptions()
            {
                if (!root.TryGetProperty("fit_options", out var fit) || fit.ValueKind != JsonValueKind.Object)
                    return null;
                bool? eyes = ReadFlag("use_eye_meshes"), teeth = ReadFlag("use_teeth_mesh"), metric = ReadFlag("use_metric_scale");
                return eyes.HasValue && teeth.HasValue && metric.HasValue ? new(eyes.Value, teeth.Value, metric.Value) : null;

                bool? ReadFlag(string key) => fit.TryGetProperty(key, out var flag) && flag.ValueKind is
                    JsonValueKind.True or JsonValueKind.False ? flag.GetBoolean() : null;
            }

            (string? Name, int Length, float Value)? ReadResidual()
            {
                if (!root.TryGetProperty("global_delta_basis", out _))
                    return null;
                int length = root.TryGetProperty("global_delta_basis_bytes", out var count) &&
                    count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out int bytes) ? bytes : 0;
                float value = root.TryGetProperty("global_delta_initial", out var initial) &&
                    initial.ValueKind == JsonValueKind.Number && initial.TryGetSingle(out float parsed) ? parsed : float.NaN;
                return (ReadString("global_delta_basis"), length, value);
            }
        }
        catch (JsonException) { return default; }
    }

    private static string ExportFailure(string? status, string? message, string log, int exitCode)
    {
        return status switch
        {
            "missing_dna" or "not_rigged" => "所选 Identity 尚无绑定 DNA。请在 UE 中完成绑定后再导入。",
            "donor_required" => "所选 Identity 已解算。请填写完整头部模板 DNA，用本地绑定拟合。",
            "invalid_donor" => "头部模板 DNA 与本机 UE 5.8 头部绑定不兼容。请选择完整的头部模板 DNA。",
            "invalid_body_reference" => "身体 DNA 与本机 UE 5.8 整人拟合不兼容。请选择与头部模板配套的身体 DNA。",
            "missing_face" => "所选 Identity 没有面部组件。",
            "invalid_conform" => "所选 Identity 缺少可读取的中性解算网格。请在 UE 中检查面部解算结果。",
            "missing_eye_meshes" => "所选 Identity 缺少解算眼球网格。可关闭「使用解算眼球网格」后重试。",
            "missing_teeth_mesh" => "所选 Identity 缺少解算牙齿网格。可关闭「使用解算牙齿网格」后重试。",
            "creator_unavailable" => "本机 UE 未能初始化 MetaHuman Creator 组件或本地模型。",
            "not_identity" => "所选 UE 资产不是 MetaHuman Identity。",
            "identity_not_found" => "UE 无法从原项目 Content 加载所选 Identity。",
            "invalid_source" or "invalid_package" => "UE 无法识别所选 Identity 的项目 Content 路径。",
            _ => message ?? LastLogError(log) ?? $"UE 桥接未返回可用的 Identity 数据（退出码 {exitCode}）。"
        };
    }

    internal static string? LastLogError(string path)
    {
        if (!File.Exists(path))
            return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        file.Seek(Math.Max(0, file.Length - 64 * 1024), SeekOrigin.Begin);
        using var reader = new StreamReader(file, Encoding.UTF8);
        var last = reader.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries)
            .LastOrDefault(line => line.Contains("Error:", StringComparison.OrdinalIgnoreCase));
        return last is { Length: > 320 } ? last[..320] : last;
    }

    private static void DeleteHost(DirectoryInfo host)
    {
        if (host.Parent is null || !host.Parent.FullName.TrimEnd(Path.DirectorySeparatorChar).Equals(
            Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
            !host.Name.StartsWith(HostPrefix, StringComparison.Ordinal))
            return;
        try { host.Delete(recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
