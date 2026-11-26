using System.Text.Json;

namespace HumanDuck;

internal sealed record UnrealLiveRoleAsset(LumenLibraryRole Role, UnrealLumenAssemblyCache Cache, string Project, string Blueprint);
internal sealed record UnrealLiveRoleSelection(UnrealLiveRoleAsset Asset, Scene Neutral, JsonElement Appearance);

internal sealed class UnrealLiveRoleSwitchException(string message) : IOException(message);

internal sealed partial class UnrealLivePreview
{
    private sealed record HotRequest(long Revision, UnrealLiveRoleAsset Asset, UnrealLiveRoleSelection? Selection)
    {
        internal bool IsSwitch => Selection is not null;
        internal object Payload => new
        {
            revision = Revision, blueprint = Asset.Blueprint, assembly_project = Asset.Project,
            live_appearance = Selection?.Appearance
        };
    }

    private readonly Dictionary<LumenLibraryRole, Task<UnrealLiveRoleAsset?>> roleAssets = [];
    private UnrealLiveRoleAsset? initialRoleAsset;
    private string? liveEditor, liveBuild;
    private CancellationToken lifetime;
    private bool readyForLibrary;
    private long nextHotRevision, desiredRoleRevision, visibleRoleRevision;
    private HotRequest? queuedRole;

    internal bool CanSwitchLibraryCharacter => readyForLibrary && !lifetime.IsCancellationRequested;
    internal bool IsSwitchingCharacter => desiredRoleRevision != visibleRoleRevision;
    internal Guid? PreloadedCharacterId { get; private set; }
    internal Action<bool>? ReportPreloading { get; init; }

    internal async Task<UnrealLiveRoleAsset?> FindCachedRoleAsync(LumenLibraryRole role, CancellationToken token)
    {
        if (!CanSwitchLibraryCharacter || initialRoleAsset is not { } initial || liveEditor is not { } editor ||
            liveBuild is not { } build || initial.Role.NativeFacialGrooms != role.NativeFacialGrooms)
            return null;
        if (initial.Role == role)
            return initial;
        if (!roleAssets.TryGetValue(role, out var loading))
            roleAssets.Add(role, loading = AcquireRoleAsync(role, editor, build));
        var asset = await loading.WaitAsync(token);
        if (asset is null && roleAssets.TryGetValue(role, out var current) && ReferenceEquals(loading, current))
            roleAssets.Remove(role);
        return CanSwitchLibraryCharacter ? asset : null;
    }

    internal bool QueueLibraryCharacter(UnrealLiveRoleSelection selection)
    {
        if (!CanSwitchLibraryCharacter)
            return false;
        desiredRoleRevision = ++nextHotRevision;
        queuedRole = new(desiredRoleRevision, selection.Asset, selection);
        return true;
    }

    private async Task<UnrealLiveRoleAsset?> AcquireRoleAsync(LumenLibraryRole role, string editor, string build)
    {
        var cache = await Task.Run(() => UnrealLumenAssemblyCache.TryAcquireRole(role, editor, build,
            existingOnly: true, lifetime), lifetime);
        if (cache is null)
            return null;
        if (!lifetime.IsCancellationRequested && cache.TryGetAssembly(out var project, out var blueprint))
            return new(role, cache, project, blueprint);
        await cache.DisposeAsync();
        return null;
    }

    private async Task<UnrealLiveRoleAsset?> FindAlternateAsync(LumenLibraryRole role,
        Func<LumenLibraryRole, CancellationToken, bool> belongsToLibrary)
    {
        var editor = liveEditor!;
        var build = liveBuild!;
        var other = await Task.Run(() => UnrealLumenAssemblyCache.FindPreparedAlternateRole(role, editor, build,
            candidate => belongsToLibrary(candidate, lifetime), lifetime), lifetime);
        return other is null ? null : await FindCachedRoleAsync(other, lifetime);
    }

    private async Task ReleaseAdditionalRolesAsync(Task<UnrealLiveRoleAsset?>? alternate)
    {
        readyForLibrary = false;
        if (alternate is not null)
        {
            try { await alternate; }
            catch (OperationCanceledException) { }
        }
        foreach (var loading in roleAssets.Values.ToArray())
        {
            try
            {
                if (await loading is { } asset)
                    await asset.Cache.DisposeAsync();
            }
            catch (OperationCanceledException) { }
        }
        roleAssets.Clear();
    }

    private static (bool Success, string? Error)? ReadHotAcknowledgement(string output, HotRequest request, long sequence, int pid)
    {
        string prefix = request.IsSwitch ? "live-character-" : "live-preload-";
        try
        {
            using var stream = OpenLiveFile(Path.Combine(output, $"{prefix}{request.Revision}.json"));
            if (stream.Length is <= 0 or > 64 * 1024)
                return null;
            using var json = JsonDocument.Parse(stream);
            var result = json.RootElement;
            if (result.GetProperty("schema_version").GetInt32() != 1 || result.GetProperty("revision").GetInt64() != request.Revision ||
                result.GetProperty("sequence").GetInt64() != sequence || result.GetProperty("pid").GetInt32() != pid)
                throw new InvalidDataException("UE 返回了不匹配的人物预览回执。");
            bool success = result.GetProperty("success").GetBoolean();
            if (success && result.GetProperty("blueprint").GetString() != request.Asset.Blueprint)
                throw new InvalidDataException("UE 返回了不匹配的人物蓝图。");
            return (success, result.TryGetProperty("error", out var error) ? error.GetString() : null);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException) { return null; }
    }
}
