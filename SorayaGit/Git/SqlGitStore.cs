using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Extensions.Caching.Memory;

namespace SorayaGit.Git;

/// <summary>One repository, one SQL Server database.</summary>
public sealed class SqlGitStore : IGitStore
{
    // Objects never change, so they can be cached without ever being refreshed. Shared by all repositories.
    private static readonly MemoryCache Cache = new(new MemoryCacheOptions { SizeLimit = 256L << 20 });
    private const int CacheableSize = 1 << 20;

    private readonly string _connectionString;
    private readonly ConcurrentDictionary<Oid, CommitInfo> _commits = new();
    private readonly Lock _commitsLock = new();
    private long _lastCommit;

    public SqlGitStore(string connectionString)
    {
        _connectionString = connectionString;
        using var connection = Open();
        SqlRepositorySchema.Ensure(connection);
    }

    /// <summary>Raised after a branch or a tag has been saved.</summary>
    public event Action? RefsChanged;

    public SqlConnection Open()
    {
        var connection = new SqlConnection(_connectionString);
        connection.Open();
        return connection;
    }

    public RawObject? Read(Oid id)
    {
        if (Cache.TryGetValue((this, id), out RawObject? cached)) return cached;
        using var connection = Open();
        using var command = new SqlCommand("SELECT Sha, Type, Size, Data FROM dbo.Objects WHERE Sha = @Sha", connection);
        command.Parameters.Add("@Sha", SqlDbType.Binary, 20).Value = id.ToBytes();
        using var reader = command.ExecuteReader(CommandBehavior.SingleRow);
        return reader.Read() ? Load(reader) : null;
    }

    public IReadOnlyDictionary<Oid, RawObject> ReadMany(IReadOnlyCollection<Oid> ids)
    {
        var result = new Dictionary<Oid, RawObject>(ids.Count);
        var missing = new List<Oid>();
        foreach (var id in ids.Distinct())
        {
            if (Cache.TryGetValue((this, id), out RawObject? cached)) result[id] = cached!;
            else missing.Add(id);
        }
        if (missing.Count == 0) return result;

        using var connection = Open();
        using var command = Procedure(connection, "dbo.usp_ReadObjects", missing);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var item = Load(reader);
            result[item.Id] = item;
        }
        return result;
    }

    public (GitType Type, long Size)? ReadHeader(Oid id)
    {
        if (Cache.TryGetValue((this, id), out RawObject? cached)) return (cached!.Type, cached.Data.Length);
        using var connection = Open();
        using var command = new SqlCommand("SELECT Type, Size FROM dbo.Objects WHERE Sha = @Sha", connection);
        command.Parameters.Add("@Sha", SqlDbType.Binary, 20).Value = id.ToBytes();
        using var reader = command.ExecuteReader(CommandBehavior.SingleRow);
        return reader.Read() ? ((GitType)reader.GetByte(0), reader.GetInt64(1)) : null;
    }

    public IReadOnlySet<Oid> Existing(IReadOnlyCollection<Oid> ids)
    {
        var result = new HashSet<Oid>();
        if (ids.Count == 0) return result;
        using var connection = Open();
        using var command = Procedure(connection, "dbo.usp_ExistingObjects", ids.Distinct());
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(Oid.FromBytes(reader.GetSqlBinary(0).Value));
        return result;
    }

    public IReadOnlyList<Oid> FindPrefix(string hex)
    {
        hex = hex.ToLowerInvariant();
        using var connection = Open();
        using var command = new SqlCommand("SELECT TOP (2) Sha FROM dbo.Objects WHERE Sha BETWEEN @From AND @To", connection);
        command.Parameters.Add("@From", SqlDbType.Binary, 20).Value = Convert.FromHexString(hex.PadRight(40, '0'));
        command.Parameters.Add("@To", SqlDbType.Binary, 20).Value = Convert.FromHexString(hex.PadRight(40, 'f'));
        using var reader = command.ExecuteReader();
        var result = new List<Oid>();
        while (reader.Read()) result.Add(Oid.FromBytes(reader.GetSqlBinary(0).Value));
        return result;
    }

    public IEnumerable<Oid> AllIds()
    {
        using var connection = Open();
        using var command = new SqlCommand("SELECT Sha FROM dbo.Objects", connection) { CommandTimeout = 0 };
        using var reader = command.ExecuteReader();
        while (reader.Read()) yield return Oid.FromBytes(reader.GetSqlBinary(0).Value);
    }

    public CommitInfo? Commit(Oid id)
    {
        if (_commits.TryGetValue(id, out var commit)) return commit;
        // Loads all the commits saved since the last time: walking a history must not cost one query per commit.
        lock (_commitsLock)
        {
            if (_commits.TryGetValue(id, out commit)) return commit;
            using var connection = Open();
            using (var command = new SqlCommand("SELECT Seq, Sha, Tree, Parents FROM dbo.Commits WHERE Seq > @Last ORDER BY Seq", connection) { CommandTimeout = 120 })
            {
                command.Parameters.Add("@Last", SqlDbType.BigInt).Value = _lastCommit;
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    _lastCommit = reader.GetInt64(0);
                    _commits[Oid.FromBytes(reader.GetSqlBinary(1).Value)] = Info(reader, 2);
                }
            }
            if (_commits.TryGetValue(id, out commit)) return commit;

            // A transaction with a lower number may have finished after a higher one was read
            using var single = new SqlCommand("SELECT Tree, Parents FROM dbo.Commits WHERE Sha = @Sha", connection);
            single.Parameters.Add("@Sha", SqlDbType.Binary, 20).Value = id.ToBytes();
            using var row = single.ExecuteReader();
            if (!row.Read()) return null;
            return _commits[id] = Info(row, 0);
        }

        static CommitInfo Info(SqlDataReader reader, int column)
        {
            var parents = reader.GetSqlBinary(column + 1).Value;
            return new CommitInfo(Oid.FromBytes(reader.GetSqlBinary(column).Value),
                [.. parents.Chunk(20).Select(p => Oid.FromBytes(p))]);
        }
    }

    public IReadOnlyDictionary<string, GitRef> ReadRefs()
    {
        using var connection = Open();
        using var command = new SqlCommand("SELECT Name, Sha, Target FROM dbo.Refs", connection);
        using var reader = command.ExecuteReader();
        var refs = new Dictionary<string, GitRef>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var name = reader.GetString(0);
            refs[name] = reader.IsDBNull(1)
                ? new GitRef(name, Oid.Zero, reader.GetString(2))
                : new GitRef(name, Oid.FromBytes(reader.GetSqlBinary(1).Value));
        }
        return refs;
    }

    public void Save(IEnumerable<RawObject> objects, IReadOnlyCollection<RefChange> changes)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        Insert(connection, transaction, objects);
        if (changes.Count > 0)
        {
            using var command = new SqlCommand("dbo.usp_UpdateRefs", connection, transaction) { CommandType = CommandType.StoredProcedure };
            command.Parameters.Add(new SqlParameter("@Changes", SqlDbType.Structured) { TypeName = "dbo.RefChanges", Value = changes.Select(Record).ToList() });
            try
            {
                command.ExecuteNonQuery();
            }
            catch (SqlException ex) when (ex.Number == 50001)
            {
                throw new RefConflictException(ex.Message);
            }
        }
        transaction.Commit();
        if (changes.Count > 0) RefsChanged?.Invoke();
    }

    /// <summary>Saves a large file, streaming it. Returns its size, or null if it is not what the id says.</summary>
    public async Task<long?> SaveLfsAsync(string oid, Stream content, CancellationToken cancellationToken)
    {
        // Checked before it gets to the database: once there, it would be served as good
        await using var file = Quarantine.TempFile();
        await content.CopyToAsync(file, cancellationToken);
        file.Position = 0;
        var hash = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(file, cancellationToken));
        if (hash != oid) return null;

        file.Position = 0;
        await using var connection = Open();
        await using var command = new SqlCommand("""
            INSERT dbo.LfsObjects (Oid, Size, Data)
            SELECT @Oid, @Size, @Data WHERE NOT EXISTS (SELECT 1 FROM dbo.LfsObjects WITH (UPDLOCK, HOLDLOCK) WHERE Oid = @Oid)
            """, connection) { CommandTimeout = 0 };
        command.Parameters.Add("@Oid", SqlDbType.Char, 64).Value = oid;
        command.Parameters.Add("@Size", SqlDbType.BigInt).Value = file.Length;
        command.Parameters.Add("@Data", SqlDbType.VarBinary, -1).Value = file;
        await command.ExecuteNonQueryAsync(cancellationToken);
        return file.Length;
    }

    /// <summary>A stream that reads straight from the database and closes the connection with itself.</summary>
    public async Task<Stream?> OpenLfsAsync(string oid, CancellationToken cancellationToken)
    {
        var connection = Open();
        try
        {
            var command = new SqlCommand("SELECT Data FROM dbo.LfsObjects WHERE Oid = @Oid", connection) { CommandTimeout = 0 };
            command.Parameters.Add("@Oid", SqlDbType.Char, 64).Value = oid;
            var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess | CommandBehavior.CloseConnection, cancellationToken);
            if (await reader.ReadAsync(cancellationToken)) return new ReaderStream(reader);
            await reader.DisposeAsync();
            return null;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private sealed class ReaderStream(SqlDataReader reader) : Stream
    {
        private readonly Stream _data = reader.GetStream(0);
        public override int Read(byte[] buffer, int offset, int count) => _data.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _data.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _data.ReadAsync(buffer, cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing) { _data.Dispose(); reader.Dispose(); }
            base.Dispose(disposing);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static void Insert(SqlConnection connection, SqlTransaction transaction, IEnumerable<RawObject> objects)
    {
        using var objectTable = new DataTable();
        objectTable.Columns.Add("Sha", typeof(byte[]));
        objectTable.Columns.Add("Type", typeof(byte));
        objectTable.Columns.Add("Size", typeof(long));
        objectTable.Columns.Add("Data", typeof(byte[]));
        using var commitTable = new DataTable();
        foreach (var name in new[] { "Sha", "Tree", "Parents" }) commitTable.Columns.Add(name, typeof(byte[]));
        foreach (var name in new[] { "AuthorName", "AuthorEmail" }) commitTable.Columns.Add(name, typeof(string));
        foreach (var name in new[] { "AuthoredAt", "CommittedAt" }) commitTable.Columns.Add(name, typeof(DateTimeOffset));
        commitTable.Columns.Add("Message", typeof(string));

        long pending = 0;
        foreach (var item in objects)
        {
            var data = Compress(item.Data);
            pending += data.Length;
            objectTable.Rows.Add(item.Id.ToBytes(), (byte)item.Type, (long)item.Data.Length, data);
            if (item.Type == GitType.Commit) AddCommit(commitTable, item);
            if (objectTable.Rows.Count >= 2000 || pending > 32 << 20) Flush();
        }
        Flush();

        void Flush()
        {
            Copy("dbo.Objects", objectTable);
            Copy("dbo.Commits", commitTable);
            pending = 0;
        }

        void Copy(string name, DataTable table)
        {
            if (table.Rows.Count == 0) return;
            using var copy = new SqlBulkCopy(connection, SqlBulkCopyOptions.CheckConstraints, transaction) { DestinationTableName = name, BulkCopyTimeout = 0 };
            foreach (DataColumn column in table.Columns) copy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            copy.WriteToServer(table);
            table.Clear();
        }
    }

    private static void AddCommit(DataTable table, RawObject item)
    {
        var info = GitLinks.Commit(item.Data);
        var text = Encoding.UTF8.GetString(item.Data);
        var end = text.IndexOf("\n\n", StringComparison.Ordinal);
        var headers = (end < 0 ? text : text[..end]).Split('\n');
        var author = Person(headers.FirstOrDefault(h => h.StartsWith("author ", StringComparison.Ordinal))?[7..] ?? "");
        var committer = Person(headers.FirstOrDefault(h => h.StartsWith("committer ", StringComparison.Ordinal))?[10..] ?? "");
        table.Rows.Add(item.Id.ToBytes(), info.Tree.ToBytes(), info.Parents.SelectMany(p => p.ToBytes()).ToArray(),
            author.Name, author.Email, author.When, committer.When, end < 0 ? "" : text[(end + 2)..]);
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

    private static SqlDataRecord Record(RefChange change)
    {
        var record = new SqlDataRecord(
            new SqlMetaData("Name", SqlDbType.NVarChar, 400),
            new SqlMetaData("OldSha", SqlDbType.Binary, 20), new SqlMetaData("OldTarget", SqlDbType.NVarChar, 400),
            new SqlMetaData("NewSha", SqlDbType.Binary, 20), new SqlMetaData("NewTarget", SqlDbType.NVarChar, 400));
        record.SetString(0, change.Name);
        Set(1, change.Old, change.OldTarget);
        Set(3, change.New, change.NewTarget);
        return record;

        void Set(int column, Oid id, string? target)
        {
            if (id.IsZero) record.SetDBNull(column); else record.SetValue(column, id.ToBytes());
            if (target == null) record.SetDBNull(column + 1); else record.SetString(column + 1, target);
        }
    }

    private static SqlCommand Procedure(SqlConnection connection, string name, IEnumerable<Oid> ids)
    {
        var meta = new SqlMetaData("Sha", SqlDbType.Binary, 20);
        var command = new SqlCommand(name, connection) { CommandType = CommandType.StoredProcedure, CommandTimeout = 300 };
        command.Parameters.Add(new SqlParameter("@Ids", SqlDbType.Structured)
        {
            TypeName = "dbo.ShaList",
            Value = ids.Select(id =>
            {
                var record = new SqlDataRecord(meta);
                record.SetValue(0, id.ToBytes());
                return record;
            }).ToList()
        });
        return command;
    }

    private RawObject Load(SqlDataReader reader)
    {
        var id = Oid.FromBytes(reader.GetSqlBinary(0).Value);
        var data = new byte[reader.GetInt64(2)];
        using (var gzip = new GZipStream(new MemoryStream(reader.GetSqlBinary(3).Value), CompressionMode.Decompress)) gzip.ReadExactly(data);
        var item = new RawObject(id, (GitType)reader.GetByte(1), data);
        if (data.Length <= CacheableSize)
            Cache.Set((this, id), item, new MemoryCacheEntryOptions { Size = data.Length + 200, SlidingExpiration = TimeSpan.FromMinutes(30) });
        return item;
    }

    /// <summary>Same format as the COMPRESS function of SQL Server, so DECOMPRESS can read it.</summary>
    private static byte[] Compress(byte[] data)
    {
        // GZipStream writes nothing for empty content: this is an empty gzip file
        if (data.Length == 0) return [0x1f, 0x8b, 8, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal)) gzip.Write(data);
        return output.ToArray();
    }
}
