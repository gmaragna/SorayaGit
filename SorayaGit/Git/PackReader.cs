using System.IO.Compression;
using System.Security.Cryptography;

namespace SorayaGit.Git;

/// <summary>
/// Objects received with a push, kept apart in a temporary file until the push is accepted.
/// </summary>
public sealed class Quarantine : IDisposable
{
    private readonly FileStream _file = TempFile();
    private readonly Dictionary<Oid, (GitType Type, long Offset, int Size)> _index = [];
    private readonly Lock _lock = new();

    public static FileStream TempFile() => new(
        Path.Combine(Path.GetTempPath(), $"sorayagit-{Guid.NewGuid():N}.tmp"),
        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);

    public int Count => _index.Count;
    public IReadOnlyCollection<Oid> Ids => _index.Keys;

    public void Add(RawObject item)
    {
        lock (_lock)
        {
            if (_index.ContainsKey(item.Id)) return;
            var offset = _file.Seek(0, SeekOrigin.End);
            _file.Write(item.Data);
            _index[item.Id] = (item.Type, offset, item.Data.Length);
        }
    }

    public (GitType Type, long Size)? Header(Oid id) => _index.TryGetValue(id, out var e) ? (e.Type, e.Size) : null;

    public RawObject? Read(Oid id)
    {
        lock (_lock)
        {
            if (!_index.TryGetValue(id, out var entry)) return null;
            var data = new byte[entry.Size];
            _file.Seek(entry.Offset, SeekOrigin.Begin);
            _file.ReadExactly(data);
            return new RawObject(id, entry.Type, data);
        }
    }

    public IEnumerable<RawObject> All() => _index.Keys.ToList().Select(id => Read(id)!);

    public void Dispose() => _file.Dispose();
}

/// <summary>Reads a pack file (version 2), resolving every delta.</summary>
public static class PackReader
{
    private const int OfsDelta = 6, RefDelta = 7;

    /// <param name="pack">Read up to the end of the pack and no further: over SSH the client keeps the stream open.</param>
    /// <param name="external">Finds the bases that a thin pack leaves out.</param>
    public static void Read(Stream pack, Quarantine target, Func<Oid, RawObject?> external)
    {
        using var input = new ByteSource(pack);

        Span<byte> header = stackalloc byte[12];
        input.ReadExactly(header);
        if (!header[..4].SequenceEqual("PACK"u8) || header[7] is not (2 or 3))
            throw new GitProtocolException("Not a pack file");
        var count = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header[8..]);

        var byOffset = new Dictionary<long, Oid>();
        var waiting = new List<(long Offset, long BaseOffset, Oid BaseId, byte[] Delta)>();
        var recent = new RecentObjects(64 << 20);

        RawObject? Find(Oid id) => recent.Get(id) ?? target.Read(id) ?? external(id);

        void Store(long offset, RawObject item)
        {
            target.Add(item);
            recent.Add(item);
            byOffset[offset] = item.Id;
        }

        bool TryResolve(long offset, long baseOffset, Oid baseId, byte[] delta)
        {
            if (baseOffset >= 0 && !byOffset.TryGetValue(baseOffset, out baseId)) return false;
            var source = Find(baseId);
            if (source == null) return false;
            Store(offset, RawObject.Create(source.Type, ApplyDelta(source.Data, delta)));
            return true;
        }

        for (uint i = 0; i < count; i++)
        {
            var offset = input.Position;
            var b = input.ReadByte();
            var type = (b >> 4) & 7;
            long size = b & 15;
            for (var shift = 4; (b & 0x80) != 0; shift += 7)
            {
                if (shift > 60) throw new GitProtocolException("Invalid object size");
                b = input.ReadByte();
                size |= (long)(b & 0x7f) << shift;
            }
            if (size > Array.MaxLength) throw new GitProtocolException("Object too large: use Git LFS");

            long baseOffset = -1;
            var baseId = Oid.Zero;
            if (type == OfsDelta)
            {
                b = input.ReadByte();
                long distance = b & 0x7f;
                while ((b & 0x80) != 0)
                {
                    b = input.ReadByte();
                    distance = ((distance + 1) << 7) | (long)(b & 0x7f);
                }
                baseOffset = offset - distance;
                if (distance <= 0 || baseOffset < 0) throw new GitProtocolException("Invalid delta offset");
            }
            else if (type == RefDelta)
            {
                Span<byte> id = stackalloc byte[20];
                input.ReadExactly(id);
                baseId = Oid.FromBytes(id);
            }
            else if (type is < 1 or > 4)
            {
                throw new GitProtocolException($"Unknown object type {type}");
            }

            var data = input.Inflate((int)size);
            if (type is OfsDelta or RefDelta)
            {
                if (!TryResolve(offset, baseOffset, baseId, data)) waiting.Add((offset, baseOffset, baseId, data));
            }
            else
            {
                Store(offset, RawObject.Create((GitType)type, data));
            }
        }

        input.VerifyChecksum();

        // Deltas whose base comes later in the pack
        while (waiting.Count > 0)
        {
            var resolved = waiting.RemoveAll(w => TryResolve(w.Offset, w.BaseOffset, w.BaseId, w.Delta));
            if (resolved == 0) throw new GitProtocolException($"{waiting.Count} delta(s) without a base object");
        }
    }

    public static byte[] ApplyDelta(byte[] source, byte[] delta)
    {
        var position = 0;
        byte Next() => position < delta.Length ? delta[position++] : throw new GitProtocolException("Truncated delta");
        long Length()
        {
            long value = 0;
            var shift = 0;
            byte b;
            do
            {
                b = Next();
                value |= (long)(b & 0x7f) << shift;
                shift += 7;
            } while ((b & 0x80) != 0 && shift < 63);
            return value;
        }

        if (Length() != source.Length) throw new GitProtocolException("Delta does not match its base");
        var size = Length();
        if (size > Array.MaxLength) throw new GitProtocolException("Object too large: use Git LFS");
        var result = new byte[size];
        var written = 0;
        while (position < delta.Length)
        {
            var op = Next();
            if ((op & 0x80) != 0)
            {
                long offset = 0, length = 0;
                for (var i = 0; i < 4; i++) if ((op & (1 << i)) != 0) offset |= (long)Next() << (8 * i);
                for (var i = 0; i < 3; i++) if ((op & (0x10 << i)) != 0) length |= (long)Next() << (8 * i);
                if (length == 0) length = 0x10000;
                if (offset + length > source.Length || written + length > size) throw new GitProtocolException("Invalid delta copy");
                Array.Copy(source, offset, result, written, length);
                written += (int)length;
            }
            else
            {
                if (op == 0 || position + op > delta.Length || written + op > size) throw new GitProtocolException("Invalid delta insert");
                Array.Copy(delta, position, result, written, op);
                position += op;
                written += op;
            }
        }
        return written == size ? result : throw new GitProtocolException("Incomplete delta");
    }

    /// <summary>
    /// Buffered reader that also inflates embedded zlib streams without consuming what follows them.
    /// ZLibStream reads ahead, so it is only given bytes that certainly belong to the current object:
    /// deflate never expands more than 1032 times, hence while N bytes of output are missing at least
    /// N/1032 bytes of input are still to come; the very end is fed one byte at a time.
    /// </summary>
    private sealed class ByteSource(Stream stream) : Stream
    {
        private readonly byte[] _buffer = new byte[1 << 16];
        private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        private bool _hashing = true;
        private long _bufferStart;
        private int _position, _length;
        private long _missing;

        public override long Position { get => _bufferStart + _position; set => throw new NotSupportedException(); }

        private bool Fill()
        {
            if (_position < _length) return true;
            if (_hashing) _sha.AppendData(_buffer, 0, _length);
            _bufferStart += _length;
            _position = 0;
            _length = stream.Read(_buffer);
            return _length > 0;
        }

        public new byte ReadByte() => Fill() ? _buffer[_position++] : throw new GitProtocolException("Truncated pack");

        public new void ReadExactly(Span<byte> target)
        {
            for (var i = 0; i < target.Length; i++) target[i] = ReadByte();
        }

        public void VerifyChecksum()
        {
            _sha.AppendData(_buffer, 0, _position);
            _hashing = false;
            Span<byte> expected = stackalloc byte[20];
            ReadExactly(expected);
            if (!_sha.GetHashAndReset().AsSpan().SequenceEqual(expected)) throw new GitProtocolException("Pack checksum mismatch");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _sha.Dispose();
            base.Dispose(disposing);
        }

        public byte[] Inflate(int size)
        {
            var data = new byte[size];
            _missing = size;
            try
            {
                using var zlib = new ZLibStream(this, CompressionMode.Decompress, leaveOpen: true);
                var done = 0;
                while (done < size)
                {
                    var read = zlib.Read(data, done, size - done);
                    if (read == 0) throw new GitProtocolException("Object shorter than declared");
                    done += read;
                    _missing = size - done;
                }
                // Consumes the end marker and the checksum
                if (zlib.ReadByte() != -1) throw new GitProtocolException("Object longer than declared");
            }
            catch (InvalidDataException)
            {
                throw new GitProtocolException("Corrupt object data");
            }
            return data;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> target)
        {
            if (target.Length == 0 || !Fill()) return 0;
            var safe = (int)Math.Clamp(_missing / 1032 - 1, 1, int.MaxValue);
            var take = Math.Min(Math.Min(safe, target.Length), _length - _position);
            _buffer.AsSpan(_position, take).CopyTo(target);
            _position += take;
            return take;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Keeps the last objects in memory: a delta's base is almost always a recent one.</summary>
    private sealed class RecentObjects(long capacity)
    {
        private readonly Dictionary<Oid, RawObject> _items = [];
        private readonly Queue<Oid> _order = new();
        private long _size;

        public RawObject? Get(Oid id) => _items.GetValueOrDefault(id);

        public void Add(RawObject item)
        {
            if (item.Data.Length > capacity / 4 || !_items.TryAdd(item.Id, item)) return;
            _order.Enqueue(item.Id);
            _size += item.Data.Length;
            while (_size > capacity && _order.TryDequeue(out var oldest))
                if (_items.Remove(oldest, out var removed)) _size -= removed.Data.Length;
        }
    }
}
