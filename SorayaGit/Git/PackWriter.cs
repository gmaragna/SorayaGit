using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace SorayaGit.Git;

/// <summary>Writes a pack file with whole (non-delta) objects.</summary>
public static class PackWriter
{
    // ZLibStream writes nothing at all, not even a header, for empty content
    private static ReadOnlySpan<byte> EmptyZlib => [0x78, 0x9c, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01];

    public static void Write(Stream output, IGitStore store, IReadOnlyList<Oid> ids)
    {
        using var hashing = new HashingStream(output);
        Span<byte> header = stackalloc byte[12];
        "PACK"u8.CopyTo(header);
        header[7] = 2;
        BinaryPrimitives.WriteUInt32BigEndian(header[8..], (uint)ids.Count);
        hashing.Write(header);

        var compressed = new MemoryStream();
        foreach (var batch in ids.Chunk(200))
        {
            var found = store.ReadMany(batch);
            foreach (var id in batch)
            {
                var item = found.GetValueOrDefault(id) ?? throw new GitProtocolException($"Missing object {id}");
                WriteHeader(hashing, item);
                compressed.SetLength(0);
                if (item.Data.Length == 0) compressed.Write(EmptyZlib);
                else using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(item.Data);
                hashing.Write(compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
            }
        }
        output.Write(hashing.Hash());
    }

    private static void WriteHeader(Stream output, RawObject item)
    {
        long size = item.Data.Length;
        var b = (byte)(((int)item.Type << 4) | (int)(size & 15));
        size >>= 4;
        while (size > 0)
        {
            output.WriteByte((byte)(b | 0x80));
            b = (byte)(size & 0x7f);
            size >>= 7;
        }
        output.WriteByte(b);
    }

    private sealed class HashingStream(Stream inner) : Stream
    {
        private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        public byte[] Hash() => _sha.GetHashAndReset();
        public override void Write(ReadOnlySpan<byte> buffer) { _sha.AppendData(buffer); inner.Write(buffer); }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void WriteByte(byte value) => Write([value]);
        public override void Flush() => inner.Flush();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _sha.Dispose(); base.Dispose(disposing); }
    }
}
