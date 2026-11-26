using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace HumanDuck;

internal sealed class UnrealFaceAnimation
{
    private const string Exporter = "ExportHumanDuckFaceAnimation.py";
    private const int SampleRate = 120, MaximumSamples = 2_000_000;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly int controlCount;
    private readonly (int Index, float[] Values)[] channels;
    internal string Name { get; }
    internal string Package { get; }
    internal double DurationSeconds { get; }
    internal int CurveCount => channels.Length;
    internal int IgnoredCurveCount { get; }
    internal int BoneTrackCount { get; }
    internal bool IsAdditive { get; }

    private sealed record Curve(string Name, float[] Values);
    private sealed record Report(bool Success, string? Error, int Version, string Name, string Package,
        double DurationSeconds, int SampleRate, Curve[] Curves, int IgnoredCurveCount, int BoneTrackCount,
        bool IsAdditive = false);

    private UnrealFaceAnimation(Report report, string?[] dnaCurves, string package)
    {
        if (report.Version != 1 || report.Package != package || string.IsNullOrWhiteSpace(report.Name) || report.Name.Length > 160 ||
            !double.IsFinite(report.DurationSeconds) || report.DurationSeconds is <= 0 or > 30 || report.SampleRate != SampleRate ||
            report.Curves is not { Length: > 0 } || report.IgnoredCurveCount < 0 || report.BoneTrackCount < 0)
            throw new InvalidDataException("UE 动画采样报告格式无效。");

        int frames = (int)Math.Ceiling(report.DurationSeconds * SampleRate) + 1;
        if ((long)frames * report.Curves.Length > MaximumSamples)
            throw new InvalidDataException("UE 面部曲线采样超过容量。");
        var mapping = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < dnaCurves.Length; i++)
            if (dnaCurves[i] is { } name && !mapping.TryAdd(name, i))
                throw new InvalidDataException("头部 DNA 中有重复的 UE 动画曲线名。");

        channels = new (int, float[])[report.Curves.Length];
        for (int i = 0; i < report.Curves.Length; i++)
        {
            var curve = report.Curves[i];
            if (curve is null || string.IsNullOrEmpty(curve.Name) || !mapping.Remove(curve.Name, out int index) ||
                curve.Values is not { } values || values.Length != frames ||
                values.Any(value => !float.IsFinite(value) || value is < 0 or > 1))
                throw new InvalidDataException("UE 曲线与当前头部 DNA 或采样范围不匹配。");
            channels[i] = (index, values);
        }
        controlCount = dnaCurves.Length;
        Name = report.Name;
        Package = report.Package;
        DurationSeconds = report.DurationSeconds;
        IgnoredCurveCount = report.IgnoredCurveCount;
        BoneTrackCount = report.BoneTrackCount;
        IsAdditive = report.IsAdditive;
    }

    internal float[] Sample(double seconds)
    {
        if (!double.IsFinite(seconds))
            throw new ArgumentOutOfRangeException(nameof(seconds));
        var controls = new float[controlCount];
        if (seconds > DurationSeconds)
            return controls;
        double time = Math.Clamp(seconds, 0, DurationSeconds);
        int last = channels[0].Values.Length - 1;
        int first = Math.Min((int)(time * SampleRate), last - 1);
        double start = (double)first / SampleRate;
        double end = Math.Min((double)(first + 1) / SampleRate, DurationSeconds);
        float amount = end > start ? (float)Math.Clamp((time - start) / (end - start), 0, 1) : 1;
        foreach (var (index, values) in channels)
            controls[index] = values[first] + (values[first + 1] - values[first]) * amount;
        return controls;
    }

    internal static Task<UnrealFaceAnimation> ReadAsync(string asset, string editor, DnaDocument head,
        CancellationToken token)
    {
        if (head.Metadata.RawAnimationCurves is not { Length: > 0 } dnaCurves || dnaCurves.All(name => name is null))
            throw new InvalidDataException("当前头部 DNA 没有可用的 UE 原始动画通道。");
        return UnrealAnimationAsset.ExportAsync(asset, editor, "FaceAnimation", Exporter,
            (content, package) => new { content, package, curves = dnaCurves.OfType<string>() },
            async (host, package, cancel) =>
            {
                using var stream = File.OpenRead(Path.Combine(host, "FaceAnimationResult.json"));
                var report = await JsonSerializer.DeserializeAsync<Report>(stream, JsonOptions, cancel).ConfigureAwait(false);
                if (report?.Success != true)
                    throw new InvalidDataException(ExportError(report?.Error));
                return new UnrealFaceAnimation(report, dnaCurves, package);
            }, token);
    }

    private static string ExportError(string? error) => error switch
    {
        "invalid_content" => "无法只读挂载源 UE 项目的 Content 目录。",
        "not_sequence" => "所选资产无法加载为 UE AnimSequence。",
        "additive" => "此 AnimSequence 的面部叠加类型或基准方式超出支持范围。",
        "additive_base" => "此面部叠加动画缺少可用的基准序列或基准帧。",
        "duration" => "UE 动画预览支持大于 0 秒、最长 30 秒的片段。",
        "no_curves" => "这个 AnimSequence 没有与当前头部 DNA 对应的面部曲线。",
        "sample_limit" => "此片段的曲线太多或过长。请在 UE 中截取较短的片段后重试。",
        "invalid_value" => "UE 返回了无法读取的面部曲线值。",
        _ => "UE 未能采样所选面部动画。"
    };
}

internal static class UnrealAnimationAsset
{
    internal static async Task<T> ExportAsync<T>(string asset, string editor, string job, string exporter,
        Func<string?, string, object> request, Func<string, string, CancellationToken, Task<T>> read,
        CancellationToken token)
    {
        if (!UnrealIdentityImport.IsEditor(editor))
            throw new InvalidDataException("请选择本机 UE 的 UnrealEditor-Cmd.exe。");
        string script = Path.Combine(AppContext.BaseDirectory, "UE", exporter);
        if (!File.Exists(script))
            throw new FileNotFoundException("当前构建缺少 UE 动画采样脚本。", script);
        var (content, package) = LocateAsset(asset, editor);
        token.ThrowIfCancellationRequested();
        var host = Directory.CreateTempSubdirectory($"HumanDuck-{job}-");
        try
        {
            string project = Path.Combine(host.FullName, $"{job}.uproject");
            string stagedScript = Path.Combine(host.FullName, exporter);
            string log = Path.Combine(host.FullName, $"{job}.log");
            string result = Path.Combine(host.FullName, $"{job}Result.json");
            File.WriteAllText(project, """
                {"FileVersion":3,"EngineAssociation":"5.8","Plugins":[{"Name":"PythonScriptPlugin","Enabled":true},
                {"Name":"MetaHumanCharacter","Enabled":true},{"Name":"UdpMessaging","Enabled":false},
                {"Name":"TcpMessaging","Enabled":false}]}
                """);
            File.Copy(script, stagedScript);
            File.WriteAllText(Path.Combine(host.FullName, $"{job}Request.json"), JsonSerializer.Serialize(request(content, package)));

            var start = new ProcessStartInfo(editor) { WorkingDirectory = Path.GetDirectoryName(editor)!,
                UseShellExecute = false, CreateNoWindow = true };
            foreach (string argument in new[] { project, "-run=pythonscript", "-script=" + stagedScript,
                "-abslog=" + log, "-unattended", "-nullrhi", "-nop4", "-nosplash", "-nosound", "-NoLiveCoding",
                "-NoTraceServer", "-NoTelemetry", "-NoAnalytics", "-NoMessageBus", "-NoCrashDialog", "-NoEpicPortal",
                "-DDC=(ProjectPak,InstalledProjectPak,EnginePak=InstalledEnginePak,HumanDuckLocal=(Type=FileSystem,CommandLineOverride=HumanDuckDDCPath))",
                "-HumanDuckDDCPath=" + Path.Combine(host.FullName, "DDC"), "-DDC-NoDefaultGraph", "-DDC-ForceMemoryCache",
                "-NoZenAutoLaunch", "-ini:Engine:[HTTP]:bEnableHttp=false" })
                start.ArgumentList.Add(argument);
            token.ThrowIfCancellationRequested();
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
            if (process.ExitCode != 0 || new FileInfo(result) is not { Exists: true, Length: > 0 and <= 48 * 1024 * 1024 })
                throw new IOException(ReadLogError(log) ?? $"本机 UE 未生成动画采样（退出码 {process.ExitCode}）。");
            return await read(host.FullName, package, token).ConfigureAwait(false);
        }
        finally
        {
            try { host.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static (string? Content, string Package) LocateAsset(string asset, string editor)
    {
        if (!Path.IsPathFullyQualified(asset) || !Path.GetExtension(asset).Equals(".uasset", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(asset))
            throw new InvalidDataException("请选择本机 UE 项目或 MetaHuman Creator 内容中的 AnimSequence .uasset。");
        asset = Path.GetFullPath(asset);
        string installed = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(editor)!, "..", "..",
            "Plugins", "MetaHuman", "MetaHumanCharacter", "Content"));
        if (asset.StartsWith(Path.TrimEndingDirectorySeparator(installed) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase))
            return (null, PackageName("MetaHumanCharacter", installed));

        for (var folder = new FileInfo(asset).Directory; folder is not null; folder = folder.Parent)
            if (folder.Name.Equals("Content", StringComparison.OrdinalIgnoreCase) && folder.Parent is { } project &&
                project.EnumerateFiles("*.uproject", SearchOption.TopDirectoryOnly).Any())
                return (folder.FullName, PackageName("Game", folder.FullName));
        throw new InvalidDataException("找不到此动画所属项目的 Content 目录和 .uproject。");

        string PackageName(string mount, string content) =>
            $"/{mount}/" + Path.ChangeExtension(Path.GetRelativePath(content, asset), null)!.Replace('\\', '/');
    }

    private static string? ReadLogError(string log)
    {
        if (!File.Exists(log))
            return null;
        using var file = File.OpenRead(log);
        file.Seek(Math.Max(0, file.Length - 64 * 1024), SeekOrigin.Begin);
        using var reader = new StreamReader(file, Encoding.UTF8);
        string? line = reader.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries)
            .LastOrDefault(value => value.Contains("Error:", StringComparison.OrdinalIgnoreCase));
        return line is { Length: > 300 } ? line[..300] : line;
    }
}
