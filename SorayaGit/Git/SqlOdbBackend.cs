using LibGit2Sharp;

namespace SorayaGit.Git;

/// <summary>Lets libgit2 read and write objects straight from a repository database.</summary>
internal sealed class SqlOdbBackend(SqlGitStore store, Quarantine? quarantine) : OdbBackend
{
    private const long FlushAt = 32 << 20;

    // New objects are saved together, and always before the references that use them
    private readonly Dictionary<Oid, RawObject> _pending = [];
    private readonly Lock _lock = new();
    private long _pendingSize;

    public void Save(IReadOnlyCollection<RefChange> changes)
    {
        lock (_lock)
        {
            if (_pending.Count == 0 && changes.Count == 0) return;
            store.Save(_pending.Values, changes);
            _pending.Clear();
            _pendingSize = 0;
        }
    }

    private RawObject? Find(Oid id)
    {
        lock (_lock) if (_pending.TryGetValue(id, out var item)) return item;
        return quarantine?.Read(id) ?? store.Read(id);
    }

    protected override OdbBackendOperations SupportedOperations =>
        OdbBackendOperations.Read | OdbBackendOperations.ReadHeader | OdbBackendOperations.ReadPrefix | OdbBackendOperations.Write
        | OdbBackendOperations.Exists | OdbBackendOperations.ExistsPrefix | OdbBackendOperations.ForEach;

    public override int Read(ObjectId id, out UnmanagedMemoryStream data, out ObjectType objectType)
    {
        data = null!;
        objectType = default;
        if (Find(Oid.FromBytes(id.RawId)) is not { } item) return (int)ReturnCode.GIT_ENOTFOUND;
        data = AllocateAndBuildFrom(item.Data);
        objectType = Convert(item.Type);
        return (int)ReturnCode.GIT_OK;
    }

    public override int ReadHeader(ObjectId id, out int length, out ObjectType objectType)
    {
        length = 0;
        objectType = default;
        var oid = Oid.FromBytes(id.RawId);
        (GitType Type, long Size)? header;
        lock (_lock) header = _pending.TryGetValue(oid, out var item) ? (item.Type, item.Data.Length) : null;
        header ??= quarantine?.Header(oid) ?? store.ReadHeader(oid);
        if (header == null) return (int)ReturnCode.GIT_ENOTFOUND;
        length = (int)header.Value.Size;
        objectType = Convert(header.Value.Type);
        return (int)ReturnCode.GIT_OK;
    }

    public override int ReadPrefix(string shortSha, out ObjectId oid, out UnmanagedMemoryStream data, out ObjectType objectType)
    {
        data = null!;
        objectType = default;
        var result = ExistsPrefix(shortSha, out oid);
        return result == (int)ReturnCode.GIT_OK ? Read(oid, out data, out objectType) : result;
    }

    public override bool Exists(ObjectId id) => ReadHeader(id, out _, out _) == (int)ReturnCode.GIT_OK;

    public override int ExistsPrefix(string shortSha, out ObjectId found)
    {
        found = null!;
        List<Oid> matches;
        lock (_lock) matches = _pending.Keys.Where(k => k.ToString().StartsWith(shortSha, StringComparison.OrdinalIgnoreCase)).ToList();
        if (quarantine != null) matches.AddRange(quarantine.Ids.Where(k => k.ToString().StartsWith(shortSha, StringComparison.OrdinalIgnoreCase)));
        matches = matches.Concat(store.FindPrefix(shortSha)).Distinct().ToList();
        if (matches.Count == 0) return (int)ReturnCode.GIT_ENOTFOUND;
        if (matches.Count > 1) return (int)ReturnCode.GIT_EAMBIGUOUS;
        found = new ObjectId(matches[0].ToBytes());
        return (int)ReturnCode.GIT_OK;
    }

    public override int Write(ObjectId id, Stream dataStream, long length, ObjectType objectType)
    {
        var data = new byte[length];
        dataStream.ReadExactly(data);
        var oid = Oid.FromBytes(id.RawId);
        lock (_lock)
        {
            if (_pending.TryAdd(oid, new RawObject(oid, Convert(objectType), data))) _pendingSize += length;
        }
        if (_pendingSize > FlushAt) Save([]);
        return (int)ReturnCode.GIT_OK;
    }

    public override int ForEach(ForEachCallback callback)
    {
        List<Oid> pending;
        lock (_lock) pending = [.. _pending.Keys];
        foreach (var id in pending.Concat(store.AllIds()))
            if (callback(new ObjectId(id.ToBytes())) is var result and not 0) return result;
        return (int)ReturnCode.GIT_OK;
    }

    public override int ReadStream(ObjectId id, out OdbBackendStream stream) => throw new NotSupportedException();
    public override int WriteStream(long length, ObjectType objectType, out OdbBackendStream stream) => throw new NotSupportedException();

    private static ObjectType Convert(GitType type) => type switch
    {
        GitType.Commit => ObjectType.Commit,
        GitType.Tree => ObjectType.Tree,
        GitType.Blob => ObjectType.Blob,
        _ => ObjectType.Tag
    };

    private static GitType Convert(ObjectType type) => type switch
    {
        ObjectType.Commit => GitType.Commit,
        ObjectType.Tree => GitType.Tree,
        ObjectType.Blob => GitType.Blob,
        _ => GitType.Tag
    };
}
