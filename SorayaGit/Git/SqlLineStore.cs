using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;

namespace SorayaGit.Git;

/// <summary>Keeps the line index in the database of its repository.</summary>
public sealed class SqlLineStore(SqlGitStore store) : ILineStore
{
    public IReadOnlyList<Oid> Commits()
    {
        using var connection = store.Open();
        using var command = new SqlCommand("SELECT Sha FROM dbo.CodeCommits ORDER BY CorrelationId", connection);
        using var reader = command.ExecuteReader();
        var commits = new List<Oid>();
        while (reader.Read()) commits.Add(Oid.FromBytes(reader.GetSqlBinary(0).Value));
        return commits;
    }

    public Dictionary<string, int> Files()
    {
        using var connection = store.Open();
        using var command = new SqlCommand("SELECT Path, Id FROM dbo.CodeFiles", connection);
        using var reader = command.ExecuteReader();
        var files = new Dictionary<string, int>(StringComparer.Ordinal);
        while (reader.Read()) files[reader.GetString(0)] = reader.GetInt32(1);
        return files;
    }

    public long LastLineId()
    {
        using var connection = store.Open();
        using var command = new SqlCommand("SELECT ISNULL(MAX(Id), 0) FROM dbo.CodeLines", connection) { CommandTimeout = 0 };
        return (long)command.ExecuteScalar();
    }

    public List<CodeLine> Lines(int fileId, bool includeDead)
    {
        using var connection = store.Open();
        using var command = new SqlCommand("SELECT Id, SortKey, CorrelationId, WrittenIn, CancelCorrelationId FROM dbo.CodeLines WHERE FileId = @File"
            + (includeDead ? "" : " AND CancelCorrelationId IS NULL") + " ORDER BY SortKey", connection) { CommandTimeout = 120 };
        command.Parameters.Add("@File", SqlDbType.Int).Value = fileId;
        using var reader = command.ExecuteReader();
        var result = new List<CodeLine>();
        while (reader.Read())
        {
            result.Add(new CodeLine
            {
                Id = reader.GetInt64(0), FileId = fileId, SortKey = reader.GetInt64(1), CorrelationId = reader.GetInt32(2),
                WrittenIn = Oid.FromBytes(reader.GetSqlBinary(3).Value), CancelCorrelationId = reader.IsDBNull(4) ? null : reader.GetInt32(4)
            });
        }
        return result;
    }

    public void Save(LineBatch batch)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction();

        Copy("dbo.CodeCommits", [("CorrelationId", typeof(int)), ("Sha", typeof(byte[]))],
            batch.Commits.Select((id, i) => new object[] { batch.FirstNumber + i, id.ToBytes() }));
        Copy("dbo.CodeFiles", [("Id", typeof(int)), ("Path", typeof(string))], batch.Files.Select(f => new object[] { f.Id, f.Path }));
        Copy("dbo.CodeLines",
            [("FileId", typeof(int)), ("Id", typeof(long)), ("SortKey", typeof(long)), ("CorrelationId", typeof(int)), ("CancelCorrelationId", typeof(int)), ("WrittenIn", typeof(byte[])), ("Text", typeof(string))],
            batch.Added.OrderBy(l => l.FileId).ThenBy(l => l.Id)
                .Select(l => new object[] { l.FileId, l.Id, l.SortKey, l.CorrelationId, (object?)l.CancelCorrelationId ?? DBNull.Value, l.WrittenIn.ToBytes(), l.Text! }));

        if (batch.Changed.Count > 0)
        {
            using var command = new SqlCommand("""
                UPDATE l SET SortKey = c.SortKey, CancelCorrelationId = c.CancelCorrelationId
                FROM dbo.CodeLines l JOIN @Changes c ON c.FileId = l.FileId AND c.Id = l.Id
                OPTION (RECOMPILE)
                """, connection, transaction) { CommandTimeout = 0 };
            command.Parameters.Add(new SqlParameter("@Changes", SqlDbType.Structured) { TypeName = "dbo.LineChanges", Value = Records(batch.Changed) });
            command.ExecuteNonQuery();
        }
        transaction.Commit();

        void Copy(string name, (string Name, Type Type)[] columns, IEnumerable<object[]> rows)
        {
            using var table = new DataTable();
            foreach (var column in columns) table.Columns.Add(column.Name, column.Type);
            using var copy = new SqlBulkCopy(connection, SqlBulkCopyOptions.CheckConstraints, transaction) { DestinationTableName = name, BulkCopyTimeout = 0 };
            foreach (var column in columns) copy.ColumnMappings.Add(column.Name, column.Name);
            foreach (var chunk in rows.Chunk(20_000))
            {
                foreach (var row in chunk) table.Rows.Add(row);
                copy.WriteToServer(table);
                table.Clear();
            }
        }
    }

    private static IEnumerable<SqlDataRecord> Records(IEnumerable<CodeLine> lines)
    {
        var record = new SqlDataRecord(new SqlMetaData("FileId", SqlDbType.Int), new SqlMetaData("Id", SqlDbType.BigInt),
            new SqlMetaData("SortKey", SqlDbType.BigInt), new SqlMetaData("CancelCorrelationId", SqlDbType.Int));
        foreach (var line in lines)
        {
            record.SetInt32(0, line.FileId);
            record.SetInt64(1, line.Id);
            record.SetInt64(2, line.SortKey);
            if (line.CancelCorrelationId is { } died) record.SetInt32(3, died); else record.SetDBNull(3);
            yield return record;
        }
    }

    public void Rollback(int number)
    {
        using var connection = store.Open();
        using var command = new SqlCommand("""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DELETE dbo.CodeLines WHERE CorrelationId > @Number;
            UPDATE dbo.CodeLines SET CancelCorrelationId = NULL WHERE CancelCorrelationId > @Number;
            DELETE dbo.CodeCommits WHERE CorrelationId > @Number;
            COMMIT;
            """, connection) { CommandTimeout = 0 };
        command.Parameters.Add("@Number", SqlDbType.Int).Value = number;
        command.ExecuteNonQuery();
    }
}
