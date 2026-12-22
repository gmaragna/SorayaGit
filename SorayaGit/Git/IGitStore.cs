namespace SorayaGit.Git;

/// <summary>A reference: either an object id or, like HEAD, the name of another reference.</summary>
public sealed record GitRef(string Name, Oid Id, string? Target = null);

/// <summary>Zero means "does not exist": old zero creates, new zero deletes.</summary>
public sealed record RefChange(string Name, Oid Old, Oid New, string? OldTarget = null, string? NewTarget = null);

/// <summary>A reference was changed by someone else in the meantime.</summary>
public sealed class RefConflictException(string name) : Exception($"Reference '{name}' was changed by another operation: retry");

/// <summary>Objects and references of one repository.</summary>
public interface IGitStore
{
    RawObject? Read(Oid id);
    IReadOnlyDictionary<Oid, RawObject> ReadMany(IReadOnlyCollection<Oid> ids);
    (GitType Type, long Size)? ReadHeader(Oid id);
    IReadOnlySet<Oid> Existing(IReadOnlyCollection<Oid> ids);
    IReadOnlyList<Oid> FindPrefix(string hex);
    IEnumerable<Oid> AllIds();

    /// <summary>Tree and parents of a commit, or null when the id is not a commit of this repository.</summary>
    CommitInfo? Commit(Oid id);

    IReadOnlyDictionary<string, GitRef> ReadRefs();

    /// <summary>Saves the objects and applies all the reference changes, or nothing at all.</summary>
    void Save(IEnumerable<RawObject> objects, IReadOnlyCollection<RefChange> changes);
}

public static class GitStoreExtensions
{
    /// <summary>The commit HEAD resolves to, or null in an empty repository.</summary>
    public static Oid? ResolveHead(this IReadOnlyDictionary<string, GitRef> refs)
    {
        if (!refs.TryGetValue("HEAD", out var head)) return null;
        if (head.Target == null) return head.Id;
        return refs.TryGetValue(head.Target, out var branch) ? branch.Id : null;
    }

    /// <summary>Same rules as git check-ref-format.</summary>
    public static bool IsValidRefName(string name) =>
        name.StartsWith("refs/", StringComparison.Ordinal) && name.Length <= 400
        && !name.EndsWith('/') && !name.EndsWith('.') && !name.Contains("..") && !name.Contains("//") && !name.Contains("@{")
        && name.Split('/').All(part => !part.StartsWith('.') && !part.EndsWith(".lock", StringComparison.Ordinal))
        && !name.Any(c => c <= ' ' || c == 127 || "~^:?*[\\".Contains(c));
}
