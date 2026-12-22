using System.Buffers.Binary;

namespace SorayaGit.Git;

/// <summary>A SHA-1 object id, stored by value.</summary>
public readonly record struct Oid(ulong A, ulong B, uint C)
{
    public static readonly Oid Zero = default;
    public bool IsZero => this == Zero;

    public static Oid FromBytes(ReadOnlySpan<byte> bytes) => new(
        BinaryPrimitives.ReadUInt64BigEndian(bytes),
        BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]),
        BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]));

    public byte[] ToBytes()
    {
        var bytes = new byte[20];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, A);
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(8), B);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), C);
        return bytes;
    }

    public static bool TryParse(ReadOnlySpan<char> hex, out Oid oid)
    {
        oid = default;
        Span<byte> bytes = stackalloc byte[20];
        if (hex.Length != 40 || Convert.FromHexString(hex, bytes, out _, out _) != System.Buffers.OperationStatus.Done)
            return false;
        oid = FromBytes(bytes);
        return true;
    }

    public static Oid Parse(ReadOnlySpan<char> hex) =>
        TryParse(hex, out var oid) ? oid : throw new GitProtocolException($"Invalid object id '{hex}'");

    public override string ToString() => $"{A:x16}{B:x16}{C:x8}";
}

public class GitProtocolException(string message) : Exception(message);
