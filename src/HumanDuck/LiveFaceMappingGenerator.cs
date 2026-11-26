using System.Diagnostics;
using System.Text.Json;

namespace HumanDuck;

internal static class LiveFaceMappingGenerator
{
    internal static Task<AppleArkitLiveLinkMapping> GenerateAsync(string editor, IReadOnlyList<string?> dnaCurves,
        CancellationToken token) =>
        UnrealPreviewBridge.RunAsync(editor, "LiveFace", "HumanDuckLiveFaceMapping", "LiveFaceMapping.json", "ARKit 表情映射",
            null, (result, cancel) => AppleArkitLiveLinkMapping.ReadAsync(result, dnaCurves, cancel), token);
}

internal static class UnrealPreviewBridge
{
    internal sealed record OutfitInputs(string Head, string Body);
    private const string HostPrefix = "HumanDuck-Preview-";
    private const string Project = "IdentityBridge.uproject";
    private const string Modules = "Binaries/Win64/UnrealEditor.modules";
    private static readonly string[] BridgeFiles =
        [Project, "Config/DefaultEngine.ini", Modules, "Binaries/Win64/UnrealEditor-HumanDuckIdentityBridge.dll"];
    private static readonly TimeSpan GenerationTimeout = TimeSpan.FromMinutes(2);
    private static readonly string[] ReceiverFiles =
        ["HumanDuckOffline.uplugin", Modules, "Binaries/Win64/UnrealEditor-HumanDuckOffline.dll"];

    internal static async Task<T> RunAsync<T>(string editor, string job, string commandlet, string report, string operation,
        object? request, Func<string, CancellationToken, Task<T>> read, CancellationToken token, OutfitInputs? outfitInputs = null)
    {
        token.ThrowIfCancellationRequested();
        if (!UnrealIdentityImport.IsEditor(editor))
            throw new InvalidDataException("请选择本机 UE 的 UnrealEditor-Cmd.exe。");
        bool outfit = outfitInputs is not null;
        string bundle = Path.Combine(AppContext.BaseDirectory, "UE", outfit ? "HumanDuckOffline" : "IdentityBridge");
        var files = outfit ? ReceiverFiles : BridgeFiles;
        if (files.Any(relative => !File.Exists(Path.Combine(bundle, relative))))
            throw new FileNotFoundException(outfit ? "当前版本缺少本机 UE 套装拟合组件。" :
                "当前开发版缺少本机 UE 预览桥接。请为所选 UE 构建 Identity 桥接后重建 Human鸭。");
        string bridgeId = UnrealIdentityImport.ReadBuildId(Path.Combine(bundle, Modules));
        string engineId = UnrealIdentityImport.ReadBuildId(Path.Combine(Path.GetDirectoryName(editor)!, "UnrealEditor.modules"));
        if (bridgeId != engineId)
            throw new InvalidDataException($"预览桥接 BuildId {bridgeId} 与本机 UE 的 {engineId} 不一致。请用所选 UE 重建桥接。");

        var host = Directory.CreateTempSubdirectory(HostPrefix + job + "-");
        try
        {
            string project = Path.Combine(host.FullName, outfit ? "OutfitPreview.uproject" : Project);
            string installation = outfit ? Path.Combine(host.FullName, "Plugins", "HumanDuckOffline") : host.FullName;
            foreach (string relative in files)
            {
                token.ThrowIfCancellationRequested();
                string target = Path.Combine(installation, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(bundle, relative), target);
            }
            if (outfitInputs is { } dna)
            {
                await File.WriteAllTextAsync(project, """
                    {"FileVersion":3,"DisableEnginePluginsByDefault":true,"Plugins":[
                        {"Name":"HumanDuckOffline","Enabled":true},{"Name":"Interchange","Enabled":true},
                        {"Name":"InterchangeEditor","Enabled":true},{"Name":"ControlRigSpline","Enabled":true},
                        {"Name":"UdpMessaging","Enabled":false},
                        {"Name":"TcpMessaging","Enabled":false}]}
                    """, token).ConfigureAwait(false);
                await CopyDnaAsync(dna.Head, "Head.dna").ConfigureAwait(false);
                await CopyDnaAsync(dna.Body, "Body.dna").ConfigureAwait(false);
            }
            string result = Path.Combine(host.FullName, report);
            string log = Path.Combine(host.FullName, job + ".log");
            var start = new ProcessStartInfo(editor)
            {
                WorkingDirectory = host.FullName, UseShellExecute = false, CreateNoWindow = true
            };
            foreach (string argument in new[]
            {
                project, "-run=" + commandlet, "-Output=" + result, "-abslog=" + log,
                "-unattended", "-nullrhi", "-nop4", "-nosplash", "-nosound", "-NoLiveCoding", "-NoTraceServer", "-NoTelemetry",
                "-NoAnalytics", "-NoMessageBus", "-NoCrashDialog", "-NoEpicPortal",
                "-DDC=(ProjectPak,InstalledProjectPak,EnginePak=InstalledEnginePak,HumanDuckLocal=(Type=FileSystem,CommandLineOverride=HumanDuckDDCPath))",
                "-HumanDuckDDCPath=" + Path.Combine(host.FullName, "DDC"), "-DDC-NoDefaultGraph", "-DDC-ForceMemoryCache",
                "-NoZenAutoLaunch", "-ini:Engine:[HTTP]:bEnableHttp=false"
            })
                start.ArgumentList.Add(argument);
            if (request is not null)
            {
                string requestPath = Path.Combine(host.FullName, job + "Request.json");
                await File.WriteAllTextAsync(requestPath, JsonSerializer.Serialize(request), token).ConfigureAwait(false);
                start.ArgumentList.Add("-Request=" + requestPath);
            }

            token.ThrowIfCancellationRequested();
            using var process = Process.Start(start) ?? throw new IOException("无法启动本机 UE 命令行编辑器。");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            var timeout = outfit ? TimeSpan.FromMinutes(6) : GenerationTimeout;
            deadline.CancelAfter(timeout);
            try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                throw new TimeoutException($"本机 UE 处理{operation}超过 {timeout.TotalMinutes:0} 分钟。");
            }

            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || !File.Exists(result))
                throw new IOException(UnrealIdentityImport.LastLogError(log) ??
                    $"本机 UE 未生成{operation}（退出码 {process.ExitCode}）。");
            return await read(result, token).ConfigureAwait(false);

            async Task CopyDnaAsync(string source, string name)
            {
                await using var input = File.OpenRead(source);
                if (input.Length is < 7 or > 256 * 1024 * 1024)
                    throw new InvalidDataException("当前人物的 DNA 超出套装拟合范围。");
                await using var output = new FileStream(Path.Combine(host.FullName, name), FileMode.CreateNew, FileAccess.Write);
                await input.CopyToAsync(output, token).ConfigureAwait(false);
            }
        }
        finally { DeleteHost(host); }
    }

    private static void DeleteHost(DirectoryInfo host)
    {
        if (host.Parent is null || !Path.TrimEndingDirectorySeparator(host.Parent.FullName).Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase) ||
            !host.Name.StartsWith(HostPrefix, StringComparison.Ordinal))
            return;
        try
        {
            if (!host.Attributes.HasFlag(FileAttributes.ReparsePoint))
                host.Delete(recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
