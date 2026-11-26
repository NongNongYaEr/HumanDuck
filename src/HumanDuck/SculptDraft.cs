using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace HumanDuck;

internal sealed record SculptDraft(SculptDraft.Mesh Head, SculptDraft.Mesh Body, SculptDentalPlacement Dental = default,
    SculptEyePlacement Eyes = default)
{
    private const uint Magic = 0x44534348; // HCSD
    private const int Version = 3;
    private const int MaximumVertices = 2_000_000;
    internal const int SizeLimit = 2 * MaximumVertices * 16 + 160;

    internal sealed record Mesh(ulong Topology, byte[] BasisHash, Vector3[] Offsets, float[] Mask)
    {
        internal static Mesh Capture(DnaSculptBasis basis, SurfaceSculpt tool) =>
            new(basis.TopologySignature, HashBasis(basis), tool.CopyOffsets(), tool.CopyMask());

        internal void CheckBasis(DnaSculptBasis basis)
        {
            if (Topology != basis.TopologySignature || Offsets.Length != basis.Positions.Length ||
                !BasisHash.AsSpan().SequenceEqual(HashBasis(basis)))
                throw new InvalidDataException("雕刻稿的原始顶点与人物底图不匹配。");
        }

        private static byte[] HashBasis(DnaSculptBasis basis) =>
            SHA256.HashData(MemoryMarshal.AsBytes(basis.Positions.AsSpan()));
    }

    internal byte[] Encode()
    {
        using var result = new MemoryStream();
        using var writer = new BinaryWriter(result, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        int version = !Eyes.IsEmpty ? Version : Dental.IsEmpty ? 1 : 2;
        writer.Write(version);
        Write(Head);
        Write(Body);
        if (version >= 2)
        {
            if (!Dental.IsValid)
                throw new InvalidDataException("牙列位置无效。");
            writer.Write(Dental.Upper);
            writer.Write(Dental.Lower);
        }
        if (version >= 3)
        {
            if (!Eyes.IsValid)
                throw new InvalidDataException("眼部适配位置无效。");
            WriteVector(Eyes.Left);
            WriteVector(Eyes.Right);
            writer.Write(Eyes.FollowLids);
        }
        return result.ToArray();

        void WriteVector(Vector3 vector)
        {
            writer.Write(vector.X);
            writer.Write(vector.Y);
            writer.Write(vector.Z);
        }

        void Write(Mesh mesh)
        {
            writer.Write(mesh.Topology);
            writer.Write(mesh.BasisHash);
            writer.Write(mesh.Offsets.Length);
            writer.Write(MemoryMarshal.AsBytes(mesh.Offsets.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(mesh.Mask.AsSpan()));
        }
    }

    internal static SculptDraft Decode(byte[] payload, CancellationToken token)
    {
        using var input = new MemoryStream(payload, writable: false);
        using var reader = new BinaryReader(input);
        if (reader.ReadUInt32() != Magic)
            throw new InvalidDataException("雕刻稿版本不受支持。");
        int version = reader.ReadInt32();
        if (version is < 1 or > Version)
            throw new InvalidDataException("雕刻稿版本不受支持。");
        var head = Read();
        var body = Read();
        var dental = version == 1 ? default : new SculptDentalPlacement(reader.ReadSingle(), reader.ReadSingle());
        var eyes = version >= 3 ? new SculptEyePlacement(ReadVector(), ReadVector(), reader.ReadUInt32()) : default;
        if (input.Position != input.Length || !dental.IsValid || !eyes.IsValid)
            throw new InvalidDataException("雕刻稿存在无效的眼口位置或额外数据。");
        return new(head, body, dental, eyes);

        Vector3 ReadVector() => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

        Mesh Read()
        {
            ulong topology = reader.ReadUInt64();
            byte[] basisHash = reader.ReadBytes(32);
            int count = reader.ReadInt32();
            if (count is <= 0 or > MaximumVertices || 16L * count > input.Length - input.Position)
                throw new InvalidDataException("雕刻稿的顶点数量无效。");
            var offsets = new Vector3[count];
            var mask = new float[count];
            input.ReadExactly(MemoryMarshal.AsBytes(offsets.AsSpan()));
            input.ReadExactly(MemoryMarshal.AsBytes(mask.AsSpan()));
            for (int i = 0; i < count; i++)
            {
                if ((i & 2047) == 0)
                    token.ThrowIfCancellationRequested();
                if (!float.IsFinite(offsets[i].LengthSquared()) || !float.IsFinite(mask[i]) || mask[i] is < 0 or > 1)
                    throw new InvalidDataException("雕刻稿含有无效的位移或遮罩。");
            }
            return new(topology, basisHash, offsets, mask);
        }
    }
}
