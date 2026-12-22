using System.Diagnostics;
using System.Text;
using LibGit2Sharp;
using SorayaGit.Data;

namespace SorayaGit.Services;

/// <summary>
/// Minimal Git "Smart HTTP" server using the stock `git http-backend` CGI.
///
/// Why this approach?
/// - It supports clone/fetch/push exactly like GitHub (Smart HTTP protocol).
/// - It avoids re-implementing Git's protocol in C#.
/// - It works great on NAS boxes as long as `git` is installed.
///
/// Mount point:
///   /git/{repo}.git/...
///
/// Notes:
/// - This middleware is intentionally scoped to /git.
/// - Repo storage is configured with Git:ProjectRoot in appsettings.
/// - For security, you should enable auth on /git (Basic, or reverse-proxy auth).
/// </summary>
public sealed class GitHttpBackendMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<GitHttpBackendMiddleware> _logger;

    public GitHttpBackendMiddleware(RequestDelegate next, ILogger<GitHttpBackendMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context, IConfiguration config, IRepositoryService repoService, IIssueAutoCloseService issueAutoCloseService, IWorkflowService workflowService, IAGitFlowService agitFlowService, IRepositoryTrafficService trafficService, ISecretScanService secretScanService, IBranchProtectionService branchProtectionService, IAdminService adminService)
    {
        // Only handle /git/* paths; let everything else pass through.
        if (!context.Request.Path.StartsWithSegments("/git", out var remaining))
        {
            await _next(context);
            return;
        }

        // Example:
        //   Request.Path: /git/MyRepo.git/info/refs
        //   remaining:    /MyRepo.git/info/refs
        // Resolve the repo root the same way the UI does (Home.razor, AttachmentService):
        // admin-configured SystemSettings.ProjectRoot wins over appsettings. Otherwise repos
        // created through the UI live somewhere http-backend never looks and pushes 404.
        var systemSettings = await adminService.GetSystemSettingsAsync();
        var projectRoot = !string.IsNullOrEmpty(systemSettings.ProjectRoot)
            ? systemSettings.ProjectRoot
            : config["Git:ProjectRoot"] ?? "/repos";
        var pathInfo = remaining.Value ?? "/";
        if (string.IsNullOrWhiteSpace(pathInfo))
            pathInfo = "/";

        // Basic hardening: reject path traversal.
        if (pathInfo.Contains("..", StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Invalid path.");
            return;
        }

        // Some repos are stored on disk as "{name}.git", others as plain "{name}".
        // Clone URLs always say "{name}.git"; if that directory is missing but the
        // suffix-less one exists, rewrite PATH_INFO so http-backend finds it.
        var urlRepoSegment = pathInfo.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (urlRepoSegment != null && urlRepoSegment.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            var bareName = urlRepoSegment[..^4];
            if (GitStorage.Sql != null || (!Directory.Exists(Path.Combine(projectRoot, urlRepoSegment)) &&
                Directory.Exists(Path.Combine(projectRoot, bareName))))
            {
                pathInfo = "/" + bareName + pathInfo[(urlRepoSegment.Length + 1)..];
            }
        }

        // Block push to archived repos
        var reqService = context.Request.Query["service"].FirstOrDefault() ?? "";
        if (pathInfo.Contains("git-receive-pack") || reqService == "git-receive-pack")
        {
            var segments = pathInfo.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 1)
            {
                // DB stores repo names without the .git suffix
                var lookupName = segments[0].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
                    ? segments[0][..^4]
                    : segments[0];
                var repoMeta = await repoService.GetRepositoryAsync(lookupName);
                if (repoMeta?.IsArchived == true)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsync("Repository is archived and read-only.");
                    return;
                }
            }
        }

        // git http-backend needs CGI env vars.
        // Docs: https://git-scm.com/docs/git-http-backend
        var env = new Dictionary<string, string?>
        {
            ["GIT_PROJECT_ROOT"] = projectRoot,
            ["GIT_HTTP_EXPORT_ALL"] = "1",

            ["REQUEST_METHOD"] = context.Request.Method,
            ["PATH_INFO"] = pathInfo,
            ["QUERY_STRING"] = context.Request.QueryString.HasValue ? context.Request.QueryString.Value!.TrimStart('?') : "",
            ["CONTENT_TYPE"] = context.Request.ContentType ?? "",
            // http-backend refuses receive-pack when REMOTE_USER is empty. With
            // Git:RequireAuth=false (dev), no auth middleware runs, so pushes would be
            // impossible; treat the caller as "anonymous" — the operator opted out of auth.
            ["REMOTE_USER"] = context.User?.Identity?.IsAuthenticated == true
                ? context.User.Identity!.Name
                : (config.GetValue("Git:RequireAuth", true) ? "" : "anonymous"),
            // Optional, but helpful:
            ["REMOTE_ADDR"] = context.Connection.RemoteIpAddress?.ToString() ?? ""
        };

        if (context.Request.ContentLength.HasValue)
            env["CONTENT_LENGTH"] = context.Request.ContentLength.Value.ToString();

        // Start git http-backend
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            Arguments = "http-backend",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };

        foreach (var kv in env)
        {
            if (!string.IsNullOrEmpty(kv.Value))
                psi.Environment[kv.Key] = kv.Value!;
            else
                psi.Environment[kv.Key] = "";
        }

        // Forward HTTP_* headers (Authorization is usually handled by ASP.NET auth, but safe to forward others).
        foreach (var header in context.Request.Headers)
        {
            var key = header.Key;
            if (key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;

            var envKey = "HTTP_" + key.ToUpperInvariant().Replace('-', '_');
            // Some headers can appear multiple times; join with comma per CGI convention.
            psi.Environment[envKey] = string.Join(",", header.Value.ToArray());
        }

        // Track git operation type for Prometheus metrics + traffic recording
        var service = context.Request.Query["service"].FirstOrDefault() ?? "";
        if (service == "git-upload-pack" || pathInfo.EndsWith("/git-upload-pack"))
        {
            // upload-pack = fetch/clone; distinguish by checking if repo has refs
            var repoDir = Path.Combine(projectRoot, pathInfo.Split('/')[1]);
            var isClone = GitStorage.Sql == null && (!Directory.Exists(Path.Combine(repoDir, "refs", "heads")) ||
                          !Directory.EnumerateFiles(Path.Combine(repoDir, "refs", "heads")).Any());
            var opType = isClone ? "clone" : "fetch";
            GitOperationCounters.Increment(opType);

            // Record traffic
            var trafficRepoName = pathInfo.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (trafficRepoName.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                trafficRepoName = trafficRepoName[..^4];
            var clientIp = context.Connection.RemoteIpAddress?.ToString();
            _ = trafficService.RecordEventAsync(trafficRepoName, opType, ipAddress: clientIp);
        }
        else if (service == "git-receive-pack" || pathInfo.EndsWith("/git-receive-pack"))
        {
            GitOperationCounters.Increment("push");
            try
            {
                var segments = pathInfo.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length >= 1)
                {
                    var repoName = segments[0];
                    var repoDir = Path.Combine(projectRoot, repoName);
                    if (!repoDir.EndsWith(".git") && !GitStorage.Exists(repoDir))
                        repoDir += ".git";
                    if (GitStorage.Exists(repoDir))
                    {
                        branchProtectionService.InstallPreReceiveHook(repoDir, repoName);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to auto-install pre-receive hook during HTTP push.");
            }
        }

        int exitCode;
        if (GitStorage.Sql != null)
        {
            var parts = pathInfo.Split('/', 3, StringSplitOptions.RemoveEmptyEntries);
            var user = env["REMOTE_USER"] ?? "";
            if (parts.Length < 2) { await _next(context); return; }
            if (user.Length == 0 && (service == "git-receive-pack" || pathInfo.EndsWith("/git-receive-pack")))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            exitCode = await SorayaGit.Git.GitTransport.ServeHttpAsync(context, Path.Combine(projectRoot, parts[0]), string.Join('/', parts[1..]), user, _logger) ? 0 : 1;
        }
        else if (await RunHttpBackendAsync(context, psi) is { } code) exitCode = code;
        else return;

        // After a successful push, scan new commits for issue auto-close keywords and trigger workflows
        _logger.LogInformation("Git operation completed: method={Method} path={Path} service={Service} exitCode={ExitCode}",
            context.Request.Method, pathInfo, service, exitCode);

        if (exitCode == 0 &&
            (service == "git-receive-pack" || pathInfo.EndsWith("/git-receive-pack")) &&
            context.Request.Method == "POST")
        {
            var segments = pathInfo.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 1)
            {
                var repoDir = Path.Combine(projectRoot, segments[0]);
                // Use the directory name as the repo name — this must match the DB name.
                // Some repos are stored as "MyRepo.git", others as "MyRepo".
                var repoName = segments[0];
                var remoteUser = context.User?.Identity?.Name ?? "system";
                var branch = "main";
                var sha = "HEAD";
                var commitMsg = "Push";

                // Open repo once for both issue auto-close and workflow trigger
                if (GitStorage.IsValid(repoDir))
                {
                    try
                    {
                        using (var repo = GitStorage.Open(repoDir))
                        {
                            // First push to an empty repo: bare init points HEAD at
                            // master, but the pushed branch is usually main. Re-target
                            // HEAD so clones check out the branch that actually exists.
                            if (repo.Head?.Tip == null)
                            {
                                var firstBranch = repo.Branches.FirstOrDefault(b => !b.IsRemote && b.Tip != null);
                                if (firstBranch != null)
                                    repo.Refs.UpdateTarget("HEAD", firstBranch.CanonicalName);
                            }

                            var defaultBranch = repo.Branches["main"] ?? repo.Branches["master"] ?? repo.Head;
                            if (defaultBranch?.Tip != null)
                            {
                                branch = defaultBranch.FriendlyName;
                                sha = defaultBranch.Tip.Sha;
                                commitMsg = defaultBranch.Tip.MessageShort;

                                var filter = new CommitFilter
                                {
                                    IncludeReachableFrom = defaultBranch.Tip,
                                    SortBy = CommitSortStrategies.Time
                                };
                                foreach (var commit in repo.Commits.QueryBy(filter).Take(20))
                                {
                                    await issueAutoCloseService.ProcessCommitMessage(repoName, commit.Message, commit.Sha, remoteUser);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to process issue auto-close after push.");
                    }

                    // Trigger workflows that listen for push events
                    try
                    {
                        _logger.LogInformation("Triggering push workflows for {RepoName} branch={Branch}", repoName, branch);
                        await workflowService.TriggerPushWorkflowsAsync(repoName, repoDir, branch, sha, commitMsg, remoteUser);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to trigger push workflows.");
                    }

                    // Secret scanning: scan pushed commits for leaked credentials
                    try
                    {
                        if (GitStorage.IsValid(repoDir))
                        {
                            await secretScanService.ScanPushAsync(repoName, repoDir, sha);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to run secret scan after push.");
                    }

                    // AGit Flow: detect pushes to refs/for/* and create PRs
                    try
                    {
                        if (GitStorage.IsValid(repoDir))
                        {
                            using var agitRepo = GitStorage.Open(repoDir);
                            foreach (var reference in agitRepo.Refs.Where(r => r.CanonicalName.StartsWith("refs/for/")))
                            {
                                var prNumber = await agitFlowService.ProcessAGitPushAsync(repoDir, repoName, reference.CanonicalName, remoteUser);
                                if (prNumber.HasValue)
                                    _logger.LogInformation("AGit: created/updated PR #{Number} for {Ref}", prNumber.Value, reference.CanonicalName);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to process AGit flow.");
                    }
                }
            }
        }
    }

    private async Task<int?> RunHttpBackendAsync(HttpContext context, ProcessStartInfo psi)
    {
        using var process = Process.Start(psi);
        if (process is null)
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsync("Failed to start git backend.");
            return null;
        }

        // Pipe request body -> git stdin (for push / RPC calls)
        if (context.Request.Body != Stream.Null)
        {
            try
            {
                await context.Request.Body.CopyToAsync(process.StandardInput.BaseStream, context.RequestAborted);
            }
            catch (OperationCanceledException) { /* request aborted */ }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to copy request body to git http-backend stdin.");
            }
        }
        try { process.StandardInput.Close(); } catch { }

        // git http-backend writes CGI headers then body on stdout.
        // We must parse headers safely.
        context.Response.Headers.Clear();
        context.Response.ContentType = null;

        // Read headers line-by-line until blank line.
        var headerBytes = new List<byte>();
        var stdout = process.StandardOutput.BaseStream;

        // Read until \r\n\r\n (CRLF CRLF) OR \n\n (some environments)
        byte[] buffer = new byte[1];
        int matched = 0;
        byte[] pattern1 = Encoding.ASCII.GetBytes("\r\n\r\n");
        byte[] pattern2 = Encoding.ASCII.GetBytes("\n\n");

        while (true)
        {
            int read = await stdout.ReadAsync(buffer, 0, 1, context.RequestAborted);
            if (read <= 0) break;

            headerBytes.Add(buffer[0]);

            // match \r\n\r\n
            if (buffer[0] == pattern1[matched])
            {
                matched++;
                if (matched == pattern1.Length) break;
            }
            else
            {
                matched = buffer[0] == pattern1[0] ? 1 : 0;
            }

            // also handle \n\n
            if (headerBytes.Count >= pattern2.Length &&
                headerBytes[^2] == pattern2[0] &&
                headerBytes[^1] == pattern2[1])
            {
                break;
            }

            // Hard cap to prevent runaway if backend misbehaves
            if (headerBytes.Count > 64 * 1024)
                break;
        }

        var headerText = Encoding.UTF8.GetString(headerBytes.ToArray());
        var headerLines = headerText
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);

        int statusCode = 200;

        foreach (var line in headerLines)
        {
            var idx = line.IndexOf(':');
            if (idx <= 0) continue;

            var name = line.Substring(0, idx).Trim();
            var value = line.Substring(idx + 1).Trim();

            if (name.Equals("Status", StringComparison.OrdinalIgnoreCase))
            {
                // e.g. "Status: 200 OK"
                var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0 && int.TryParse(parts[0], out var sc))
                    statusCode = sc;
                continue;
            }

            // Avoid overriding server-controlled headers.
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                continue;

            context.Response.Headers[name] = value;
        }

        context.Response.StatusCode = statusCode;

        // Copy remaining stdout (body) to response.
        try
        {
            await stdout.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to stream git http-backend output to response.");
        }

        // Log stderr if non-empty (useful for debugging on NAS)
        var stderr = await process.StandardError.ReadToEndAsync();
        if (!string.IsNullOrWhiteSpace(stderr))
            _logger.LogWarning("git http-backend stderr: {stderr}", stderr);

        try { await process.WaitForExitAsync(context.RequestAborted); } catch { }
        return process.ExitCode;
    }
}

public static class GitHttpBackendExtensions
{
    public static IApplicationBuilder UseGitHttpBackend(this IApplicationBuilder app)
        => app.UseMiddleware<GitHttpBackendMiddleware>();
}
