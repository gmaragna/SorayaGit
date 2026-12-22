using System.Data;
using System.Text;
using Microsoft.Data.SqlClient;

namespace SorayaGit.Git;

/// <summary>
/// Saves objects as rows. A line is written once, by the first commit that has it; every version of a file is a
/// list of runs of consecutive lines, found by comparing it with the version it comes from. Runs never refer
/// to another version, so reading any version costs the same.
/// </summary>
internal sealed class LineWriter
{
    private const int FlushRows = 50_000, FlushBytes = 32 << 20;
    private const long CachedCharacters = 60_000_000;

    private sealed record Version(long[] Ids, string[] Lines);
    private sealed record Change(string Path, Oid Old, Oid New);

    private readonly SqlConnection _connection;
    private readonly SqlTransaction _transaction;
    private readonly Quarantine _items;

    private readonly DataTable _lines = Table(("Id", typeof(long)), ("WrittenIn", typeof(byte[])), ("Ending", typeof(byte)), ("Text", typeof(string)));
    private readonly DataTable _blobs = Table(("Id", typeof(int)), ("Sha", typeof(byte[])), ("Size", typeof(long)), ("LineCount", typeof(int)));
    private readonly DataTable _runs = Table(("BlobId", typeof(int)), ("Position", typeof(int)), ("FirstLine", typeof(long)), ("Lines", typeof(int)));
    private readonly DataTable _trees = Table(("Id", typeof(int)), ("Sha", typeof(byte[])), ("Size", typeof(long)));
    private readonly DataTable _treeItems = Table(("TreeId", typeof(int)), ("Position", typeof(int)), ("Mode", typeof(string)), ("Name", typeof(string)), ("Sha", typeof(byte[])));
    private readonly DataTable _binaries = Table(("Sha", typeof(byte[])), ("Type", typeof(byte)), ("Size", typeof(long)), ("Data", typeof(byte[])));
    private readonly DataTable _changes = Table(("CommitSha", typeof(byte[])), ("Path", typeof(string)), ("OldSha", typeof(byte[])), ("NewSha", typeof(byte[])));
    private readonly DataTable _commits = Table(("Sha", typeof(byte[])), ("Tree", typeof(byte[])), ("Parents", typeof(byte[])),
        ("AuthorName", typeof(string)), ("AuthorEmail", typeof(string)), ("AuthoredAt", typeof(DateTimeOffset)),
        ("CommitterName", typeof(string)), ("CommitterEmail", typeof(string)), ("CommittedAt", typeof(DateTimeOffset)),
        ("Message", typeof(string)), ("Size", typeof(long)), ("IsExact", typeof(bool)));
    private long _binaryBytes;

    private HashSet<Oid> _new = []; // still to be saved
    private readonly Dictionary<Oid, Version?> _versions = [];
    private long _cached;
    private readonly Dictionary<Oid, Dictionary<string, TreeItem>> _folders = [];
    private long _lastLine;
    private int _lastBlob, _lastTree;

    /// <summary>The caller commits the transaction.</summary>
    public static void Save(SqlConnection connection, SqlTransaction transaction, Quarantine items) => new LineWriter(connection, transaction, items).Run();

    private LineWriter(SqlConnection connection, SqlTransaction transaction, Quarantine items) =>
        (_connection, _transaction, _items) = (connection, transaction, items);

    private void Run()
    {
        // One writer at a time in each repository: ids are given out here, and the same object must not be written twice
        using (var command = new SqlCommand("EXEC sp_getapplock @Resource = N'SorayaGit.Lines', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = -1", _connection, _transaction) { CommandTimeout = 0 })
            command.ExecuteNonQuery();

        _new = [.. _items.Ids];
        foreach (var batch in _items.Ids.Chunk(20_000)) _new.ExceptWith(SqlGitStore.Existing(_connection, _transaction, batch));
        if (_new.Count == 0) return;

        using (var command = new SqlCommand("SELECT ISNULL((SELECT MAX(Id) FROM dbo.Lines), 0), ISNULL((SELECT MAX(Id) FROM dbo.Blobs), 0), ISNULL((SELECT MAX(Id) FROM dbo.Trees), 0)", _connection, _transaction))
        using (var reader = command.ExecuteReader())
        {
            reader.Read();
            (_lastLine, _lastBlob, _lastTree) = (reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2));
        }

        // Older commits first: each version of a file finds the one it comes from already there
        foreach (var id in ParentsFirst(_new.Where(id => _items.Header(id)!.Value.Type == GitType.Commit))) AddCommit(id);

        // Trees, tags, and files that no commit of this batch explains
        foreach (var id in _new.ToList())
        {
            var item = _items.Read(id)!;
            if (item.Type == GitType.Tree) AddTree(item);
            else if (item.Type == GitType.Blob) AddBlob(id, null, []);
            else AddBinary(item);
        }
        Flush();
    }

    private List<Oid> ParentsFirst(IEnumerable<Oid> commits)
    {
        var result = new List<Oid>();
        var seen = new HashSet<Oid>();
        foreach (var tip in commits)
        {
            var stack = new Stack<(Oid Id, bool Done)>([(tip, false)]);
            while (stack.TryPop(out var step))
            {
                if (step.Done) { result.Add(step.Id); continue; }
                if (!_new.Contains(step.Id) || !seen.Add(step.Id)) continue;
                stack.Push((step.Id, true));
                foreach (var parent in GitLinks.Commit(_items.Read(step.Id)!.Data).Parents) stack.Push((parent, false));
            }
        }
        return result;
    }

    private void AddCommit(Oid id)
    {
        var item = _items.Read(id)!;
        var (row, exact) = GitText.SplitCommit(item.Data);
        _commits.Rows.Add(id.ToBytes(), row.Tree.ToBytes(), row.Parents.SelectMany(p => p.ToBytes()).ToArray(),
            row.AuthorName, row.AuthorEmail, row.AuthoredAt, row.CommitterName, row.CommitterEmail, row.CommittedAt, row.Message,
            (long)item.Data.Length, exact);
        if (!exact) AddBinary(item);
        _new.Remove(id);

        var parents = row.Parents.Select(TreeOf).ToList();
        var changes = new List<Change>();
        Compare(parents.Count > 0 ? parents[0] : null, row.Tree, "", changes);
        foreach (var change in changes)
        {
            _changes.Rows.Add(id.ToBytes(), change.Path, Value(change.Old), Value(change.New));
            if (!_new.Contains(change.New)) continue;

            var origins = new List<Oid>();
            if (!change.Old.IsZero) origins.Add(change.Old);
            // The lines that a merge brings in belong to who wrote them in the other branch
            foreach (var tree in parents.Skip(1)) if (Find(tree, change.Path) is { IsZero: false } other) origins.Add(other);
            if (origins.Count == 0 && Renamed(change, changes) is { } source) origins.Add(source);
            AddBlob(change.New, id, origins);
        }
        if (_commits.Rows.Count + _changes.Rows.Count > FlushRows) Flush();

        static object Value(Oid id) => id.IsZero ? DBNull.Value : id.ToBytes();
    }

    /// <summary>A file with the same name that this commit removes elsewhere, if at least half the lines are the same.</summary>
    private Oid? Renamed(Change added, List<Change> changes)
    {
        if (GitText.Split(_items.Read(added.New)!.Data) is not { Length: > 0 } text) return null;
        Oid? best = null;
        var bestScore = 0.5;
        foreach (var candidate in changes.Where(c => c.New.IsZero && Path.GetFileName(c.Path) == Path.GetFileName(added.Path)).Take(20))
        {
            if (Lines(candidate.Old) is not { } old) continue;
            var score = (double)LineDiff.Match(old.Lines, text).Count(m => m >= 0) / Math.Max(old.Lines.Length, text.Length);
            if (score >= bestScore) (best, bestScore) = (candidate.Old, score);
        }
        return best;
    }

    private void AddBlob(Oid id, Oid? commit, List<Oid> origins)
    {
        var item = _items.Read(id)!;
        _new.Remove(id);
        if (GitText.Split(item.Data) is not { } lines)
        {
            AddBinary(item);
            _versions[id] = null;
            return;
        }

        var ids = new long[lines.Length];
        var used = new HashSet<long>();
        foreach (var origin in origins)
        {
            if (Lines(origin) is not { } old) continue;
            var match = LineDiff.Match(old.Lines, lines);
            for (var i = 0; i < ids.Length; i++)
            {
                if (ids[i] != 0 || match[i] < 0 || !used.Add(old.Ids[match[i]])) continue;
                ids[i] = old.Ids[match[i]];
                lines[i] = old.Lines[match[i]]; // the same string, to save memory
            }
        }
        var writer = commit?.ToBytes() ?? (object)DBNull.Value;
        for (var i = 0; i < ids.Length; i++)
        {
            if (ids[i] != 0) continue;
            ids[i] = ++_lastLine;
            var ending = GitText.Ending(lines[i]);
            _lines.Rows.Add(ids[i], writer, ending, lines[i][..^ending]);
        }

        _blobs.Rows.Add(++_lastBlob, id.ToBytes(), (long)item.Data.Length, lines.Length);
        for (int i = 0, position = 0; i < ids.Length; position++)
        {
            var start = i++;
            while (i < ids.Length && ids[i] == ids[i - 1] + 1) i++;
            _runs.Rows.Add(_lastBlob, position, ids[start], i - start);
        }
        Remember(id, new Version(ids, lines));
        if (_lines.Rows.Count + _runs.Rows.Count > FlushRows) Flush();
    }

    private void AddTree(RawObject item)
    {
        _new.Remove(item.Id);
        if (GitText.SplitTree(item.Data) is not { } entries) { AddBinary(item); return; }
        _trees.Rows.Add(++_lastTree, item.Id.ToBytes(), (long)item.Data.Length);
        for (var i = 0; i < entries.Count; i++) _treeItems.Rows.Add(_lastTree, i, entries[i].Mode, entries[i].Name, entries[i].Id.ToBytes());
        if (_treeItems.Rows.Count > FlushRows) Flush();
    }

    private void AddBinary(RawObject item)
    {
        _new.Remove(item.Id);
        var data = SqlGitStore.Compress(item.Data);
        _binaries.Rows.Add(item.Id.ToBytes(), (byte)item.Type, (long)item.Data.Length, data);
        _binaryBytes += data.Length;
        if (_binaryBytes > FlushBytes) Flush();
    }

    /// <summary>Null when the file is not made of lines.</summary>
    private Version? Lines(Oid id)
    {
        if (_versions.TryGetValue(id, out var known)) return known;
        Flush(); // it may be one of the versions written just now
        using var command = new SqlCommand("""
            SELECT l.Id, l.Ending, l.Text
            FROM dbo.Blobs b INNER LOOP JOIN dbo.BlobLines p ON p.BlobId = b.Id
            INNER LOOP JOIN dbo.Lines l ON l.Id >= p.FirstLine AND l.Id < p.FirstLine + p.Lines
            WHERE b.Sha = @Sha ORDER BY b.Id, p.Position, l.Id
            """, _connection, _transaction) { CommandTimeout = 300 };
        command.Parameters.Add("@Sha", SqlDbType.Binary, 20).Value = id.ToBytes();
        using var reader = command.ExecuteReader();
        var ids = new List<long>();
        var lines = new List<string>();
        while (reader.Read())
        {
            ids.Add(reader.GetInt64(0));
            lines.Add(reader.GetString(2) + GitText.EndingText(reader.GetByte(1)));
        }
        var version = ids.Count == 0 ? null : new Version([.. ids], [.. lines]);
        Remember(id, version);
        return version;
    }

    private void Remember(Oid id, Version? version)
    {
        _cached += version?.Lines.Sum(l => (long)l.Length + 20) ?? 0;
        if (_cached > CachedCharacters)
        {
            _versions.Clear();
            _cached = version?.Lines.Sum(l => (long)l.Length + 20) ?? 0;
        }
        _versions[id] = version;
    }

    private Oid TreeOf(Oid commit)
    {
        var item = Read(commit);
        return item.Type == GitType.Commit ? GitLinks.Commit(item.Data).Tree : throw new GitProtocolException($"{commit} is not a commit");
    }

    private RawObject Read(Oid id) => _items.Read(id)
        ?? SqlGitStore.ReadObjects(_connection, _transaction, [id]).SingleOrDefault()
        ?? throw new GitProtocolException($"Missing object {id}");

    private static void Entry(List<Change> changes, string path, TreeItem was, TreeItem now)
    {
        var from = was.IsSubmodule ? Oid.Zero : was.Id;
        var to = now.IsSubmodule ? Oid.Zero : now.Id;
        if (from != to) changes.Add(new Change(path, from, to));
    }

    private void Compare(Oid? before, Oid? after, string folder, List<Change> changes)
    {
        if (before == after) return;
        var old = before is { } b ? new Dictionary<string, TreeItem>(Folder(b)) : [];
        foreach (var (name, item) in after is { } a ? Folder(a) : [])
        {
            old.Remove(name, out var was);
            if (was.Id == item.Id && was.IsTree == item.IsTree) continue;
            if (was.IsTree || item.IsTree) Compare(was.IsTree ? was.Id : null, item.IsTree ? item.Id : null, $"{folder}{name}/", changes);
            if (!was.IsTree || !item.IsTree) Entry(changes, folder + name, was.IsTree ? default : was, item.IsTree ? default : item);
        }
        foreach (var (name, item) in old)
        {
            if (item.IsTree) Compare(item.Id, null, $"{folder}{name}/", changes);
            else Entry(changes, folder + name, item, default);
        }
    }

    private Dictionary<string, TreeItem> Folder(Oid id)
    {
        if (_folders.TryGetValue(id, out var known)) return known;
        var data = Read(id).Data;
        var result = new Dictionary<string, TreeItem>(StringComparer.Ordinal);
        foreach (var item in GitLinks.Tree(data)) result[Encoding.UTF8.GetString(data, item.NameStart, item.NameLength)] = item;
        if (_folders.Count > 20_000) _folders.Clear();
        return _folders[id] = result;
    }

    private Oid Find(Oid tree, string path)
    {
        var parts = path.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            if (!Folder(tree).TryGetValue(parts[i], out var item) || item.IsTree != i < parts.Length - 1 || item.IsSubmodule) return Oid.Zero;
            tree = item.Id;
        }
        return tree;
    }

    private void Flush()
    {
        Copy("dbo.Lines", _lines);
        Copy("dbo.Blobs", _blobs);
        Copy("dbo.BlobLines", _runs);
        Copy("dbo.Trees", _trees);
        Copy("dbo.TreeItems", _treeItems);
        Copy("dbo.Binaries", _binaries);
        Copy("dbo.Commits", _commits);
        Copy("dbo.Changes", _changes);
        _binaryBytes = 0;
    }

    private void Copy(string name, DataTable table)
    {
        if (table.Rows.Count == 0) return;
        using var copy = new SqlBulkCopy(_connection, SqlBulkCopyOptions.CheckConstraints, _transaction) { DestinationTableName = name, BulkCopyTimeout = 0 };
        foreach (DataColumn column in table.Columns) copy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        copy.WriteToServer(table);
        table.Clear();
    }

    private static DataTable Table(params (string Name, Type Type)[] columns)
    {
        var table = new DataTable();
        foreach (var (name, type) in columns) table.Columns.Add(name, type);
        return table;
    }
}
