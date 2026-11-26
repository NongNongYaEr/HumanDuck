using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HumanDuck;

internal sealed class UnrealLumenAssemblyCache : IDisposable, IAsyncDisposable
{
    private const string HostPrefix = "HumanDuck-Lumen-";
    private const string MarkerName = "assembly-ready.json";
    private const int DirectoryKeyLength = 24;
    private const int MaximumEntries = 2;
    private const long MaximumEntryBytes = 1024L * 1024 * 1024;
    private const int MaximumManifestBytes = 128 * 1024;
    private static readonly string[] StableDirectories = ["Content", "Plugins"];
    private static readonly string[] WorkDirectories = ["Saved", "Intermediate", "DerivedDataCache", "Render"];
    private readonly string key;
    private readonly LumenLibraryRole? role;
    private readonly FileStream lease;
    private AssemblyMarker? ready;
    private bool disposed;

    private sealed record AssetFile(string Name, long Length);
    private sealed record AssemblyMarker(string Key, string Project, string Blueprint, AssetFile[] Files,
        LumenLibraryRole? Role = null);

    private UnrealLumenAssemblyCache(DirectoryInfo host, string key, LumenLibraryRole? role, FileStream lease)
    {
        Host = host;
        this.key = key;
        this.role = role;
        this.lease = lease;
    }

    internal DirectoryInfo Host { get; }
    internal string AssemblyName => CanonicalName(key);

    // Hold this lease until the renderer has released the isolated project.
    internal static UnrealLumenAssemblyCache? TryAcquire(string package, string editor, string engineBuildId,
        CancellationToken token)
    {
        try
        {
            string? key = ReadKey(package, editor, engineBuildId, token);
            return key is null ? null : TryAcquireKey(key, role: null, existingOnly: false, token);
        }
        catch (Exception error) when (IsCacheError(error)) { return null; }
    }

    internal static UnrealLumenAssemblyCache? TryAcquireRole(LumenLibraryRole role, string editor, string buildId,
        bool existingOnly, CancellationToken token)
    {
        try
        {
            if (!ValidRole(role))
                return null;
            string key = RoleKey(role, RoleBuildFingerprint(editor, buildId, token));
            return TryAcquireKey(key, role, existingOnly, token);
        }
        catch (Exception error) when (IsCacheError(error)) { return null; }
    }

    internal static LumenLibraryRole? FindPreparedAlternateRole(LumenLibraryRole current, string editor, string buildId,
        Func<LumenLibraryRole, bool> belongsToLibrary, CancellationToken token)
    {
        try
        {
            if (CacheRoot(create: false) is not { } root)
                return null;
            byte[] fingerprint = RoleBuildFingerprint(editor, buildId, token);
            foreach (var host in root.GetDirectories().Where(entry => IsCacheFolder(entry.Name))
                .OrderByDescending(entry => File.GetLastWriteTimeUtc(Path.Combine(entry.FullName, MarkerName))))
            {
                token.ThrowIfCancellationRequested();
                if (ReadMarkerFile(host) is not { Role: { } candidate, Files: not null } marker ||
                    !ValidRole(candidate) || candidate.Id == current.Id ||
                    candidate.NativeFacialGrooms != current.NativeFacialGrooms ||
                    marker.Key != RoleKey(candidate, fingerprint) || host.Name != HostName(marker.Key) ||
                    !HasCompleteAssembly(marker) || !belongsToLibrary(candidate))
                    continue;
                return candidate;
            }
        }
        catch (Exception error) when (IsCacheError(error)) { }
        return null;
    }

    private static UnrealLumenAssemblyCache? TryAcquireKey(string key, LumenLibraryRole? role, bool existingOnly,
        CancellationToken token)
    {
        if (CacheRoot(create: !existingOnly) is not { } root)
            return null;
        using var gate = OpenLock(root, "cache.lock");
        string folder = HostName(key);
        var host = new DirectoryInfo(Path.Combine(root.FullName, folder));
        if (!host.Exists && (existingOnly || !MakeRoom(root,
                root.GetDirectories().Where(entry => IsCacheFolder(entry.Name)).ToArray(), token)))
            return null;

        var lease = OpenLock(root, folder + ".lock");
        try
        {
            token.ThrowIfCancellationRequested();
            var cache = new UnrealLumenAssemblyCache(host, key, role, lease);
            cache.ready = cache.ReadMarker(token);
            if (cache.ready is null)
            {
                if (existingOnly)
                {
                    lease.Dispose();
                    return null;
                }
                DeleteOwnedDirectory(host);
                host.Create();
            }
            else
                File.SetLastWriteTimeUtc(cache.MarkerPath, DateTime.UtcNow);
            return cache;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static DirectoryInfo? CacheRoot(bool create)
    {
        var root = new DirectoryInfo(Path.Combine(AppContext.BaseDirectory, "LumenAssemblyCache"));
        if (!create && !root.Exists)
            return null;
        for (var parent = root.Parent; parent is not null; parent = parent.Parent)
            RejectReparsePoint(parent);
        if (create)
            root.Create();
        RejectReparsePoint(root);
        return root;
    }

    internal bool TryGetAssembly(out string project, out string blueprint)
    {
        project = ready is null ? "" : Path.Combine(Host.FullName, ready.Project);
        blueprint = ready?.Blueprint ?? "";
        return ready is not null;
    }

    internal bool MarkAssemblyReady(string project, string blueprint)
    {
        string name = Path.GetFileName(project);
        string temporary = MarkerPath + ".tmp";
        try
        {
            if (!Path.GetFullPath(project).Equals(Path.Combine(Host.FullName, name), StringComparison.OrdinalIgnoreCase))
                return false;
            var marker = new AssemblyMarker(key, name, blueprint, ReadProjectFiles(name), role);
            if (!HasCompleteAssembly(marker))
                return false;
            byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(marker);
            if (serialized.Length > MaximumManifestBytes)
                return false;
            using (var stream = new FileStream(temporary, FileMode.CreateNew))
                stream.Write(serialized);
            File.Move(temporary, MarkerPath, overwrite: true);
            ready = marker;
            return true;
        }
        catch (Exception error) when (IsCacheError(error)) { return false; }
        finally { DnaDocument.DeleteScratch(temporary); }
    }

    internal void Invalidate()
    {
        ready = null;
        DnaDocument.DeleteScratch(MarkerPath);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        try
        {
            if (ready is null)
                DeleteOwnedDirectory(Host);
            else
                foreach (string directory in WorkDirectories)
                    DeleteOwnedDirectory(new DirectoryInfo(Path.Combine(Host.FullName, directory)));
        }
        catch (Exception error) when (IsCacheError(error)) { }
        finally { lease.Dispose(); }
    }

    public ValueTask DisposeAsync() => new(Task.Run(Dispose));

    private string MarkerPath => Path.Combine(Host.FullName, MarkerName);

    private AssemblyMarker? ReadMarker(CancellationToken token)
    {
        try
        {
            var marker = ReadMarkerFile(Host);
            token.ThrowIfCancellationRequested();
            return marker is { Files: not null } && marker.Key == key && marker.Role == role && HasCompleteAssembly(marker) &&
                marker.Files.SequenceEqual(ReadProjectFiles(marker.Project)) ? marker : null;
        }
        catch (Exception error) when (IsCacheError(error)) { return null; }
    }

    private static AssemblyMarker? ReadMarkerFile(DirectoryInfo host)
    {
        if (!host.Exists)
            return null;
        RejectReparsePoint(host);
        var file = new FileInfo(Path.Combine(host.FullName, MarkerName));
        if (!file.Exists)
            return null;
        RejectReparsePoint(file);
        if (file.Length is <= 0 or > MaximumManifestBytes)
            return null;
        try { return JsonSerializer.Deserialize<AssemblyMarker>(File.ReadAllBytes(file.FullName)); }
        catch (Exception error) when (IsCacheError(error)) { return null; }
    }

    private AssetFile[] ReadProjectFiles(string project)
    {
        if (string.IsNullOrEmpty(project) || Path.GetFileName(project) != project ||
            !project.EndsWith(".uproject", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("无效的 UE 预览缓存项目名。");

        var files = new List<AssetFile>();
        Add(new FileInfo(Path.Combine(Host.FullName, project)));
        // The editor creates DefaultInput.ini on its first interactive launch. The preview
        // owns DefaultEngine.ini, and only that configuration is part of the assembly.
        var config = new DirectoryInfo(Path.Combine(Host.FullName, "Config"));
        RejectReparsePoint(config);
        Add(new FileInfo(Path.Combine(config.FullName, "DefaultEngine.ini")));
        foreach (string name in StableDirectories)
            foreach (var file in FilesUnder(new DirectoryInfo(Path.Combine(Host.FullName, name))))
                Add(file);
        return files.OrderBy(file => file.Name, StringComparer.Ordinal).ToArray();

        void Add(FileInfo file)
        {
            RejectReparsePoint(file);
            files.Add(new(Path.GetRelativePath(Host.FullName, file.FullName), file.Length));
        }
    }

    private static bool HasCompleteAssembly(AssemblyMarker marker)
    {
        const string assetRoot = "/Game/HumanDuck/";
        if (marker.Blueprint is not { } blueprint || !blueprint.StartsWith(assetRoot, StringComparison.Ordinal))
            return false;
        int objectName = blueprint.LastIndexOf('.');
        if (objectName <= assetRoot.Length)
            return false;
        string package = blueprint[assetRoot.Length..objectName];
        if (package.Split('/').Any(part => part.Length == 0 || part.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) ||
            !blueprint.AsSpan(objectName + 1).SequenceEqual(Path.GetFileName(package)))
            return false;
        if (marker.Role is not null)
        {
            if (marker.Key is not { Length: 64 })
                return false;
            string name = "HD_" + CanonicalName(marker.Key);
            string assetStem = Path.Combine("Content", "HumanDuck", name);
            string assemblyFolder = assetStem + "_Assembled" + Path.DirectorySeparatorChar;
            string contentRoot = "Content" + Path.DirectorySeparatorChar;
            var rootAssetFiles = new[] { ".uasset", ".uexp", ".ubulk", ".uptnl" }.Select(suffix => assetStem + suffix);
            if (package != $"{name}_Assembled/BP_{name}" || !marker.Files.Any(file =>
                    file is not null && file.Name == assetStem + ".uasset" && file.Length > 0) ||
                marker.Files.Any(file => file?.Name is { } fileName && fileName.StartsWith(contentRoot, StringComparison.OrdinalIgnoreCase) &&
                    !fileName.StartsWith(assemblyFolder, StringComparison.Ordinal) && !rootAssetFiles.Contains(fileName)))
                return false;
        }
        string expected = Path.Combine("Content", "HumanDuck", package.Replace('/', Path.DirectorySeparatorChar) + ".uasset");
        return marker.Files.Any(file => file is not null && file.Name == expected && file.Length > 0) &&
            marker.Files.All(file => file is not null && file.Length >= 0 && file.Length <= MaximumEntryBytes) &&
            marker.Files.Sum(file => file.Length) <= MaximumEntryBytes;
    }

    private static string? ReadKey(string package, string editor, string engineBuildId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var archive = ZipFile.OpenRead(package);
        var entry = archive.GetEntry("character.json");
        if (entry is not { Length: > 0 and <= MaximumManifestBytes })
            return null;
        using var stream = entry.Open();
        var manifest = new byte[entry.Length];
        stream.ReadExactly(manifest);
        using var parsed = JsonDocument.Parse(manifest);
        var value = parsed.RootElement;
        if (value.ValueKind != JsonValueKind.Object ||
            !new[] { "head_sha256", "body_sha256" }.All(name => value.TryGetProperty(name, out var hash) &&
                hash.ValueKind == JsonValueKind.String && hash.GetString() is { Length: 64 }))
            return null;

        // These links can change without changing the .hdue. Until there is a dependency fingerprint,
        // leave characters with UE asset links on the ordinary isolated import path.
        if (value.TryGetProperty("wardrobe_version", out var wardrobeVersion) &&
            wardrobeVersion.ValueKind == JsonValueKind.Number && wardrobeVersion.GetInt32() >= 5)
            return null;
        if (new[] { "groom_asset", "outfit_asset", "outfit_palette", "cloth_asset", "material_instances" }
            .Any(name => value.TryGetProperty(name, out var dependency) && dependency.ValueKind != JsonValueKind.Null))
            return null;

        using var hashBuilder = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hashBuilder.AppendData(Encoding.UTF8.GetBytes($"HumanDuck Lumen assembly v1\n{Path.GetFullPath(editor)}\n{engineBuildId}\n"));
        // The package writer records content hashes for both DNA files, wardrobe data and the
        // texture index. Hash that manifest so ZIP entry timestamps don't invalidate a cache hit.
        hashBuilder.AppendData(SHA256.HashData(manifest));
        AppendToolFingerprints(hashBuilder, token);
        return Convert.ToHexString(hashBuilder.GetHashAndReset());
    }

    private static byte[] RoleBuildFingerprint(string editor, string buildId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var builder = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        builder.AppendData(Encoding.UTF8.GetBytes($"HumanDuck Lumen library assembly v1\n{Path.GetFullPath(editor)}\n{buildId}\n"));
        AppendToolFingerprints(builder, token);
        return builder.GetHashAndReset();
    }

    private static void AppendToolFingerprints(IncrementalHash hashBuilder, CancellationToken token)
    {
        foreach (string file in new[] { "ImportHumanDuck.py", "HumanDuckProjectContent.py",
            "HumanDuckOffline/HumanDuckOffline.uplugin", "HumanDuckOffline/Binaries/Win64/UnrealEditor.modules",
            "HumanDuckOffline/Binaries/Win64/UnrealEditor-HumanDuckOffline.dll" })
        {
            token.ThrowIfCancellationRequested();
            using var dependency = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "UE", file));
            hashBuilder.AppendData(SHA256.HashData(dependency));
        }
    }

    private static string RoleKey(LumenLibraryRole role, byte[] fingerprint)
    {
        using var builder = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        builder.AppendData(fingerprint);
        builder.AppendData(role.Id.ToByteArray());
        builder.AppendData(role.Revision.ToByteArray());
        builder.AppendData(Convert.FromHexString(role.PackageSha256));
        builder.AppendData([role.NativeFacialGrooms ? (byte)1 : (byte)0]);
        return Convert.ToHexString(builder.GetHashAndReset());
    }

    private static bool ValidRole(LumenLibraryRole role) => role.Id != Guid.Empty && role.Revision != Guid.Empty &&
        role.PackageSha256 is { Length: 64 } sha && sha.All(Uri.IsHexDigit);

    private static string CanonicalName(string key) => "Lumen_" + key[..DirectoryKeyLength];
    private static string HostName(string key) => HostPrefix + key[..DirectoryKeyLength];

    private static bool MakeRoom(DirectoryInfo root, DirectoryInfo[] entries, CancellationToken token)
    {
        int remaining = entries.Length;
        if (remaining < MaximumEntries)
            return true;
        foreach (var old in entries.OrderBy(item => File.GetLastWriteTimeUtc(Path.Combine(item.FullName, MarkerName))))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using (OpenLock(root, old.Name + ".lock"))
                    DeleteOwnedDirectory(old);
                DnaDocument.DeleteScratch(Path.Combine(root.FullName, old.Name + ".lock"));
                if (--remaining < MaximumEntries)
                    return true;
            }
            catch (Exception error) when (IsCacheError(error)) { }
        }
        return false;
    }

    private static FileStream OpenLock(DirectoryInfo root, string name)
    {
        var path = new FileInfo(Path.Combine(root.FullName, name));
        if (path.Exists)
            RejectReparsePoint(path);
        return new(path.FullName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static IEnumerable<FileInfo> FilesUnder(DirectoryInfo directory)
    {
        RejectReparsePoint(directory);
        foreach (var item in directory.EnumerateFileSystemInfos())
        {
            RejectReparsePoint(item);
            if (item is FileInfo file)
                yield return file;
            else if (item is DirectoryInfo child)
                foreach (var nested in FilesUnder(child))
                    yield return nested;
        }
    }

    private static void DeleteOwnedDirectory(DirectoryInfo directory)
    {
        directory.Refresh();
        if (!directory.Exists)
            return;
        foreach (var _ in FilesUnder(directory)) { }
        directory.Delete(recursive: true);
    }

    private static void RejectReparsePoint(FileSystemInfo entry)
    {
        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("UE 预览缓存路径含有重定向目录或文件。");
    }

    private static bool IsCacheFolder(string name) => name.Length == HostPrefix.Length + DirectoryKeyLength &&
        name.StartsWith(HostPrefix, StringComparison.Ordinal) && name[HostPrefix.Length..].All(Uri.IsHexDigit);

    private static bool IsCacheError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException;
}
