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
    private const int MaxRenamePairs = 100_000;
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
        var renamed = Renames(changes);
        foreach (var change in changes)
        {
            _changes.Rows.Add(id.ToBytes(), change.Path, Value(change.Old), Value(change.New));
            if (!_new.Contains(change.New)) continue;

            var origins = new List<Oid>();
            if (!change.Old.IsZero) origins.Add(change.Old);
            // The lines that a merge brings in belong to who wrote them in the other branch
            foreach (var tree in parents.Skip(1)) if (Find(tree, change.Path) is { IsZero: false } other) origins.Add(other);
            if (origins.Count == 0 && renamed.TryGetValue(change, out var source)) origins.Add(source);
            AddBlob(change.New, id, origins);
        }
        if (_commits.Rows.Count + _changes.Rows.Count > FlushRows) Flush();

        static object Value(Oid id) => id.IsZero ? DBNull.Value : id.ToBytes();
    }

    /// <summary>
    /// Pairs new files with those the same commit removes, like git does: at least half the text must be the same.
    /// The most similar pairs go first, and with the same similarity those that keep the file name.
    /// </summary>
    private Dictionary<Change, Oid> Renames(List<Change> changes)
    {
        var result = new Dictionary<Change, Oid>();
        var added = changes.Where(c => c.Old.IsZero && _new.Contains(c.New)).ToList();
        if (added.Count == 0) return result;
        // What was moved without changes is already explained
        var moved = changes.Where(c => c.Old.IsZero).Select(c => c.New).ToHashSet();
        var removed = changes.Where(c => c.New.IsZero && !moved.Contains(c.Old)).ToList();
        if (removed.Count == 0) return result;

        // Comparing everything with everything would take too long in huge reorganizations
        var sameNameOnly = (long)added.Count * removed.Count > MaxRenamePairs;
        var sources = removed.Select(c => (Change: c, Text: Lines(c.Old) is { } old ? new Content(old.Lines) : null)).Where(s => s.Text != null).ToList();
        var pairs = new List<(Change Added, Change Removed, double Score, bool SameName)>();
        foreach (var file in added)
        {
            if (GitText.Split(_items.Read(file.New)!.Data) is not { Length: > 0 } lines) continue;
            var text = new Content(lines);
            foreach (var source in sources)
            {
                var sameName = Path.GetFileName(source.Change.Path) == Path.GetFileName(file.Path);
                if (sameNameOnly && !sameName) continue;
                var score = text.Similarity(source.Text!);
                if (score >= 0.5) pairs.Add((file, source.Change, score, sameName));
            }
        }
        var used = new HashSet<Change>();
        foreach (var pair in pairs.OrderByDescending(p => p.Score).ThenByDescending(p => p.SameName))
            if (!result.ContainsKey(pair.Added) && used.Add(pair.Removed)) result[pair.Added] = pair.Removed.Old;
        return result;
    }

    /// <summary>How many characters each distinct line of a file takes: enough to tell how much two files share.</summary>
    private sealed class Content
    {
        private readonly Dictionary<string, int> _count = new(StringComparer.Ordinal);
        private readonly long _length;

        public Content(string[] lines)
        {
            foreach (var line in lines)
            {
                _count[line] = _count.GetValueOrDefault(line) + 1;
                _length += line.Length;
            }
        }

        public double Similarity(Content other)
        {
            double longest = Math.Max(_length, other._length);
            if (Math.Min(_length, other._length) < longest / 2) return 0; // they cannot share half of it
            return _count.Sum(l => (long)Math.Min(l.Value, other._count.GetValueOrDefault(l.Key)) * l.Key.Length) / longest;
        }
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
        FlushFiles(); // it may be one of the versions written just now
        using var command = new SqlCommand("""
            SELECT p.Position, l.Id, l.Ending, l.Text
            FROM dbo.Blobs b INNER LOOP JOIN dbo.BlobLines p ON p.BlobId = b.Id
            INNER LOOP JOIN dbo.Lines l ON l.Id >= p.FirstLine AND l.Id < p.FirstLine + p.Lines
            WHERE b.Sha = @Sha OPTION (MAXDOP 1)
            """, _connection, _transaction) { CommandTimeout = 300 };
        command.Parameters.Add("@Sha", SqlDbType.Binary, 20).Value = id.ToBytes();
        using var reader = command.ExecuteReader();
        // Sorted here: SQL Server would reserve far more memory than needed, and wait for it
        var rows = new List<(int Position, long Id, string Text)>();
        while (reader.Read()) rows.Add((reader.GetInt32(0), reader.GetInt64(1), reader.GetString(3) + GitText.EndingText(reader.GetByte(2))));
        rows.Sort((a, b) => a.Position != b.Position ? a.Position.CompareTo(b.Position) : a.Id.CompareTo(b.Id));
        var version = rows.Count == 0 ? null : new Version([.. rows.Select(r => r.Id)], [.. rows.Select(r => r.Text)]);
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
        FlushFiles();
        CopyOrdered("dbo.Trees", _trees, "Id");
        CopyOrdered("dbo.TreeItems", _treeItems, "TreeId", "Position");
        CopyStaged("dbo.Binaries", _binaries);
        CopyStaged("dbo.Commits", _commits);
        CopyStaged("dbo.Changes", _changes);
        _binaryBytes = 0;
    }

    /// <summary>Called for many files: the other tables wait, since their temporary tables stay locked until the push ends.</summary>
    private void FlushFiles()
    {
        CopyOrdered("dbo.Lines", _lines, "Id");
        CopyOrdered("dbo.Blobs", _blobs, "Id");
        CopyOrdered("dbo.BlobLines", _runs, "BlobId", "Position");
    }

    /// <summary>Rows are already in the order of the table: without saying so, SQL Server would reserve tens of MB to sort even a few.</summary>
    private void CopyOrdered(string name, DataTable table, params string[] key)
    {
        if (table.Rows.Count > 0) Copy(name, table, key);
        table.Clear();
    }

    /// <summary>
    /// For tables that sort their rows for each index: a bulk copy reserves memory for thousands of rows of the largest
    /// size, whatever it gets, and with little memory it waits for minutes. From a temporary table the real size is known.
    /// </summary>
    private void CopyStaged(string name, DataTable table)
    {
        if (table.Rows.Count == 0) return;
        var columns = string.Join(", ", table.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
        Execute($"SELECT TOP (0) {columns} INTO #staging FROM {name}");
        Copy("#staging", table);
        Execute($"INSERT {name} ({columns}) SELECT {columns} FROM #staging; DROP TABLE #staging");
        table.Clear();
    }

    private void Execute(string sql)
    {
        using var command = new SqlCommand(sql, _connection, _transaction) { CommandTimeout = 0 };
        command.ExecuteNonQuery();
    }

    private void Copy(string name, DataTable table, params string[] key)
    {
        using var copy = new SqlBulkCopy(_connection, SqlBulkCopyOptions.CheckConstraints, _transaction) { DestinationTableName = name, BulkCopyTimeout = 0 };
        foreach (DataColumn column in table.Columns) copy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
        foreach (var column in key) copy.ColumnOrderHints.Add(column, SortOrder.Ascending);
        copy.WriteToServer(table);
    }

    private static DataTable Table(params (string Name, Type Type)[] columns)
    {
        var table = new DataTable();
        foreach (var (name, type) in columns) table.Columns.Add(name, type);
        return table;
    }
}
