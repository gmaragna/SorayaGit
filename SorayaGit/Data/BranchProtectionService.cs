using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using SorayaGit.Models;

namespace SorayaGit.Data;

public interface IBranchProtectionService
{
    Task<List<BranchProtectionRule>> GetRulesAsync(string repoName);
    Task<BranchProtectionRule> AddRuleAsync(string repoName, BranchProtectionRule rule);
    Task<BranchProtectionRule?> UpdateRuleAsync(string repoName, BranchProtectionRule updatedRule);
    Task<bool> DeleteRuleAsync(string repoName, int ruleId);
    Task<BranchProtectionRule?> GetMatchingRuleAsync(string repoName, string branchName);
    Task<bool> IsBranchProtectedAsync(string repoName, string branchName);
    void InstallPreReceiveHook(string repoPath, string repoName);
}

public class BranchProtectionService : IBranchProtectionService
{
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<BranchProtectionService> _logger;
    private readonly IConfiguration _config;
    private readonly IServer? _server;

    public BranchProtectionService(IDbContextFactory<AppDbContext> dbFactory, ILogger<BranchProtectionService> logger, IConfiguration config, IServer? server = null)
    {
        _dbFactory = dbFactory;
        _logger = logger;
        _config = config;
        _server = server;
    }

    /// <summary>The hook curls back into this app from inside the same host, so it
    /// needs the port Kestrel is actually bound to — hardcoding 8080 silently broke
    /// enforcement on any other binding (e.g. dev on 5146).</summary>
    private string ResolveAppUrl()
    {
        try
        {
            var addresses = _server?.Features.Get<IServerAddressesFeature>()?.Addresses;
            var first = addresses?.FirstOrDefault(a => a.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                        ?? addresses?.FirstOrDefault();
            if (!string.IsNullOrEmpty(first))
            {
                var uri = new Uri(first
                    .Replace("0.0.0.0", "127.0.0.1")
                    .Replace("[::]", "127.0.0.1")
                    .Replace("*", "127.0.0.1")
                    .Replace("+", "127.0.0.1"));
                return $"http://127.0.0.1:{uri.Port}";
            }
        }
        catch { /* fall through to default */ }
        return "http://localhost:8080";
    }

    public async Task<List<BranchProtectionRule>> GetRulesAsync(string repoName)
    {
        using var db = _dbFactory.CreateDbContext();
        return await db.BranchProtectionRules.Where(r => r.RepoName == repoName).ToListAsync();
    }

    public async Task<BranchProtectionRule> AddRuleAsync(string repoName, BranchProtectionRule rule)
    {
        using var db = _dbFactory.CreateDbContext();

        rule.RepoName = repoName;
        rule.CreatedAt = DateTime.UtcNow;
        rule.UpdatedAt = DateTime.UtcNow;

        db.BranchProtectionRules.Add(rule);
        await db.SaveChangesAsync();

        _logger.LogInformation("Branch protection rule added for pattern '{Pattern}' in {RepoName}", rule.BranchPattern, repoName);

        // Install pre-receive hook for push enforcement
        var projectRoot = _config["Git:ProjectRoot"] ?? "/repos";
        var repoPath = Path.Combine(projectRoot, repoName);
        if (!GitStorage.Exists(repoPath))
            repoPath = repoPath + ".git";
        if (GitStorage.Exists(repoPath))
            InstallPreReceiveHook(repoPath, repoName);

        return rule;
    }

    public async Task<BranchProtectionRule?> UpdateRuleAsync(string repoName, BranchProtectionRule updatedRule)
    {
        using var db = _dbFactory.CreateDbContext();

        var existing = await db.BranchProtectionRules
            .FirstOrDefaultAsync(r => r.Id == updatedRule.Id && r.RepoName == repoName);

        if (existing == null)
            return null;

        existing.BranchPattern = updatedRule.BranchPattern;
        existing.RequirePullRequest = updatedRule.RequirePullRequest;
        existing.RequiredApprovals = updatedRule.RequiredApprovals;
        existing.RequireStatusChecks = updatedRule.RequireStatusChecks;
        existing.RequiredStatusChecks = updatedRule.RequiredStatusChecks;
        existing.PreventForcePush = updatedRule.PreventForcePush;
        existing.PreventDeletion = updatedRule.PreventDeletion;
        existing.RequireLinearHistory = updatedRule.RequireLinearHistory;
        existing.RestrictPushes = updatedRule.RestrictPushes;
        existing.AllowedPushUsers = updatedRule.AllowedPushUsers;
        existing.RequireCodeOwnersApproval = updatedRule.RequireCodeOwnersApproval;
        existing.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync();

        _logger.LogInformation("Branch protection rule {RuleId} updated in {RepoName}", updatedRule.Id, repoName);
        return existing;
    }

    public async Task<bool> DeleteRuleAsync(string repoName, int ruleId)
    {
        using var db = _dbFactory.CreateDbContext();

        var rule = await db.BranchProtectionRules
            .FirstOrDefaultAsync(r => r.Id == ruleId && r.RepoName == repoName);

        if (rule == null)
            return false;

        db.BranchProtectionRules.Remove(rule);
        await db.SaveChangesAsync();

        _logger.LogInformation("Branch protection rule {RuleId} deleted from {RepoName}", ruleId, repoName);
        return true;
    }

    public async Task<BranchProtectionRule?> GetMatchingRuleAsync(string repoName, string branchName)
    {
        var rules = await GetRulesAsync(repoName);
        return rules.FirstOrDefault(r => BranchMatchesPattern(branchName, r.BranchPattern));
    }

    public async Task<bool> IsBranchProtectedAsync(string repoName, string branchName)
    {
        var rule = await GetMatchingRuleAsync(repoName, branchName);
        return rule != null;
    }

    public void InstallPreReceiveHook(string repoPath, string repoName)
    {
        if (GitStorage.Sql != null) return; // pushes are checked in GitTransport

        try
        {
            var hooksDir = Path.Combine(repoPath, "hooks");
            Directory.CreateDirectory(hooksDir);

            var hookPath = Path.Combine(hooksDir, "pre-receive");
            var hookScript = $@"#!/bin/bash
# Auto-installed by SorayaGit for branch protection enforcement
REPO_NAME=""{repoName}""
APP_URL=""{ResolveAppUrl()}""
PUSH_USER=""${{REMOTE_USER:-unknown}}""

UPDATES=""[""
SEP=""""
while read oldrev newrev refname; do
    # Detect force push (non-fast-forward)
    IS_FORCE=""false""
    if [ ""$oldrev"" != ""0000000000000000000000000000000000000000"" ] && [ ""$newrev"" != ""0000000000000000000000000000000000000000"" ]; then
        if ! git merge-base --is-ancestor ""$oldrev"" ""$newrev"" 2>/dev/null; then
            IS_FORCE=""true""
        fi
    fi
    UPDATES=""$UPDATES$SEP{{\""oldSha\"":\""$oldrev\"",\""newSha\"":\""$newrev\"",\""refName\"":\""$refname\"",\""isForcePush\"":$IS_FORCE}}""
    SEP="",""
done
UPDATES=""$UPDATES]""

PAYLOAD=""{{\""repoName\"":\""$REPO_NAME\"",\""pushUser\"":\""$PUSH_USER\"",\""updates\"":$UPDATES}}""

RESPONSE=$(curl -s -X POST ""$APP_URL/api/v1/hooks/pre-receive"" \
    -H ""Content-Type: application/json"" \
    -d ""$PAYLOAD"" 2>/dev/null)

if [ $? -ne 0 ]; then
    # If the API is unreachable, allow the push (fail open)
    exit 0
fi

ALLOWED=$(echo ""$RESPONSE"" | grep -o '""allowed"":true')
if [ -z ""$ALLOWED"" ]; then
    # Only block when the API explicitly denied. An empty or unexpected response
    # (API down, proxy error page, auth interference) fails open, matching the
    # curl-failure behaviour above.
    DENIED=$(echo ""$RESPONSE"" | grep -o '""allowed"":false')
    if [ -z ""$DENIED"" ]; then
        exit 0
    fi
    MESSAGE=$(echo ""$RESPONSE"" | grep -o '""message"":""[^""]*""' | sed 's/""message"":""//' | sed 's/""$//')
    if [ -z ""$MESSAGE"" ]; then
        MESSAGE=""push rejected by server policy: $RESPONSE""
    fi
    echo ""*** $MESSAGE"" >&2
    exit 1
fi

exit 0
";
            // The literal above inherits the source file's line endings; bash rejects
            // CRLF scripts ("\r: command not found"), so force LF regardless of how
            // this assembly was built.
            File.WriteAllText(hookPath, hookScript.Replace("\r\n", "\n"));

            // Make executable on Unix
            if (!OperatingSystem.IsWindows())
            {
                System.Diagnostics.Process.Start("chmod", $"+x \"{hookPath}\"")?.WaitForExit(5000);
            }

            _logger.LogInformation("Pre-receive hook installed for {RepoName} at {HookPath}", repoName, hookPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to install pre-receive hook for {RepoName}", repoName);
        }
    }

    private static bool BranchMatchesPattern(string branchName, string pattern)
    {
        if (pattern == branchName) return true;
        if (pattern.Contains('*'))
        {
            var regexPattern = "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$";
            return Regex.IsMatch(branchName, regexPattern);
        }
        return false;
    }
}
