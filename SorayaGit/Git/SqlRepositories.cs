using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace SorayaGit.Git;

/// <summary>Creates, finds, renames and drops the databases of the repositories.</summary>
public sealed class SqlRepositories
{
    private readonly string _connectionString;
    private readonly string _prefix;
    private readonly ConcurrentDictionary<string, string> _databases = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<SqlGitStore>> _stores = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<SqlRepository, string> _open = new();
    private readonly Lock _lock = new();

    /// <param name="connectionString">Connection to the main database, which holds the list of repositories.</param>
    public SqlRepositories(string connectionString)
    {
        _connectionString = connectionString;
        _prefix = new SqlConnectionStringBuilder(connectionString).InitialCatalog + "_";
        using var connection = Connect();
        Execute(connection, """
            IF OBJECT_ID('dbo.GitRepositories') IS NULL
            CREATE TABLE dbo.GitRepositories
            (
                Name         nvarchar(200) NOT NULL CONSTRAINT PK_GitRepositories PRIMARY KEY,
                DatabaseName sysname       NOT NULL CONSTRAINT UX_GitRepositories_DatabaseName UNIQUE,
                CreatedAt    datetime2(0)  NOT NULL CONSTRAINT DF_GitRepositories_CreatedAt DEFAULT SYSUTCDATETIME()
            )
            """);
        using var command = new SqlCommand("SELECT Name, DatabaseName FROM dbo.GitRepositories", connection);
        using var reader = command.ExecuteReader();
        while (reader.Read()) _databases[reader.GetString(0)] = reader.GetString(1);
    }

    public IReadOnlyCollection<string> Names => [.. _databases.Keys.Order(StringComparer.OrdinalIgnoreCase)];
    public bool Exists(string name) => _databases.ContainsKey(name);
    public string? DatabaseOf(string name) => _databases.GetValueOrDefault(name);

    /// <summary>The store of a repository, with everything written so far through open handles.</summary>
    public SqlGitStore Store(string name)
    {
        if (!_databases.TryGetValue(name, out var database)) throw new LibGit2Sharp.RepositoryNotFoundException($"Repository '{name}' not found");
        foreach (var handle in _open.Where(o => o.Value.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            // A conflict here belongs to whoever holds that handle, and will be reported to them
            try { handle.Key.Sync(); } catch (RefConflictException) { }
        }
        return StoreOf(database);
    }

    /// <summary>Raised with the name of a database when its branches or tags change.</summary>
    public event Action<string>? Changed;

    internal IReadOnlyCollection<string> Databases => [.. _databases.Values];

    /// <summary>Null when that database no longer belongs to a repository.</summary>
    internal SqlGitStore? StoreOfDatabase(string database) =>
        _databases.Values.Contains(database, StringComparer.OrdinalIgnoreCase) ? StoreOf(database) : null;

    private SqlGitStore StoreOf(string database)
    {
        var lazy = _stores.GetOrAdd(database, d => new Lazy<SqlGitStore>(() =>
        {
            var store = new SqlGitStore(ConnectionString(d));
            store.RefsChanged += () => Changed?.Invoke(d);
            return store;
        }));
        try
        {
            return lazy.Value;
        }
        catch
        {
            _stores.TryRemove(new KeyValuePair<string, Lazy<SqlGitStore>>(database, lazy)); // retry next time
            throw;
        }
    }

    internal SqlRepository Open(string name, Quarantine? quarantine)
    {
        var repository = new SqlRepository(Store(name), quarantine, closed => _open.TryRemove(closed, out _));
        _open[repository] = name;
        return repository;
    }

    public void Create(string name)
    {
        lock (_lock)
        {
            if (Exists(name)) throw new InvalidOperationException($"Repository '{name}' already exists");
            using var connection = Connect();
            var database = FreeName(connection, name);
            Execute(connection, $"CREATE DATABASE {Quote(database)}");
            try
            {
                // Readers never wait for a push, and a push never waits for readers
                Execute(connection, $"ALTER DATABASE {Quote(database)} SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE");
                StoreOf(database);
                Execute(connection, "INSERT dbo.GitRepositories (Name, DatabaseName) VALUES (@Name, @Database)", ("@Name", name), ("@Database", database));
            }
            catch
            {
                Drop(connection, database);
                throw;
            }
            _databases[name] = database;
        }
    }

    public void Rename(string oldName, string newName)
    {
        lock (_lock)
        {
            if (!_databases.TryGetValue(oldName, out var database)) throw new DirectoryNotFoundException($"Repository '{oldName}' not found");
            if (Exists(newName)) throw new InvalidOperationException($"Repository '{newName}' already exists");
            using var connection = Connect();
            var renamed = FreeName(connection, newName);
            Forget(database);
            Execute(connection, $"ALTER DATABASE {Quote(database)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE");
            try
            {
                Execute(connection, $"ALTER DATABASE {Quote(database)} MODIFY NAME = {Quote(renamed)}");
                Execute(connection, "UPDATE dbo.GitRepositories SET Name = @New, DatabaseName = @Database WHERE Name = @Old",
                    ("@New", newName), ("@Database", renamed), ("@Old", oldName));
                database = renamed;
                _databases.TryRemove(oldName, out _);
                _databases[newName] = renamed;
                Changed?.Invoke(renamed);
            }
            finally
            {
                Execute(connection, $"ALTER DATABASE {Quote(database)} SET MULTI_USER");
            }
        }
    }

    public void Delete(string name)
    {
        lock (_lock)
        {
            if (!_databases.TryRemove(name, out var database)) return;
            Forget(database);
            using var connection = Connect();
            Execute(connection, "DELETE dbo.GitRepositories WHERE Name = @Name", ("@Name", name));
            Drop(connection, database);
        }
    }

    /// <summary>Space taken by all the repository databases.</summary>
    public long TotalBytes()
    {
        using var connection = Connect();
        using var command = new SqlCommand("""
            SELECT ISNULL(SUM(CAST(f.size AS bigint)) * 8192, 0)
            FROM sys.master_files f JOIN dbo.GitRepositories r ON f.database_id = DB_ID(r.DatabaseName)
            """, connection);
        return (long)command.ExecuteScalar();
    }

    private void Forget(string database)
    {
        _stores.TryRemove(database, out _);
        using var connection = new SqlConnection(ConnectionString(database));
        SqlConnection.ClearPool(connection);
    }

    private void Drop(SqlConnection connection, string database)
    {
        Forget(database);
        Execute(connection, $"""
            IF DB_ID(@Name) IS NOT NULL
            BEGIN
                ALTER DATABASE {Quote(database)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                DROP DATABASE {Quote(database)};
            END
            """, ("@Name", database));
    }

    /// <summary>For example SorayaGit_MyRepo, or SorayaGit_MyRepo_2 if that database is already there.</summary>
    private string FreeName(SqlConnection connection, string repository)
    {
        var name = _prefix + Regex.Replace(repository, "[^A-Za-z0-9_-]", "_");
        if (name.Length > 110) name = name[..110];
        for (var i = 1; ; i++)
        {
            var candidate = i == 1 ? name : $"{name}_{i}";
            using var command = new SqlCommand("SELECT DB_ID(@Name)", connection);
            command.Parameters.AddWithValue("@Name", candidate);
            if (command.ExecuteScalar() is DBNull or null) return candidate;
        }
    }

    private string ConnectionString(string database) => new SqlConnectionStringBuilder(_connectionString) { InitialCatalog = database }.ConnectionString;

    private SqlConnection Connect()
    {
        var connection = new SqlConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static string Quote(string name) => $"[{name.Replace("]", "]]")}]";

    private static void Execute(SqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 300 };
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }
}
