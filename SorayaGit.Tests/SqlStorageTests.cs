using System.Text;
using LibGit2Sharp;
using Microsoft.Data.SqlClient;
using SorayaGit.Git;

namespace SorayaGit.Tests;

/// <summary>
/// Repositories stored in SQL Server. The storage is chosen once per process, so these tests
/// only run on their own: TEST_SQLSTORAGE=1 dotnet test --filter SqlStorageTests
/// </summary>
public sealed class SqlStorageFactAttribute : FactAttribute
{
    public SqlStorageFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("TEST_SQLSTORAGE") != "1" || string.IsNullOrEmpty(SqlServerFactAttribute.Server))
            Skip = "TEST_SQLSTORAGE is not set";
    }
}

public sealed class SqlStorageFixture : IDisposable
{
    public string Database { get; } = $"SorayaGitStorage_{Guid.NewGuid():N}"[..28];

    public SqlStorageFixture()
    {
        if (new SqlStorageFactAttribute().Skip != null) return;
        Execute("master", $"CREATE DATABASE [{Database}]");
        GitStorage.UseSqlServer(ConnectionString(Database));
    }

    public static string ConnectionString(string database) => $"{SqlServerFactAttribute.Server};Database={database}";

    public static void Execute(string database, string sql)
    {
        using var connection = new SqlConnection(ConnectionString(database));
        connection.Open();
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        command.ExecuteNonQuery();
    }

    public static List<object?[]> Query(string database, string sql)
    {
        using var connection = new SqlConnection(ConnectionString(database));
        connection.Open();
        using var command = new SqlCommand(sql, connection);
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }
        return rows;
    }

    public void Dispose()
    {
        if (GitStorage.Sql == null) return;
        foreach (var name in GitStorage.Sql.Names) GitStorage.Sql.Delete(name);
        GitStorage.UseDisk();
        SqlConnection.ClearAllPools();
        Execute("master", $"DROP DATABASE [{Database}]");
    }
}

public class SqlStorageTests(SqlStorageFixture fixture) : IClassFixture<SqlStorageFixture>
{
    private static readonly Signature Author = new("Niccolò", "nic@example.com", new DateTimeOffset(2026, 12, 22, 3, 0, 0, TimeSpan.FromHours(1)));

    private static string NewRepository()
    {
        var path = Path.Combine("/repos", "r" + Guid.NewGuid().ToString("N")[..10] + ".git");
        SorayaGit.Services.BareRepo.Create(path);
        return path;
    }

    private static string Commit(IRepository repo, string branch, string message, params (string Path, string Text)[] files)
    {
        var parent = repo.Branches[branch]?.Tip;
        var tree = parent == null ? new TreeDefinition() : TreeDefinition.From(parent.Tree);
        foreach (var (path, text) in files)
            tree.Add(path, repo.ObjectDatabase.CreateBlob(new MemoryStream(Encoding.UTF8.GetBytes(text))), Mode.NonExecutableFile);
        var commit = repo.ObjectDatabase.CreateCommit(Author, Author, message, repo.ObjectDatabase.CreateTree(tree), parent == null ? [] : [parent], false);
        if (parent == null) repo.Refs.Add("refs/heads/" + branch, commit.Id);
        else repo.Refs.UpdateTarget(repo.Refs["refs/heads/" + branch], commit.Id);
        return commit.Sha;
    }

    private static string DatabaseOf(string path) => GitStorage.Sql!.DatabaseOf(GitStorage.NameOf(path)!)!;

    [SqlStorageFact]
    public void Commits_Are_Saved_And_Read_Back()
    {
        var path = NewRepository();
        string first, second;
        using (var repo = GitStorage.Open(path))
        {
            Assert.Null(repo.Head.Tip);
            first = Commit(repo, "main", "uno", ("a.txt", "ciao\n"), ("vuoto", ""));
            second = Commit(repo, "main", "due", ("a.txt", "ciao\nperché\n"), ("src/b.cs", "// TODO"));

            // Whoever opens it now already sees the new commits, as it would on disk
            using var other = GitStorage.Open(path);
            Assert.Equal(second, other.Head.Tip.Sha);
        }

        using var read = GitStorage.Open(path);
        Assert.Equal("main", read.Head.FriendlyName);
        Assert.Equal([second, first], read.Commits.Select(c => c.Sha));
        Assert.Equal("ciao\nperché\n", ((Blob)read.Head.Tip["a.txt"].Target).GetContentText());
        Assert.Equal(0, ((Blob)read.Head.Tip["vuoto"].Target).Size);
        Assert.Equal(first, read.Lookup<Commit>(first[..8]).Sha);
        Assert.Equal(2, read.Diff.Compare<TreeChanges>(read.Head.Tip.Parents.Single().Tree, read.Head.Tip.Tree).Count());
        Assert.Equal(2, read.Blame("a.txt").Count());
        Assert.False(Directory.Exists(path));
    }

    [SqlStorageFact]
    public void Branches_And_Tags_Can_Be_Changed_And_Removed()
    {
        var path = NewRepository();
        using (var repo = GitStorage.Open(path))
        {
            Commit(repo, "main", "uno", ("a", "1"));
            repo.CreateBranch("feature/x", repo.Head.Tip);
            repo.Tags.Add("v1", repo.Head.Tip, Author, "versione");
        }
        using (var repo = GitStorage.Open(path))
        {
            Assert.Equal(["feature/x", "main"], repo.Branches.Select(b => b.FriendlyName).Order());
            Assert.Equal("versione", repo.Tags["v1"].Annotation.Message.Trim());
            repo.Branches.Remove("feature/x");
            repo.Refs.UpdateTarget("HEAD", "refs/heads/altro");
        }
        using var read = GitStorage.Open(path);
        Assert.Equal(["main"], read.Branches.Where(b => b.Tip != null && !b.IsCurrentRepositoryHead).Select(b => b.FriendlyName));
        Assert.Equal("refs/heads/altro", read.Refs.Head.TargetIdentifier);
    }

    [SqlStorageFact]
    public void Two_Writers_Cannot_Overwrite_Each_Other()
    {
        var path = NewRepository();
        using (var repo = GitStorage.Open(path)) Commit(repo, "main", "uno", ("a", "1"));
        var store = GitStorage.Sql!.Store(GitStorage.NameOf(path)!);
        var tip = store.ReadRefs()["refs/heads/main"].Id;
        var other = GitStorage.Open(path);
        Commit(other, "main", "due", ("a", "2"));
        store.Save([], [new RefChange("refs/heads/main", tip, Oid.Zero)]);
        Assert.Throws<RefConflictException>(other.Dispose);
        Assert.False(store.ReadRefs().ContainsKey("refs/heads/main"));
    }

    [SqlStorageFact]
    public void Each_Repository_Has_Its_Own_Database()
    {
        var path = NewRepository();
        using (var repo = GitStorage.Open(path)) Commit(repo, "main", "uno", ("a", "1"));
        var before = DatabaseOf(path);
        Assert.StartsWith(fixture.Database + "_r", before);

        var renamed = path.Replace(".git", "-nuovo.git");
        GitStorage.Move(path, renamed);
        Assert.False(GitStorage.Exists(path));
        Assert.True(GitStorage.IsValid(renamed));
        using (var repo = GitStorage.Open(renamed)) Assert.Equal("uno", repo.Head.Tip.MessageShort);

        var copy = path.Replace(".git", "-copia");
        GitStorage.Clone(renamed, copy);
        using (var repo = GitStorage.Open(renamed)) Commit(repo, "main", "due", ("a", "2"));
        using (var repo = GitStorage.Open(copy)) Assert.Single(repo.Commits);
        Assert.Equal(1, GitStorage.SyncFork(renamed, copy));
        using (var repo = GitStorage.Open(copy)) Assert.Equal(2, repo.Commits.Count());

        var database = DatabaseOf(renamed);
        GitStorage.Delete(renamed);
        Assert.False(GitStorage.Exists(renamed));
        Assert.Empty(SqlStorageFixture.Query("master", $"SELECT 1 FROM sys.databases WHERE name IN ('{before}', '{database}')"));
        Assert.True(GitStorage.Sql!.TotalBytes() > 0);
    }

    [SqlStorageFact]
    public async Task Tools_Can_Work_On_A_Temporary_Copy()
    {
        var path = NewRepository();
        using (var repo = GitStorage.Open(path)) Commit(repo, "main", "uno", ("a", "1"), ("dir/b", "2"));

        using var work = await GitStorage.CheckoutAsync(path);
        Assert.Equal("2", File.ReadAllText(Path.Combine(work.Path, "dir", "b")));

        string folder;
        using (var exported = await GitStorage.ExportAsync(path))
        {
            folder = exported.Path;
            using (var repo = new Repository(folder)) Commit(repo, "main", "due", ("a", "3"));
            await GitStorage.ImportAsync(folder, path);
        }
        Assert.False(Directory.Exists(folder));
        using var read = GitStorage.Open(path);
        Assert.Equal("due", read.Head.Tip.MessageShort);
        Assert.Equal("3", ((Blob)read.Head.Tip["a"].Target).GetContentText());
    }

    [SqlStorageFact]
    public void Content_Can_Be_Queried_With_Sql()
    {
        var path = NewRepository();
        string sha;
        using (var repo = GitStorage.Open(path))
        {
            Commit(repo, "main", "uno", ("perché.txt", "città\nTODO finire"), ("src/deep/b.cs", "class B {}"));
            sha = Commit(repo, "main", "due", ("altro", "x"));
        }
        var database = DatabaseOf(path);
        List<object?[]> Query(string sql) => SqlStorageFixture.Query(database, sql);

        Assert.Equal(["altro", "perché.txt", "src/deep/b.cs"], Query("SELECT Path FROM dbo.fn_Files('main') ORDER BY Path").Select(r => (string)r[0]!));
        Assert.Equal("città\nTODO finire", Query("SELECT dbo.fn_Text(Sha) FROM dbo.fn_Files('HEAD') WHERE Path LIKE N'perch%'").Single()[0]);
        Assert.Equal("perché.txt", Query("EXEC dbo.usp_SearchCode N'todo', 'main'").Single()[0]);
        Assert.Empty(Query("EXEC dbo.usp_SearchCode N'todo', 'main', '%.cs'"));
        var log = Query("EXEC dbo.usp_Log 'main', 10");
        Assert.Equal(2, log.Count);
        Assert.Contains(log, r => (string)r[0]! == sha && (string)r[1]! == "Niccolò" && (string)r[4]! == "due");
        Assert.Equal(2, Query("EXEC dbo.usp_Contributors").Single()[2]);
        Assert.Equal(["commit", "tree", "blob"], Query("EXEC dbo.usp_Statistics").Select(r => (string)r[0]!));
        Assert.Equal(2, Query("SELECT * FROM dbo.vw_Refs").Count);
        SqlStorageFixture.Execute(database, "EXEC dbo.usp_Maintenance");
    }

    [SqlStorageFact]
    public void Every_Line_Has_Its_History()
    {
        var path = NewRepository();
        string first, second, third, fourth;
        var store = GitStorage.Sql!.Store(GitStorage.NameOf(path)!);
        int Update() => new LineIndexer(store, new SqlLineStore(store)).Update();
        List<object?[]> Query(string sql) => SqlStorageFixture.Query(DatabaseOf(path), sql);

        using (var repo = GitStorage.Open(path))
        {
            first = Commit(repo, "main", "uno", ("src/a.cs", "uno\ndue\ntré\n"), ("b.txt", "resta\n"));
            second = Commit(repo, "main", "due", ("src/a.cs", "uno\nDUE nuovo\ntré\nquattro\n"));
        }
        Assert.Equal(2, Update());
        Assert.Equal(0, Update());
        var blame = Query("SELECT LineNumber, Text, WrittenIn, AuthorName FROM vw_Blame WHERE Path = 'src/a.cs' ORDER BY LineNumber");
        Assert.Equal(["uno", "DUE nuovo", "tré", "quattro"], blame.Select(r => (string)r[1]!));
        Assert.Equal([first, second, first, second], blame.Select(r => (string)r[2]!));
        Assert.Equal("Niccolò", blame[0][3]);

        var rows = Query("SELECT Text, CommitSha, CancelCommitSha FROM vw_CodeLines WHERE Path = 'src/a.cs' ORDER BY Id");
        Assert.Equal([("uno", first, null), ("due", first, second), ("tré", first, null), ("DUE nuovo", second, null), ("quattro", second, null)],
            rows.Select(r => ((string)r[0]!, (string)r[1]!, r[2] as string)));
        Assert.Equal(["+DUE nuovo", "-due", "+quattro"], Query($"EXEC usp_CommitLines '{second}'").Select(r => $"{r[1]}{r[2]}").Order(StringComparer.Ordinal).OrderBy(t => t.EndsWith("quattro")));

        var deleted = Query("EXEC usp_FindLines N'due', '%.cs', 1").Single();
        Assert.Equal(("due", first, second), ((string)deleted[2]!, (string)deleted[5]!, (string)deleted[8]!));
        Assert.Equal(2, Query("EXEC usp_FindLines N'due', '%.cs', 0").Single()[1]);
        Assert.Equal(["uno", "due", "tré"], Query($"SELECT Text FROM fn_FileAt('src/a.cs', '{first}') ORDER BY LineNumber").Select(r => (string)r[0]!));

        // A renamed file keeps its authors, and its lines do not count as deleted
        using (var repo = GitStorage.Open(path))
        {
            var tree = TreeDefinition.From(repo.Head.Tip.Tree);
            tree.Add("src/nuova/a.cs", repo.Head.Tip["src/a.cs"]).Remove("src/a.cs");
            var commit = repo.ObjectDatabase.CreateCommit(Author, Author, "sposta", repo.ObjectDatabase.CreateTree(tree), [repo.Head.Tip], false);
            repo.Refs.UpdateTarget(repo.Refs["refs/heads/main"], commit.Id);
            third = commit.Sha;
        }
        Assert.Equal(1, Update());
        Assert.Empty(Query("SELECT 1 FROM vw_Blame WHERE Path = 'src/a.cs'"));
        Assert.Equal([first, second, first, second], Query("SELECT WrittenIn FROM vw_Blame WHERE Path = 'src/nuova/a.cs' ORDER BY LineNumber").Select(r => (string)r[0]!));
        Assert.Single(Query("EXEC usp_FindLines N'due', '%', 1"));

        // Rewriting the branch rewinds the index
        using (var repo = GitStorage.Open(path))
        {
            repo.Refs.UpdateTarget(repo.Refs["refs/heads/main"], new ObjectId(first));
            fourth = Commit(repo, "main", "altro", ("src/a.cs", "zero\nuno\ndue\ntré\n"));
        }
        Assert.Equal(1, Update());
        Assert.Equal([fourth, first, first, first], Query("SELECT WrittenIn FROM vw_Blame WHERE Path = 'src/a.cs' ORDER BY LineNumber").Select(r => (string)r[0]!));
        Assert.Empty(Query($"SELECT 1 FROM CodeCommits WHERE Sha = dbo.fn_Sha('{third}')"));
        Assert.Equal(5L, Query("EXEC usp_CodeOwners").Single()[2]);
        Assert.Equal(2, Query("EXEC usp_HotSpots").Count);
    }

    [SqlStorageFact]
    public async Task Large_Files_Are_Checked_And_Streamed()
    {
        var store = GitStorage.Sql!.Store(GitStorage.NameOf(NewRepository())!);
        var content = new byte[300_000];
        Random.Shared.NextBytes(content);
        var oid = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));
        Assert.Null(await store.SaveLfsAsync(new string('0', 64), new MemoryStream(content), default));
        Assert.Equal(content.Length, await store.SaveLfsAsync(oid, new MemoryStream(content), default));
        Assert.Equal(content.Length, await store.SaveLfsAsync(oid, new MemoryStream(content), default));
        await using var stream = await store.OpenLfsAsync(oid, default);
        var read = new MemoryStream();
        await stream!.CopyToAsync(read);
        Assert.Equal(content, read.ToArray());
        Assert.Null(await store.OpenLfsAsync(new string('1', 64), default));
    }
}
