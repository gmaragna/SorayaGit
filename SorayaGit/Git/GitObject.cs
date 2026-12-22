using System.Security.Cryptography;
using System.Text;

namespace SorayaGit.Git;

/// <summary>Object kinds, numbered as in pack files.</summary>
public enum GitType : byte { Commit = 1, Tree = 2, Blob = 3, Tag = 4 }

/// <summary>An uncompressed object. The data must be treated as read-only: instances are cached.</summary>
public sealed record RawObject(Oid Id, GitType Type, byte[] Data)
{
    public static RawObject Create(GitType type, byte[] data) => new(Hash(type, data), type, data);

    public static Oid Hash(GitType type, ReadOnlySpan<byte> data)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha.AppendData(Encoding.ASCII.GetBytes($"{type.ToString().ToLowerInvariant()} {data.Length}\0"));
        sha.AppendData(data);
        Span<byte> hash = stackalloc byte[20];
        sha.GetHashAndReset(hash);
        return Oid.FromBytes(hash);
    }
}

public sealed record CommitInfo(Oid Tree, Oid[] Parents);

public readonly record struct TreeItem(Oid Id, bool IsTree, bool IsSubmodule, int NameStart, int NameLength);

/// <summary>Reads just the links between objects.</summary>
public static class GitLinks
{
    public static CommitInfo Commit(byte[] data)
    {
        Oid? tree = null;
        var parents = new List<Oid>(1);
        foreach (var (key, value) in Headers(data))
        {
            if (key == "tree") tree ??= Oid.Parse(value);
            else if (key == "parent") parents.Add(Oid.Parse(value));
            else break;
        }
        return new CommitInfo(tree ?? throw new GitProtocolException("Commit without a tree"), [.. parents]);
    }

    public static (Oid Target, GitType Type) Tag(byte[] data)
    {
        Oid? target = null;
        foreach (var (key, value) in Headers(data))
        {
            if (key == "object") target = Oid.Parse(value);
            else if (key == "type" && target != null && Enum.TryParse<GitType>(value, true, out var type)) return (target.Value, type);
            else break;
        }
        throw new GitProtocolException("Malformed tag");
    }

    public static IEnumerable<TreeItem> Tree(byte[] data)
    {
        var position = 0;
        while (position < data.Length)
        {
            var space = Array.IndexOf(data, (byte)' ', position);
            var end = space < 0 ? -1 : Array.IndexOf(data, (byte)0, space);
            if (end < 0 || end + 21 > data.Length) throw new GitProtocolException("Malformed tree");
            var mode = Encoding.ASCII.GetString(data, position, space - position);
            yield return new TreeItem(Oid.FromBytes(data.AsSpan(end + 1, 20)), mode is "40000" or "040000", mode == "160000", space + 1, end - space - 1);
            position = end + 21;
        }
    }

    /// <summary>Everything this object needs in order to be complete.</summary>
    public static IEnumerable<Oid> All(RawObject item) => item.Type switch
    {
        GitType.Commit => Commit(item.Data) is var commit ? commit.Parents.Prepend(commit.Tree) : [],
        GitType.Tag => [Tag(item.Data).Target],
        GitType.Tree => Tree(item.Data).Where(t => !t.IsSubmodule).Select(t => t.Id),
        _ => []
    };

    private static IEnumerable<(string Key, string Value)> Headers(byte[] data)
    {
        var position = 0;
        while (position < data.Length && data[position] != '\n')
        {
            var end = Array.IndexOf(data, (byte)'\n', position);
            if (end < 0) end = data.Length;
            var line = Encoding.UTF8.GetString(data, position, end - position);
            var space = line.IndexOf(' ');
            if (space > 0) yield return (line[..space], line[(space + 1)..]);
            position = end + 1;
        }
    }
}
