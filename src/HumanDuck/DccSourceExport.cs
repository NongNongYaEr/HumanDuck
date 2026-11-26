using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HumanDuck;

internal static class DccSourceExport
{
    private sealed record Payload(string File, string Sha256);
    private sealed record Texture(string Slot, string File, string Sha256, int Width, int Height, bool Enabled);
    private sealed record Manifest(string Format, int Version, string Character, Payload Head, Payload Body,
        Texture[] Textures, MouthAppearance Mouth, SurfaceAppearance? Surface,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Payload? RiggedGeometry);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private sealed class GeometryProgress(IProgress<ImportProgress> output) : IProgress<ImportProgress>
    {
        public void Report(ImportProgress value) => output.Report(new(54 + value.Percent / 5, value.Stage));
    }

    internal static void Write(string destination, bool zip, string name, DnaDocument head, DnaDocument body,
        CancellationToken token, IProgress<ImportProgress> progress, bool includeRiggedGeometry = false)
    {
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        string? parent = Path.GetDirectoryName(destination);
        if (parent is null || !Directory.Exists(parent) || Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("请选择现有保存位置和新的 DCC 源数据文件名。");
        if (zip && !Path.GetExtension(destination).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new IOException("压缩导出需要使用 .zip 文件名。");

        string staging = Path.Combine(parent, $".humanduck-dcc-{Guid.NewGuid():N}");
        string zipPath = staging + ".zip";
        var files = new List<string>();
        try
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(staging);
            progress.Report(new(10, "导出 DCC 头部 DNA"));
            var headEntry = WriteDna(head, "head.dna");
            progress.Report(new(42, "导出 DCC 身体 DNA"));
            var bodyEntry = WriteDna(body, "body.dna");
            Payload? riggedGeometry = null;
            if (includeRiggedGeometry)
            {
                const string file = "rigged-neutral.glb";
                DccRiggedGlbWriter.Write(Stage(file), head, body, token, new GeometryProgress(progress));
                riggedGeometry = Describe(file);
            }
            progress.Report(new(75, "复制本地贴图和材质设置"));
            var textures = new List<Texture>();
            if (head.MaterialMaps is { IsEmpty: false } maps)
            {
                Directory.CreateDirectory(Path.Combine(staging, "Maps"));
                foreach (var (slot, region, kind) in MaterialOverrides.Slots)
                {
                    if (maps.Get(region, kind) is not { } image)
                        continue;
                    token.ThrowIfCancellationRequested();
                    string relative = $"Maps/{slot}{(image.Format == MaterialTextureFormat.Png ? ".png" : ".jpg")}";
                    string digest = Convert.ToHexString(SHA256.HashData(image.Encoded));
                    if (!digest.Equals(image.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"本地贴图校验失败：{image.FileName}。");
                    using var input = new MemoryStream(image.Encoded, writable: false);
                    using var output = File.Create(Stage(relative));
                    FitProject.Copy(input, output, input.Length, token);
                    textures.Add(new(slot, relative, digest, image.Width, image.Height,
                        region == MaterialTextureRegion.FaceExpression ? maps.ExpressionEnabled : maps.Enabled));
                }
            }
            using (var stream = File.Create(Stage("HumanDuckDcc.json")))
                JsonSerializer.Serialize(stream, new Manifest("HumanDuck.DccSource", 1, name, headEntry,
                    bodyEntry, [.. textures], head.Appearance, head.SurfaceAppearance, riggedGeometry), JsonOptions);

            if (zip)
            {
                progress.Report(new(80, "写入 DCC 源数据 ZIP"));
                using (var stream = new FileStream(zipPath, FileMode.CreateNew))
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    foreach (string relative in files)
                    {
                        using var source = File.OpenRead(Path.Combine(staging, relative));
                        var compression = relative.StartsWith("Maps/", StringComparison.Ordinal)
                            ? CompressionLevel.NoCompression : CompressionLevel.Fastest;
                        using var entry = archive.CreateEntry(relative, compression).Open();
                        FitProject.Copy(source, entry, source.Length, token);
                    }
                }
                token.ThrowIfCancellationRequested();
                File.Move(zipPath, destination);
            }
            else
            {
                token.ThrowIfCancellationRequested();
                Directory.Move(staging, destination);
            }

            Payload WriteDna(DnaDocument document, string file)
            {
                document.Export(Stage(file), token);
                return Describe(file);
            }

            Payload Describe(string file)
            {
                using var source = File.OpenRead(Path.Combine(staging, file));
                string digest = Convert.ToHexString(SHA256.HashData(source));
                token.ThrowIfCancellationRequested();
                return new(file, digest);
            }

            string Stage(string file)
            {
                files.Add(file);
                return Path.Combine(staging, file);
            }
        }
        finally
        {
            DnaDocument.DeleteScratch(zipPath);
            foreach (string file in files)
                DnaDocument.DeleteScratch(Path.Combine(staging, file));
            DeleteEmpty(Path.Combine(staging, "Maps"));
            DeleteEmpty(staging);
        }
    }

    private static void DeleteEmpty(string directory)
    {
        try { Directory.Delete(directory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
