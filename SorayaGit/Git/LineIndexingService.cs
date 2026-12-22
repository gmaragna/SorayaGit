using System.Threading.Channels;

namespace SorayaGit.Git;

/// <summary>Updates the line index in the background, so that a push never has to wait for it.</summary>
public sealed class LineIndexingService(IConfiguration configuration, ILogger<LineIndexingService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (GitStorage.Sql is not { } repositories || !configuration.GetValue("Git:LineIndex", true)) return;

        var queue = Channel.CreateUnbounded<string>();
        void Enqueue(string database) => queue.Writer.TryWrite(database);
        repositories.Changed += Enqueue;
        try
        {
            // Whatever changed while the application was stopped
            foreach (var database in repositories.Databases) Enqueue(database);

            while (await queue.Reader.WaitToReadAsync(stoppingToken))
            {
                var databases = new HashSet<string>();
                while (queue.Reader.TryRead(out var database)) databases.Add(database);
                foreach (var database in databases) await Task.Run(() => Update(repositories, database, stoppingToken), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            repositories.Changed -= Enqueue;
        }
    }

    private void Update(SqlRepositories repositories, string database, CancellationToken stoppingToken)
    {
        try
        {
            if (repositories.StoreOfDatabase(database) is not { } store) return;
            var commits = new LineIndexer(store, new SqlLineStore(store)).Update(stoppingToken);
            if (commits > 0) logger.LogInformation("Line index of {Database}: {Count} commit(s) added", database, commits);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // The repository works all the same; the next push or restart tries again from where it stopped
            logger.LogWarning(ex, "Line index of {Database} not updated", database);
        }
    }
}
