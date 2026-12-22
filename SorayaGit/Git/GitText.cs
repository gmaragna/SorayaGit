using System.Globalization;
using System.Text;

namespace SorayaGit.Git;

/// <summary>A commit split into columns.</summary>
public sealed record CommitRow(
    Oid Tree, Oid[] Parents, string AuthorName, string AuthorEmail, DateTimeOffset AuthoredAt,
    string CommitterName, string CommitterEmail, DateTimeOffset CommittedAt, string Message);

/// <summary>
/// Takes objects apart into rows and puts them back together. What does not come back identical, byte
/// for byte, must be saved as it is: its id depends on every single byte.
/// </summary>
public static class GitText
{
    public const int MaxLineLength = 4000;
    private const int MaxTextSize = 16 << 20;
    private static readonly UTF8Encoding Strict = new(false, true);

    /// <summary>
    /// The lines of a text file, each with its own ending, so that joining them gives the file back. Lines that
    /// are too long are cut into pieces without an ending. Null for what is not UTF-8 text or is too large.
    /// </summary>
    public static string[]? Split(byte[] data)
    {
        if (data.Length > MaxTextSize || Array.IndexOf(data, (byte)0) >= 0 || Decode(data) is not { } text) return null;
        var lines = new List<string>();
        for (var start = 0; start < text.Length;)
        {
            var end = text.IndexOf('\n', start);
            var next = end < 0 ? text.Length : end + 1;
            var body = end < 0 ? text.Length : end > start && text[end - 1] == '\r' ? end - 1 : end;
            while (body - start > MaxLineLength)
            {
                var cut = start + MaxLineLength;
                if (char.IsHighSurrogate(text[cut - 1])) cut--;
                lines.Add(text[start..cut]);
                start = cut;
            }
            lines.Add(text[start..next]);
            start = next;
        }
        return [.. lines];
    }

    /// <summary>How a line ends, as saved in the database: 0 nothing, 1 LF, 2 CR LF.</summary>
    public static byte Ending(string line) => line.EndsWith("\r\n", StringComparison.Ordinal) ? (byte)2 : line.EndsWith('\n') ? (byte)1 : (byte)0;

    public static string EndingText(byte ending) => ending switch { 0 => "", 1 => "\n", _ => "\r\n" };

    /// <summary>Entries of a folder, or null when they cannot be rebuilt exactly.</summary>
    public static List<(string Mode, string Name, Oid Id)>? SplitTree(byte[] data)
    {
        var items = new List<(string Mode, string Name, Oid Id)>();
        var start = 0;
        foreach (var item in GitLinks.Tree(data))
        {
            var mode = item.NameStart - 1 - start;
            if (mode is < 1 or > 6 || Decode(data.AsSpan(item.NameStart, item.NameLength)) is not { Length: <= 1000 } name) return null;
            items.Add((Encoding.ASCII.GetString(data, start, mode), name, item.Id));
            start = item.NameStart + item.NameLength + 21;
        }
        return JoinTree(items).AsSpan().SequenceEqual(data) ? items : null;
    }

    public static byte[] JoinTree(IEnumerable<(string Mode, string Name, Oid Id)> items)
    {
        var output = new MemoryStream();
        foreach (var (mode, name, id) in items)
        {
            output.Write(Encoding.UTF8.GetBytes($"{mode} {name}\0"));
            output.Write(id.ToBytes());
        }
        return output.ToArray();
    }

    /// <summary>The columns of a commit, and whether they are enough to rebuild it: signed commits, for example, have more.</summary>
    public static (CommitRow Row, bool IsExact) SplitCommit(byte[] data)
    {
        var info = GitLinks.Commit(data);
        var text = Encoding.UTF8.GetString(data);
        var end = text.IndexOf("\n\n", StringComparison.Ordinal);
        var headers = (end < 0 ? text : text[..end]).Split('\n');
        var author = Person(headers.FirstOrDefault(h => h.StartsWith("author ", StringComparison.Ordinal))?[7..] ?? "");
        var committer = Person(headers.FirstOrDefault(h => h.StartsWith("committer ", StringComparison.Ordinal))?[10..] ?? "");
        var row = new CommitRow(info.Tree, info.Parents, author.Name, author.Email, author.When,
            committer.Name, committer.Email, committer.When, end < 0 ? "" : text[(end + 2)..]);
        return (row, JoinCommit(row).AsSpan().SequenceEqual(data));
    }

    public static byte[] JoinCommit(CommitRow row)
    {
        var text = new StringBuilder($"tree {row.Tree}\n");
        foreach (var parent in row.Parents) text.Append($"parent {parent}\n");
        text.Append($"author {Signature(row.AuthorName, row.AuthorEmail, row.AuthoredAt)}\n");
        text.Append($"committer {Signature(row.CommitterName, row.CommitterEmail, row.CommittedAt)}\n\n");
        return Encoding.UTF8.GetBytes(text.Append(row.Message).ToString());
    }

    private static string Signature(string name, string email, DateTimeOffset when)
    {
        var zone = when.Offset.Duration();
        return string.Create(CultureInfo.InvariantCulture,
            $"{name} <{email}> {when.ToUnixTimeSeconds()} {(when.Offset < TimeSpan.Zero ? '-' : '+')}{zone.Hours:00}{zone.Minutes:00}");
    }

    /// <summary>Reads "Name &lt;email&gt; seconds +0100", tolerating the odd commits found in old histories.</summary>
    internal static (string Name, string Email, DateTimeOffset When) Person(string line)
    {
        var open = line.IndexOf('<');
        var close = line.LastIndexOf('>');
        if (open < 0 || close < open) return (Limit(line), "", DateTimeOffset.UnixEpoch);
        var when = DateTimeOffset.UnixEpoch;
        var parts = line[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0 && long.TryParse(parts[0], CultureInfo.InvariantCulture, out var seconds) && Math.Abs(seconds) < 100_000_000_000)
        {
            when = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (parts.Length > 1 && int.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var zone))
            {
                var offset = new TimeSpan(zone / 100, zone % 100, 0);
                if (offset.Duration() <= TimeSpan.FromHours(14)) when = when.ToOffset(offset);
            }
        }
        return (Limit(line[..open].Trim()), Limit(line[(open + 1)..close]), when);

        static string Limit(string text) => text.Length > 400 ? text[..400] : text;
    }

    private static string? Decode(ReadOnlySpan<byte> data)
    {
        try { return Strict.GetString(data); }
        catch (DecoderFallbackException) { return null; }
    }
}
