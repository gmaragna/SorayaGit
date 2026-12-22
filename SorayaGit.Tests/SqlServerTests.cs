using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SorayaGit.Data;
using SorayaGit.Models;

namespace SorayaGit.Tests;

/// <summary>Runs only when TEST_SQLSERVER holds a connection string without a database name.</summary>
public sealed class SqlServerFactAttribute : FactAttribute
{
    public static string? Server => Environment.GetEnvironmentVariable("TEST_SQLSERVER");

    public SqlServerFactAttribute()
    {
        if (string.IsNullOrEmpty(Server)) Skip = "TEST_SQLSERVER is not set";
    }
}

public class SqlServerTests : IDisposable
{
    private readonly DbContextOptions<AppDbContext>? _options;

    public SqlServerTests()
    {
        if (string.IsNullOrEmpty(SqlServerFactAttribute.Server)) return;
        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer($"{SqlServerFactAttribute.Server};Database=SorayaGitTest_{Guid.NewGuid():N}", sql => sql.EnableRetryOnFailure())
            .Options;
        using var db = NewContext();
        SqlServerSchema.EnsureUpToDate(db, _ => { });
    }

    public void Dispose()
    {
        if (_options == null) return;
        using var db = NewContext();
        db.Database.EnsureDeleted();
    }

    private AppDbContext NewContext() => new(_options!);

    private sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    [SqlServerFact]
    public void Every_Table_Can_Be_Queried()
    {
        using var db = NewContext();
        var read = typeof(SqlServerTests).GetMethod(nameof(ReadOne), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        foreach (var type in db.Model.GetEntityTypes().Where(t => !t.IsOwned()))
            read.MakeGenericMethod(type.ClrType).Invoke(null, [db]);
    }

    private static void ReadOne<T>(AppDbContext db) where T : class => db.Set<T>().Take(1).ToList();

    [SqlServerFact]
    public void Second_Run_Changes_Nothing()
    {
        var messages = new List<string>();
        using var db = NewContext();
        SqlServerSchema.EnsureUpToDate(db, messages.Add);
        Assert.Empty(messages);
    }

    [SqlServerFact]
    public void Missing_Tables_Columns_And_Indexes_Are_Added_To_Existing_Data()
    {
        using (var db = NewContext())
        {
            db.Repositories.Add(new Repository { Name = "demo", Owner = "tester" });
            db.SystemSettings.Add(new SystemSettings());
            db.SaveChanges();
            db.Database.ExecuteSqlRaw("ALTER TABLE Repositories DROP COLUMN Topics");
            db.Database.ExecuteSqlRaw("ALTER TABLE SystemSettings DROP COLUMN HttpsPort");
            db.Database.ExecuteSqlRaw("DROP TABLE SavedReplies");
            db.Database.ExecuteSqlRaw("DROP INDEX IX_Repositories_Name ON Repositories");
        }

        using (var db = NewContext()) SqlServerSchema.EnsureUpToDate(db, _ => { });

        using var check = NewContext();
        Assert.Empty(check.Repositories.Single().Topics);
        Assert.Equal(new SystemSettings().HttpsPort, check.SystemSettings.Single().HttpsPort);
        Assert.Empty(check.SavedReplies.ToList());
        check.Repositories.Add(new Repository { Name = "demo", Owner = "other" });
        Assert.Throws<DbUpdateException>(() => check.SaveChanges());
    }

    [SqlServerFact]
    public void Paths_Are_Case_Sensitive_And_May_Be_Long()
    {
        var longPath = string.Join('/', Enumerable.Repeat("folder", 90)) + "/file.cs";
        using var db = NewContext();
        foreach (var path in new[] { "README.md", "readme.md", longPath })
            db.CodeSearchIndices.Add(new CodeSearchIndex { RepoName = "demo", FilePath = path });
        db.SaveChanges();
        Assert.Equal(1, db.CodeSearchIndices.Count(i => i.FilePath == "readme.md"));
    }

    [SqlServerFact]
    public void Time_Entries_Longer_Than_A_Day_Are_Kept()
    {
        using (var db = NewContext())
        {
            db.TimeEntries.Add(new TimeEntry { RepoName = "demo", Username = "tester", Duration = TimeSpan.FromHours(30) });
            db.SaveChanges();
        }
        using var check = NewContext();
        Assert.Equal(TimeSpan.FromHours(30), check.TimeEntries.Single().Duration);
    }

    [SqlServerFact]
    public async Task Code_Search_Finds_Substrings_Case_Insensitively()
    {
        using (var db = NewContext())
        {
            db.Repositories.Add(new Repository { Name = "demo", Owner = "tester", IsPrivate = false, DefaultBranch = "main" });
            db.CodeSearchIndices.Add(new CodeSearchIndex { RepoName = "demo", FilePath = "a.cs", Content = "var UniqueNeedle = 1;" });
            db.SaveChanges();
        }
        var service = new CodeSearchService(new Factory(_options!), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            NSubstitute.Substitute.For<IAdminService>(), NullLogger<CodeSearchService>.Instance);
        Assert.Equal("a.cs", Assert.Single(await service.SearchAsync("uniqueneedle", fileExtension: "cs")).FilePath);
    }
}
