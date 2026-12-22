using System.Text;

namespace SorayaGit.Git;

/// <summary>The "pkt-line" framing of the Git protocol: four hex digits of length, then the data.</summary>
public static class PktLine
{
    private const int MaxData = 65516;

    /// <summary>Returns null on a flush packet; <paramref name="end"/> is set when the stream is over.</summary>
    public static byte[]? Read(Stream input, out bool end)
    {
        end = false;
        var prefix = new byte[4];
        var read = input.ReadAtLeast(prefix, 4, throwOnEndOfStream: false);
        if (read == 0) { end = true; return null; }
        if (read < 4 || !int.TryParse(Encoding.ASCII.GetString(prefix), System.Globalization.NumberStyles.AllowHexSpecifier, null, out var length))
            throw new GitProtocolException("Invalid packet length");
        if (length == 0) return null;
        if (length < 4) throw new GitProtocolException("Unsupported packet");
        var data = new byte[length - 4];
        input.ReadExactly(data);
        return data;
    }

    public static string? ReadText(Stream input, out bool end) =>
        Read(input, out end) is { } data ? Encoding.UTF8.GetString(data).TrimEnd('\n') : null;

    public static void Write(Stream output, ReadOnlySpan<byte> data)
    {
        output.Write(Encoding.ASCII.GetBytes((data.Length + 4).ToString("x4")));
        output.Write(data);
    }

    public static void Write(Stream output, string text) => Write(output, Encoding.UTF8.GetBytes(text));

    public static void Flush(Stream output)
    {
        output.Write("0000"u8);
        output.Flush();
    }

    /// <summary>Wraps everything written into packets of one side band (1 = data, 2 = messages).</summary>
    public sealed class SideBand(Stream output, byte band, int maxPacket) : Stream
    {
        private readonly byte[] _buffer = new byte[Math.Min(maxPacket, MaxData + 4) - 4];
        private int _used = 1;

        public override void Write(ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
            {
                var take = Math.Min(data.Length, _buffer.Length - _used);
                data[..take].CopyTo(_buffer.AsSpan(_used));
                _used += take;
                data = data[take..];
                if (_used == _buffer.Length) Flush();
            }
        }

        public override void Flush()
        {
            if (_used == 1) return;
            _buffer[0] = band;
            PktLine.Write(output, _buffer.AsSpan(0, _used));
            _used = 1;
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
