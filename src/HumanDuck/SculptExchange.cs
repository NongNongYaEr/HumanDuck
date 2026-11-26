using System.Numerics;
using System.Security.Cryptography;
using System.Runtime.InteropServices;

namespace HumanDuck;

internal static class SculptExchange
{
    internal const string Filter = "Human鸭 雕刻交换 (*.hdsculpt)|*.hdsculpt";
    internal const string BlenderHelperName = "humanduck_sculpt_exchange.py";
    private const int Version = 1;
    private const int CanonicalMeters = 1;
    private const int SourceFile = 1;
    private const int ReturnFile = 2;
    private const int HeaderSize = 104;
    private const int MaxPositions = 2_000_000;
    private const int MaxIndices = 12_000_000;
    private static ReadOnlySpan<byte> Magic => "HDSCULPT"u8;

    internal static string Export(string sourcePath, string mesh, DnaSculptBasis basis, Vector3[] currentPositions,
        string sourceRevision, CancellationToken token = default)
    {
        var revision = ParseRevision(sourceRevision);
        int kind = MeshKind(mesh);
        ValidateBasis(basis, currentPositions);
        ValidatePositions(currentPositions, token);
        string target = ValidatePath(sourcePath);
        string folder = Path.GetDirectoryName(target)!;
        string temporary = Path.Combine(folder, $".humanduck-sculpt-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(file))
            {
                writer.Write(Magic);
                writer.Write(Version);
                writer.Write(kind);
                writer.Write(SourceFile);
                writer.Write(CanonicalMeters);
                writer.Write(currentPositions.Length);
                writer.Write(basis.Triangles.Length);
                writer.Write(basis.TopologySignature);
                writer.Write(revision);
                writer.Write(SHA256.HashData(MemoryMarshal.AsBytes(currentPositions.AsSpan())));
                writer.Write(MemoryMarshal.AsBytes(currentPositions.AsSpan()));
                writer.Write(MemoryMarshal.AsBytes(basis.Triangles.AsSpan()));
            }
            token.ThrowIfCancellationRequested();
            string helper = WriteBlenderHelper(folder);
            File.Move(temporary, target, overwrite: true);
            return helper;
        }
        finally
        {
            DnaDocument.DeleteScratch(temporary);
        }
    }

    internal static Vector3[] Import(string path, string mesh, DnaSculptBasis basis, Vector3[] currentPositions,
        string sourceRevision, CancellationToken token = default)
    {
        var revision = ParseRevision(sourceRevision);
        int kind = MeshKind(mesh);
        ValidateBasis(basis, currentPositions);
        token.ThrowIfCancellationRequested();
        using var file = File.OpenRead(ValidatePath(path));
        using var reader = new BinaryReader(file);
        long expectedLength = HeaderSize + 12L * currentPositions.Length + 4L * basis.Triangles.Length;
        if (file.Length != expectedLength || !reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic) ||
            reader.ReadInt32() != Version)
            throw new InvalidDataException("雕刻文件格式或网格大小与当前人物不符。");
        int fileKind = reader.ReadInt32(), mode = reader.ReadInt32(), units = reader.ReadInt32();
        if (fileKind != kind || mode is not (SourceFile or ReturnFile) || units != CanonicalMeters)
            throw new InvalidDataException("请选择与当前头身部位和坐标单位对应的雕刻文件。");
        if (reader.ReadInt32() != currentPositions.Length || reader.ReadInt32() != basis.Triangles.Length ||
            reader.ReadUInt64() != basis.TopologySignature)
            throw new InvalidDataException("雕刻网格的顶点或三角面拓扑与当前人物不符。");
        if (!reader.ReadBytes(32).AsSpan().SequenceEqual(revision))
            throw new InvalidDataException("雕刻文件对应另一份 DNA。请打开导出时使用的人物版本。");
        var sourceHash = reader.ReadBytes(32);
        if (mode == ReturnFile && !sourceHash.AsSpan().SequenceEqual(
                SHA256.HashData(MemoryMarshal.AsBytes(currentPositions.AsSpan()))))
            throw new InvalidDataException("Blender 回传对应另一份底稿。请先恢复原底稿，或从当前人物重新导出。");

        var positions = new Vector3[currentPositions.Length];
        file.ReadExactly(MemoryMarshal.AsBytes(positions.AsSpan()));
        if (mode == SourceFile && !sourceHash.AsSpan().SequenceEqual(
                SHA256.HashData(MemoryMarshal.AsBytes(positions.AsSpan()))))
            throw new InvalidDataException("雕刻底稿的顶点数据校验失败。");
        var triangles = new int[basis.Triangles.Length];
        file.ReadExactly(MemoryMarshal.AsBytes(triangles.AsSpan()));
        ValidatePositions(positions, token);
        ValidateTriangles(basis.Triangles, triangles, positions.Length, token);
        for (int index = 0; index < positions.Length; index++)
        {
            var delta = positions[index] - currentPositions[index];
            if (!IsFinite(delta) || !IsFinite(positions[index] - basis.Positions[index]))
                throw new InvalidDataException("回传网格存在无效顶点位移。");
        }
        return positions;
    }

    private static void ValidateBasis(DnaSculptBasis basis, Vector3[] positions)
    {
        if (positions.Length != basis.Positions.Length || positions.Length is < 3 or > MaxPositions ||
            basis.Triangles.Length is < 3 or > MaxIndices || basis.Triangles.Length % 3 != 0)
            throw new InvalidDataException("当前 DNA 网格缺少可交换的原始顶点和三角面。");
    }

    private static void ValidatePositions(Vector3[] positions, CancellationToken token)
    {
        for (int index = 0; index < positions.Length; index++)
        {
            if ((index & 1023) == 0)
                token.ThrowIfCancellationRequested();
            if (!IsFinite(positions[index]))
                throw new InvalidDataException("雕刻网格包含无效顶点坐标。");
        }
    }

    private static void ValidateTriangles(int[] basis, int[] returned, int vertexCount, CancellationToken token)
    {
        // Blender may rotate the first corner or reorder faces. Raw point identities and winding still have to match.
        var counts = new Dictionary<(int, int, int), int>(basis.Length / 3);
        for (int index = 0; index < basis.Length; index += 3)
        {
            if ((index & 1023) == 0)
                token.ThrowIfCancellationRequested();
            var face = TriangleKey(basis, index);
            counts[face] = counts.GetValueOrDefault(face) + 1;
        }
        for (int index = 0; index < returned.Length; index += 3)
        {
            if ((index & 1023) == 0)
                token.ThrowIfCancellationRequested();
            var face = TriangleKey(returned, index);
            if ((uint)face.Item1 >= vertexCount || (uint)face.Item2 >= vertexCount || (uint)face.Item3 >= vertexCount ||
                !counts.TryGetValue(face, out int remaining) || remaining == 0)
                throw new InvalidDataException("回传网格的三角连接、方向或原始顶点编号已经改变。");
            counts[face] = remaining - 1;
        }

        static (int, int, int) TriangleKey(int[] triangles, int start)
        {
            (int a, int b, int c) = (triangles[start], triangles[start + 1], triangles[start + 2]);
            return a <= b && a <= c ? (a, b, c) : b <= c ? (b, c, a) : (c, a, b);
        }
    }

    private static string WriteBlenderHelper(string folder)
    {
        using var resource = typeof(SculptExchange).Assembly.GetManifestResourceStream("HumanDuck.SculptExchange.Blender.py") ??
            throw new InvalidOperationException("找不到随包的 Blender 雕刻交换脚本。");
        using var buffer = new MemoryStream();
        resource.CopyTo(buffer);
        byte[] bytes = buffer.ToArray();
        string signature = Convert.ToHexString(SHA256.HashData(bytes))[..12].ToLowerInvariant();
        string target = Path.Combine(folder, BlenderHelperName);
        if (TryWrite(target))
            return BlenderHelperName;
        string fallback = $"humanduck_sculpt_exchange_{signature}.py";
        if (TryWrite(Path.Combine(folder, fallback)))
            return fallback;
        throw new IOException($"无法在所选文件夹写入 Blender 插件。请保留现有的 {BlenderHelperName} 并选择另一个文件夹。");

        bool TryWrite(string target)
        {
            if (File.Exists(target))
                return Matches(target);
            string temporary = Path.Combine(folder, $".humanduck-blender-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    file.Write(bytes);
                File.Move(temporary, target, overwrite: false);
                return true;
            }
            catch (IOException) when (File.Exists(target))
            {
                return Matches(target);
            }
            finally
            {
                DnaDocument.DeleteScratch(temporary);
            }
        }

        bool Matches(string target) => new FileInfo(target).Length == bytes.Length &&
            File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static int MeshKind(string mesh) => mesh switch
    {
        "head" => 1,
        "body" => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(mesh))
    };

    private static byte[] ParseRevision(string revision)
    {
        if (revision.Length != 64 || !revision.All(Uri.IsHexDigit))
            throw new InvalidDataException("当前 DNA 底稿缺少有效的 SHA-256 版本。");
        return Convert.FromHexString(revision);
    }

    private static string ValidatePath(string path)
    {
        if (!Path.GetExtension(path).Equals(".hdsculpt", StringComparison.OrdinalIgnoreCase))
            throw new IOException("请选择 .hdsculpt 雕刻交换文件。");
        return Path.GetFullPath(path);
    }
}
