using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SorayaGit.Data;
using SorayaGit.Models;
using SorayaGit.Services;

namespace SorayaGit.Controllers;

/// <summary>
/// Prometheus-compatible /metrics endpoint for monitoring.
/// Returns text/plain in Prometheus exposition format.
/// </summary>
[ApiController]
public class MetricsController : ControllerBase
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IConfiguration _config;

    public MetricsController(IDbContextFactory<AppDbContext> dbFactory, IConfiguration config)
    {
        _dbFactory = dbFactory;
        _config = config;
    }

    [HttpGet("/metrics")]
    public async Task<IActionResult> GetMetrics()
    {
        using var db = _dbFactory.CreateDbContext();

        var usersTotal = await db.Users.CountAsync();
        var reposTotal = await db.Repositories.CountAsync();
        var issuesOpen = await db.Issues.CountAsync(i => i.State == IssueState.Open);
        var issuesClosed = await db.Issues.CountAsync(i => i.State == IssueState.Closed);
        var prsOpen = await db.PullRequests.CountAsync(p => p.State == PullRequestState.Open);
        var prsClosed = await db.PullRequests.CountAsync(p => p.State == PullRequestState.Closed);
        var prsMerged = await db.PullRequests.CountAsync(p => p.State == PullRequestState.Merged);
        var webhookSuccess = await db.WebhookDeliveries.CountAsync(w => w.Success);
        var webhookFailed = await db.WebhookDeliveries.CountAsync(w => !w.Success);

        // Calculate storage bytes
        var projectRoot = _config["Git:ProjectRoot"] ?? "/repos";
        long storageBytes = GitStorage.Sql?.TotalBytes() ?? 0;
        if (Directory.Exists(projectRoot))
        {
            try
            {
                storageBytes += new DirectoryInfo(projectRoot)
                    .EnumerateFiles("*", SearchOption.AllDirectories)
                    .Sum(f => f.Length);
            }
            catch { /* permission errors on some dirs */ }
        }

        // Git operation counters from middleware
        var gitFetch = GitOperationCounters.Get("fetch");
        var gitPush = GitOperationCounters.Get("push");
        var gitClone = GitOperationCounters.Get("clone");

        var lines = new List<string>
        {
            "# HELP sorayagit_users_total Total number of users.",
            "# TYPE sorayagit_users_total gauge",
            $"sorayagit_users_total {usersTotal}",
            "",
            "# HELP sorayagit_repositories_total Total number of repositories.",
            "# TYPE sorayagit_repositories_total gauge",
            $"sorayagit_repositories_total {reposTotal}",
            "",
            "# HELP sorayagit_issues_total Total issues by state.",
            "# TYPE sorayagit_issues_total gauge",
            $"sorayagit_issues_total{{state=\"open\"}} {issuesOpen}",
            $"sorayagit_issues_total{{state=\"closed\"}} {issuesClosed}",
            "",
            "# HELP sorayagit_pull_requests_total Total pull requests by state.",
            "# TYPE sorayagit_pull_requests_total gauge",
            $"sorayagit_pull_requests_total{{state=\"open\"}} {prsOpen}",
            $"sorayagit_pull_requests_total{{state=\"closed\"}} {prsClosed}",
            $"sorayagit_pull_requests_total{{state=\"merged\"}} {prsMerged}",
            "",
            "# HELP sorayagit_storage_bytes Total storage used by repositories in bytes.",
            "# TYPE sorayagit_storage_bytes gauge",
            $"sorayagit_storage_bytes {storageBytes}",
            "",
            "# HELP sorayagit_webhook_deliveries_total Total webhook deliveries by status.",
            "# TYPE sorayagit_webhook_deliveries_total counter",
            $"sorayagit_webhook_deliveries_total{{status=\"success\"}} {webhookSuccess}",
            $"sorayagit_webhook_deliveries_total{{status=\"failed\"}} {webhookFailed}",
            "",
            "# HELP sorayagit_git_operations_total Total git operations by type.",
            "# TYPE sorayagit_git_operations_total counter",
            $"sorayagit_git_operations_total{{type=\"fetch\"}} {gitFetch}",
            $"sorayagit_git_operations_total{{type=\"push\"}} {gitPush}",
            $"sorayagit_git_operations_total{{type=\"clone\"}} {gitClone}",
            ""
        };

        return Content(string.Join("\n", lines), "text/plain; version=0.0.4; charset=utf-8");
    }
}
