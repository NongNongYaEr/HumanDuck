using System.Globalization;
using System.Numerics;

namespace HumanDuck;

internal sealed record IndexedHead(Vector3[] Positions, uint[] Corners, uint[] FaceEnds)
{
    private const int ElementLimit = 300_000;
    private const int CornerLimit = 1_200_000;

    internal static IndexedHead ReadObj(string path, CancellationToken token)
    {
        using var file = File.OpenRead(path);
        if (file.Length is 0 or > 32 * 1024 * 1024)
            throw new InvalidDataException("OBJ 文件大小超出范围（上限 32 MiB）。");
        using var reader = new StreamReader(file);
        var positions = new List<Vector3>();
        var corners = new List<uint>();
        var faceEnds = new List<uint>();
        int lineNumber = 0;
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            if ((lineNumber & 1023) == 0)
                token.ThrowIfCancellationRequested();
            int comment = line.IndexOf('#');
            if (comment >= 0)
                line = line[..comment];
            var words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
                continue;
            switch (words[0])
            {
                case "v":
                    if (words.Length != 4 || positions.Count == ElementLimit)
                        throw Invalid(lineNumber, "需要三个坐标且顶点数须在预算内");
                    positions.Add(new(Coordinate(words[1], lineNumber), Coordinate(words[2], lineNumber),
                        Coordinate(words[3], lineNumber)));
                    break;
                case "f":
                    if (words.Length is < 4 or > 17 || faceEnds.Count == ElementLimit ||
                        corners.Count + words.Length - 1 > CornerLimit)
                        throw Invalid(lineNumber, "面的顶点数超出范围");
                    for (int i = 1; i < words.Length; i++)
                    {
                        var index = words[i].AsSpan();
                        int slash = index.IndexOf('/');
                        if (slash >= 0)
                            index = index[..slash];
                        if (!int.TryParse(index, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ||
                            value == 0)
                            throw Invalid(lineNumber, "面的顶点编号无效");
                        long resolved = value > 0 ? value - 1L : positions.Count + (long)value;
                        if (resolved < 0 || resolved >= positions.Count)
                            throw Invalid(lineNumber, "面的顶点编号越界");
                        corners.Add((uint)resolved);
                    }
                    faceEnds.Add((uint)corners.Count);
                    break;
            }
        }
        token.ThrowIfCancellationRequested();
        if (positions.Count == 0 || faceEnds.Count == 0)
            throw new InvalidDataException("OBJ 缺少人头顶点或多边形。");
        return new(positions.ToArray(), corners.ToArray(), faceEnds.ToArray());
    }

    private static float Coordinate(string text, int line)
    {
        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
            !float.IsFinite(value) || Math.Abs(value) > 100_000)
            throw Invalid(line, "坐标无效或超出范围");
        return value;
    }

    private static InvalidDataException Invalid(int line, string detail) =>
        new($"OBJ 第 {line} 行有误。{detail}。");
}
