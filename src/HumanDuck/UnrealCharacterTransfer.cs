using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace HumanDuck;

internal sealed record UnrealTarget(string Project, string Editor)
{
    internal bool IsAvailable => Path.IsPathFullyQualified(Project) && Path.IsPathFullyQualified(Editor) &&
        string.Equals(Path.GetExtension(Project), ".uproject", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path.GetFileName(Editor), "UnrealEditor-Cmd.exe", StringComparison.OrdinalIgnoreCase) &&
        File.Exists(Project) && File.Exists(Editor);
}

internal static class UnrealCharacterTransfer
{
    private static string TargetSetting => Path.Combine(
        WorkspacePaths.UserData, "ue-target.json");
    private static string BundledPlugin => Path.Combine(AppContext.BaseDirectory, "UE", "HumanDuckOffline", "HumanDuckOffline.uplugin");
    internal static bool SupportsAssemblyProfiles { get; } = ReadPluginVersion(BundledPlugin) >= 16;

    internal static UnrealTarget? ReadTarget()
    {
        try
        {
            var setting = new FileInfo(TargetSetting);
            if (setting.Exists && setting.Length <= 32 * 1024)
            {
                var target = JsonSerializer.Deserialize<UnrealTarget>(File.ReadAllText(setting.FullName));
                if (target is { Project: not null, Editor: not null, IsAvailable: true })
                    return target;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    internal static void SaveTarget(UnrealTarget target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(TargetSetting)!);
        File.WriteAllText(TargetSetting, JsonSerializer.Serialize(target));
    }

    internal static async Task EnsurePluginAsync(UnrealTarget target, CancellationToken token,
        bool requireAppearance = false)
    {
        if (!target.IsAvailable)
            throw new IOException("UE 项目或 UnrealEditor-Cmd.exe 已找不到，请重新设置。");
        string plugin = Path.Combine(Path.GetDirectoryName(target.Project)!, "Plugins", "HumanDuckOffline",
            "HumanDuckOffline.uplugin");
        bool update = requireAppearance || ReadPluginVersion(BundledPlugin) > ReadPluginVersion(plugin);
        if (!File.Exists(plugin) || update)
        {
            token.ThrowIfCancellationRequested();
            // Let the installer finish its folder swap before honoring cancellation.
            await RunScriptAsync("Install-HumanDuckUE.ps1", "安装或更新 UE 离线装配插件", target, CancellationToken.None,
                update ? ["-UpdateKnownPlugin"] : []).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
    }

    private static int? ReadPluginVersion(string descriptor)
    {
        try
        {
            var file = new FileInfo(descriptor);
            if (!file.Exists || file.Length > 32 * 1024)
                return null;
            using var document = JsonDocument.Parse(File.ReadAllText(descriptor));
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("Version", out var version) &&
                version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int value) ? value : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static async Task<string> ImportAsync(UnrealTarget target, string package, CancellationToken token,
        UnrealAssemblyProfile profile = UnrealAssemblyProfile.Full, bool disableEos = false)
    {
        string[] arguments = ["-Package", package, "-Assemble"];
        if (profile != UnrealAssemblyProfile.Full)
            arguments = [.. arguments, "-MinimumLod", ((int)profile).ToString(System.Globalization.CultureInfo.InvariantCulture)];
        if (disableEos)
            arguments = [.. arguments, "-NoEOS"];
        string output = await RunScriptAsync("Import-HumanDuckCharacter.ps1", "导入并装配 UE 角色",
            target, token, arguments).ConfigureAwait(false);
        return output.Split('\n', StringSplitOptions.TrimEntries)
            .FirstOrDefault(line => line.StartsWith("/Game/HumanDuck/", StringComparison.Ordinal)) ??
            throw new IOException("UE 已退出，但导入脚本未返回蓝图路径。请检查目标项目 Saved/HumanDuckImport 下的日志。");
    }

    internal static Task RenderLumenAsync(UnrealTarget target, string request, string output, CancellationToken token) =>
        RunScriptAsync("Render-HumanDuckLumen.ps1", "渲染 UE Lumen 预览", target, token,
            "-Request", request, "-OutputDirectory", output);

    internal static Task RenderLiveLumenAsync(UnrealTarget target, string request, string output, CancellationToken token) =>
        RunScriptAsync("Render-HumanDuckLumen.ps1", "运行 UE 实时预览", target, token,
            "-Request", request, "-OutputDirectory", output, "-Live", "-LiveOwnerPid", Environment.ProcessId.ToString());

    private static async Task<string> RunScriptAsync(string script, string operation, UnrealTarget target,
        CancellationToken token, params string[] arguments)
    {
        string receiver = Path.Combine(AppContext.BaseDirectory, "UE", script);
        if (!File.Exists(receiver))
            throw new FileNotFoundException($"找不到随程序附带的 {script}。", receiver);

        var info = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        // Windows PowerShell must resolve its own built-in modules when the app
        // was launched from PowerShell 7.
        info.Environment.Remove("PSModulePath");
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
            "-File", receiver, "-Project", target.Project, "-UnrealEditorCmd", target.Editor })
            info.ArgumentList.Add(argument);
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);

        token.ThrowIfCancellationRequested();
        using Process process = Process.Start(info) ?? throw new IOException($"无法启动 {script}。");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }

        string output = await stdout.ConfigureAwait(false);
        string errors = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new IOException($"{operation}失败。\n\n{errors.Trim()}");
        return output;
    }
}
