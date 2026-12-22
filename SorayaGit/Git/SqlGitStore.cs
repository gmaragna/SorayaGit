using System.Collections.Concurrent;
using System.Data;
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
        return Remember(ReadObjects(connection, null, [id])).SingleOrDefault();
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
        foreach (var item in Remember(ReadObjects(connection, null, missing))) result[item.Id] = item;
        return result;
    }

    public (GitType Type, long Size)? ReadHeader(Oid id)
    {
        if (Cache.TryGetValue((this, id), out RawObject? cached)) return (cached!.Type, cached.Data.Length);
        using var connection = Open();
        using var command = new SqlCommand("SELECT TOP (1) Type, Size FROM dbo.vw_Objects WHERE Sha = @Sha", connection);
        command.Parameters.Add("@Sha", SqlDbType.Binary, 20).Value = id.ToBytes();
        using var reader = command.ExecuteReader(CommandBehavior.SingleRow);
        return reader.Read() ? ((GitType)reader.GetByte(0), reader.GetInt64(1)) : null;
    }

    public IReadOnlySet<Oid> Existing(IReadOnlyCollection<Oid> ids)
    {
        if (ids.Count == 0) return new HashSet<Oid>();
        using var connection = Open();
        return Existing(connection, null, ids);
    }

    internal static HashSet<Oid> Existing(SqlConnection connection, SqlTransaction? transaction, IReadOnlyCollection<Oid> ids)
    {
        var result = new HashSet<Oid>();
        using var command = Procedure(connection, transaction, "dbo.usp_ExistingObjects", ids.Distinct());
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(Oid.FromBytes(reader.GetSqlBinary(0).Value));
        return result;
    }

    public IReadOnlyList<Oid> FindPrefix(string hex)
    {
        hex = hex.ToLowerInvariant();
        using var connection = Open();
        using var command = new SqlCommand("SELECT TOP (2) Sha FROM dbo.vw_Objects WHERE Sha BETWEEN @From AND @To", connection);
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
        using var command = new SqlCommand("SELECT Sha FROM dbo.vw_Objects", connection) { CommandTimeout = 0 };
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
        // Commits are read before the files they explain, in whatever order everything arrived
        using var items = new Quarantine();
        foreach (var item in objects) items.Add(item);

        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        if (items.Count > 0) LineWriter.Save(connection, transaction, items);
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

    private static SqlCommand Procedure(SqlConnection connection, SqlTransaction? transaction, string name, IEnumerable<Oid> ids)
    {
        var meta = new SqlMetaData("Sha", SqlDbType.Binary, 20);
        var command = new SqlCommand(name, connection, transaction) { CommandType = CommandType.StoredProcedure, CommandTimeout = 300 };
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

    private List<RawObject> Remember(List<RawObject> items)
    {
        foreach (var item in items)
            if (item.Data.Length <= CacheableSize)
                Cache.Set((this, item.Id), item, new MemoryCacheEntryOptions { Size = item.Data.Length + 200, SlidingExpiration = TimeSpan.FromMinutes(30) });
        return items;
    }

    /// <summary>Puts the objects back together from their rows, and checks that they are what their id says.</summary>
    internal static List<RawObject> ReadObjects(SqlConnection connection, SqlTransaction? transaction, IEnumerable<Oid> ids)
    {
        var result = new List<RawObject>();
        using var command = Procedure(connection, transaction, "dbo.usp_ReadObjects", ids);
        using var reader = command.ExecuteReader();
        Oid Id(int column) => Oid.FromBytes(reader.GetSqlBinary(column).Value);

        while (reader.Read())
        {
            var data = new byte[reader.GetInt64(2)];
            using (var gzip = new GZipStream(new MemoryStream(reader.GetSqlBinary(3).Value), CompressionMode.Decompress)) gzip.ReadExactly(data);
            Add(Id(0), (GitType)reader.GetByte(1), data);
        }

        reader.NextResult();
        while (reader.Read())
            Add(Id(0), GitType.Commit, GitText.JoinCommit(new CommitRow(Id(1), [.. reader.GetSqlBinary(2).Value.Chunk(20).Select(p => Oid.FromBytes(p))],
                reader.GetString(3), reader.GetString(4), reader.GetDateTimeOffset(5),
                reader.GetString(6), reader.GetString(7), reader.GetDateTimeOffset(8), reader.GetString(9))));

        reader.NextResult();
        var trees = new Dictionary<int, (Oid Id, List<(string, string, Oid)> Items)>();
        while (reader.Read()) trees[reader.GetInt32(0)] = (Id(1), []);
        reader.NextResult();
        while (reader.Read()) trees[reader.GetInt32(0)].Items.Add((reader.GetString(1), reader.GetString(2), Id(3)));
        foreach (var (id, items) in trees.Values) Add(id, GitType.Tree, GitText.JoinTree(items));

        reader.NextResult();
        var blobs = new Dictionary<int, (Oid Id, int Size, List<(int Position, long Line, byte Ending, string Text)> Lines)>();
        while (reader.Read()) blobs[reader.GetInt32(0)] = (Id(1), (int)reader.GetInt64(2), []);
        reader.NextResult();
        while (reader.Read())
            blobs[reader.GetInt32(0)].Lines.Add((reader.GetInt32(1), reader.GetInt64(2), reader.GetByte(3), reader.GetString(4)));
        foreach (var (id, size, lines) in blobs.Values)
        {
            lines.Sort((a, b) => a.Position != b.Position ? a.Position.CompareTo(b.Position) : a.Line.CompareTo(b.Line));
            var data = new MemoryStream(size);
            // Line by line, but a character can be cut in two only between UTF-16 pairs, and the writer never does that
            foreach (var line in lines)
            {
                data.Write(Encoding.UTF8.GetBytes(line.Text));
                data.Write(line.Ending switch { 0 => ""u8, 1 => "\n"u8, _ => "\r\n"u8 });
            }
            Add(id, GitType.Blob, data.ToArray());
        }
        return result;

        void Add(Oid id, GitType type, byte[] data)
        {
            if (RawObject.Hash(type, data) != id) throw new InvalidDataException($"The rows of {type} {id} do not give it back");
            result.Add(new RawObject(id, type, data));
        }
    }

    /// <summary>Same format as the COMPRESS function of SQL Server, so DECOMPRESS can read it.</summary>
    internal static byte[] Compress(byte[] data)
    {
        // GZipStream writes nothing for empty content: this is an empty gzip file
        if (data.Length == 0) return [0x1f, 0x8b, 8, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal)) gzip.Write(data);
        return output.ToArray();
    }
}
