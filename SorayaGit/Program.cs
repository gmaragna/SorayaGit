using System.Threading.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SorayaGit.Models;
using SorayaGit.Services;
using SorayaGit.Services.SshServer;
using SorayaGit.Components;
using SorayaGit.Data;
using SorayaGit.Controllers;

// Self-update helper mode: a short-lived container spawned by the Admin > Settings
// "Update" button (see SelfUpdateService). It swaps the app container for the new
// image version and exits instead of starting the web host.
if (Environment.GetEnvironmentVariable("MPG_UPDATE_TARGET") is { Length: > 0 })
    Environment.Exit(await SelfUpdater.RunAsync());

var builder = WebApplication.CreateBuilder(args);

// When hosted by the integration-test harness (WebApplicationFactory), skip the
// inline startup work that needs a relational database / external resources:
// the SQLite-specific migration + schema-patch block and any port-binding hosted
// services. Read from an env var (not config) so it is set before this point
// regardless of how the test host wires its configuration.
bool isTestHost = Environment.GetEnvironmentVariable("MPG_TEST_HOST") == "1";

// Remove request body size limit so large git pushes can succeed
// Also configure HTTPS if enabled in system settings
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = null; // unlimited

    // Try to read TLS settings from the database for HTTPS configuration
    try
    {
        var tlsSettings = TlsBootstrap.ReadTlsSettings(builder.Configuration);
        if (tlsSettings.Enabled)
        {
            var cert = TlsBootstrap.LoadCertificate(tlsSettings);
            if (cert != null)
            {
                options.ListenAnyIP(tlsSettings.HttpsPort, listenOptions =>
                {
                    listenOptions.UseHttps(cert);
                });
                // Keep HTTP on the default port as well
                options.ListenAnyIP(8080);
                Console.WriteLine($"==> HTTPS enabled on port {tlsSettings.HttpsPort} ({tlsSettings.CertSource})");
            }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Warning: Failed to configure HTTPS: {ex.Message}");
    }
});

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddHubOptions(options =>
    {
        options.MaximumReceiveMessageSize = null; // unlimited
    });

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new() { Title = "SorayaGit API", Version = "v1", Description = "REST API for SorayaGit — self-hosted Git server" });
    // Some endpoints intentionally bind both trailing-slash and non-trailing-slash
    // routes (e.g. PEP 503 PyPI "/simple" and "/simple/"). Those collapse to the same
    // OpenAPI path; pick the first so swagger.json generation doesn't throw.
    c.ResolveConflictingActions(apiDescriptions => apiDescriptions.First());
});

// Rate limiting for API endpoints
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Global fixed-window policy for /api endpoints: 100 requests/min per IP
    options.AddPolicy("api", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 100,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    // Stricter policy for auth-related endpoints: 10 requests/min per IP
    options.AddPolicy("auth", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});

// Core infrastructure — supports SQLite (default), SQL Server and PostgreSQL
// Priority: environment variables > database.json > appsettings.json
var dbConfigService = new DatabaseConfigService(builder.Configuration);
var dbConfig = dbConfigService.GetActiveConfig();
var connectionString = dbConfig.ConnectionString;

builder.Services.AddSingleton<IDatabaseConfigService>(dbConfigService);
builder.Services.AddDbContextFactory<AppDbContext>(options =>
{
    if (dbConfig.IsSqlServer)
        options.UseSqlServer(connectionString, sql => sql.EnableRetryOnFailure());
    else if (dbConfig.IsPostgres)
        options.UseNpgsql(connectionString);
    else
        options.UseSqlite(connectionString);
});

// Domain services (registered as interfaces for testability)
builder.Services.AddSingleton<IEmailService, EmailService>();
builder.Services.AddSingleton<INotificationService, NotificationService>();
builder.Services.AddSingleton<IIssueService, IssueService>();
builder.Services.AddSingleton<IPullRequestService, PullRequestService>();
builder.Services.AddSingleton<IRepositoryService, RepositoryService>();
builder.Services.AddSingleton<ICollaboratorService, CollaboratorService>();
builder.Services.AddSingleton<IWikiService, WikiService>();
builder.Services.AddSingleton<IProjectService, ProjectService>();
builder.Services.AddSingleton<IAuthService, AuthService>();
builder.Services.AddSingleton<IWorkflowService, WorkflowService>();
builder.Services.AddSingleton<IWebhookDeliveryService, WebhookDeliveryService>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<IReleaseService, ReleaseService>();
builder.Services.AddSingleton<IActivityService, ActivityService>();
builder.Services.AddSingleton<WorkflowYamlParser>();
builder.Services.AddHostedService<SorayaGit.Git.LineIndexingService>();
builder.Services.AddHostedService<WorkflowRunnerService>();
builder.Services.AddSingleton<ISecurityService, SecurityService>();
builder.Services.AddSingleton<IAdminService, AdminService>();
builder.Services.AddSingleton<ISelfUpdateService, SelfUpdateService>();
builder.Services.AddSingleton<IUserProfileService, UserProfileService>();
builder.Services.AddSingleton<IPatTokenService, PatTokenService>();
builder.Services.AddSingleton<IBranchProtectionService, BranchProtectionService>();
builder.Services.AddSingleton<ISnippetService, SnippetService>();
builder.Services.AddSingleton<IMirrorService, MirrorService>();
builder.Services.AddHostedService<MirrorSyncService>();
builder.Services.AddSingleton<IPackageService, PackageService>();
builder.Services.AddSingleton<ISecretsService, SecretsService>();
builder.Services.AddSingleton<ISshAuthService, SshAuthService>();
builder.Services.AddHostedService<AuthorizedKeysSyncService>();
builder.Services.AddHostedService<BuiltInSshServer>();
builder.Services.AddHostedService<RegistryCleanupService>();
builder.Services.AddSingleton<ILdapAuthService, LdapAuthService>();
builder.Services.AddSingleton<IArtifactService, ArtifactService>();
builder.Services.AddSingleton<IMarkdownService, MarkdownService>();
builder.Services.AddSingleton<IOrganizationService, OrganizationService>();
builder.Services.AddSingleton<IMilestoneService, MilestoneService>();
builder.Services.AddSingleton<ICommitCommentService, CommitCommentService>();
builder.Services.AddSingleton<IDiscussionService, DiscussionService>();
builder.Services.AddSingleton<IReactionService, ReactionService>();
builder.Services.AddSingleton<IIssueTemplateService, IssueTemplateService>();
builder.Services.AddSingleton<IIssueAutoCloseService, IssueAutoCloseService>();
builder.Services.AddSingleton<IBlameService, BlameService>();
builder.Services.AddSingleton<IArchiveService, ArchiveService>();
builder.Services.AddSingleton<IDeployKeyService, DeployKeyService>();
builder.Services.AddSingleton<IGpgKeyService, GpgKeyService>();
builder.Services.AddSingleton<ITemplateService, TemplateService>();
builder.Services.AddSingleton<ICodeOwnersService, CodeOwnersService>();
builder.Services.AddSingleton<IDependencyService, DependencyService>();
builder.Services.AddSingleton<IVulnerabilityService, VulnerabilityService>();
builder.Services.AddSingleton<IOutdatedService, OutdatedService>();
builder.Services.AddSingleton<IDependencyScanService, DependencyScanService>();
builder.Services.AddHostedService<DependencyScanSchedulerService>();
builder.Services.AddSingleton<ITwoFactorService, TwoFactorService>();
builder.Services.AddHostedService<WorkflowSchedulerService>();
builder.Services.AddSingleton<IOAuthService, OAuthService>();
builder.Services.AddSingleton<IMigrationService, MigrationService>();
builder.Services.AddSingleton<MigrationChannel>();
builder.Services.AddHostedService<MigrationWorkerService>();
builder.Services.AddSingleton<IConflictResolutionService, ConflictResolutionService>();
builder.Services.AddSingleton<IIssueDependencyService, IssueDependencyService>();
builder.Services.AddSingleton<IRepositoryLabelService, RepositoryLabelService>();
builder.Services.AddSingleton<ITagProtectionService, TagProtectionService>();
builder.Services.AddSingleton<IAutoMergeService, AutoMergeService>();
builder.Services.AddSingleton<ICodeSearchService, CodeSearchService>();
builder.Services.AddSingleton<ICodeSearchIndexerService, CodeSearchIndexerService>();
builder.Services.AddHostedService(sp => (CodeSearchIndexerService)sp.GetRequiredService<ICodeSearchIndexerService>());
builder.Services.AddSingleton<ITimeTrackingService, TimeTrackingService>();
builder.Services.AddSingleton<IAGitFlowService, AGitFlowService>();
builder.Services.AddSingleton<IWebAuthnService, WebAuthnService>();
builder.Services.AddSingleton<IGitHooksService, GitHooksService>();
builder.Services.AddSingleton<IAutolinkService, AutolinkService>();
builder.Services.AddSingleton<ISavedReplyService, SavedReplyService>();
builder.Services.AddSingleton<IRepoHealthService, RepoHealthService>();
builder.Services.AddSingleton<ISecretScanService, SecretScanService>();
builder.Services.AddSingleton<ICherryPickRevertService, CherryPickRevertService>();
builder.Services.AddSingleton<IRepositoryTrafficService, RepositoryTrafficService>();
builder.Services.AddHostedService<TrafficAggregationService>();
builder.Services.AddSingleton<IEnvironmentService, EnvironmentService>();
builder.Services.AddSingleton<IDependencyUpdateService, DependencyUpdateService>();
builder.Services.AddSingleton<IWebIdeService, WebIdeService>();
builder.Services.AddSingleton<LspProcessManager>();
builder.Services.AddSingleton<IAiCompletionService, AiCompletionService>();
builder.Services.AddSingleton<IAiChatService, AiChatService>();
builder.Services.AddSingleton<IAiPrReviewService, AiPrReviewService>();
builder.Services.AddSingleton<IAttachmentService, AttachmentService>();
builder.Services.AddSingleton<IMergeQueueService, MergeQueueService>();
builder.Services.AddHostedService<MergeQueueProcessorService>();
builder.Services.AddSingleton<DapSessionManager>();
builder.Services.AddSignalR();
builder.Services.AddHttpClient();
builder.Services.AddHostedService<DependencyUpdateSchedulerService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddLocalization();
builder.Services.AddScoped<CurrentUserService>();

var app = builder.Build();

// Auto-migrate database and seed default admin on first run
// Skipped under the integration-test host (relational-only; uses an in-memory provider).
if (!isTestHost)
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    if (db.Database.IsSqlServer())
    {
        SqlServerSchema.EnsureUpToDate(db, Console.WriteLine);
        // Every repository gets a database of its own, unless Git:Storage is "disk"
        if (!string.Equals(builder.Configuration["Git:Storage"], "disk", StringComparison.OrdinalIgnoreCase))
            GitStorage.UseSqlServer(connectionString);
    }
    else
    { // SQLite schema (body not re-indented, to keep merges from upstream simple)
    db.Database.Migrate();

    // Ensure all schema additions exist (idempotent — safe to re-run)
    // From 20260317200000: IssueDependencies, RepositoryLabels, TagProtectionRules, BranchProtection.RequireCodeOwnersApproval
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""IssueDependencies"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""RepoName"" TEXT NOT NULL,
            ""BlockingIssueNumber"" INTEGER NOT NULL,
            ""BlockedIssueNumber"" INTEGER NOT NULL,
            ""CreatedBy"" TEXT NOT NULL,
            ""CreatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_IssueDependencies_RepoName_BlockedIssueNumber"" ON ""IssueDependencies"" (""RepoName"", ""BlockedIssueNumber"");");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_IssueDependencies_RepoName_BlockingIssueNumber"" ON ""IssueDependencies"" (""RepoName"", ""BlockingIssueNumber"");");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_IssueDependencies_RepoName_BlockingIssueNumber_BlockedIssueNumber"" ON ""IssueDependencies"" (""RepoName"", ""BlockingIssueNumber"", ""BlockedIssueNumber"");");
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""RepositoryLabels"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""RepoName"" TEXT NOT NULL,
            ""Name"" TEXT NOT NULL,
            ""Color"" TEXT NOT NULL,
            ""Description"" TEXT NULL,
            ""CreatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_RepositoryLabels_RepoName_Name"" ON ""RepositoryLabels"" (""RepoName"", ""Name"");");
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""TagProtectionRules"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""RepoName"" TEXT NOT NULL,
            ""TagPattern"" TEXT NOT NULL,
            ""PreventDeletion"" INTEGER NOT NULL,
            ""PreventForcePush"" INTEGER NOT NULL,
            ""RestrictCreation"" INTEGER NOT NULL,
            ""AllowedUsers"" TEXT NOT NULL,
            ""RequireSignedTags"" INTEGER NOT NULL,
            ""CreatedAt"" TEXT NOT NULL,
            ""UpdatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_TagProtectionRules_RepoName"" ON ""TagProtectionRules"" (""RepoName"");");
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""BranchProtectionRules"" ADD COLUMN ""RequireCodeOwnersApproval"" INTEGER NOT NULL DEFAULT 0;"); } catch { }

    // From 20260317210000: Issue assignees/due date/pin/lock, PR pin/lock
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""Issues"" ADD COLUMN ""Assignees"" TEXT NOT NULL DEFAULT '[]';"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""Issues"" ADD COLUMN ""DueDate"" TEXT NULL;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""Issues"" ADD COLUMN ""IsPinned"" INTEGER NOT NULL DEFAULT 0;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""Issues"" ADD COLUMN ""IsLocked"" INTEGER NOT NULL DEFAULT 0;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""Issues"" ADD COLUMN ""LockReason"" TEXT NULL;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""PullRequests"" ADD COLUMN ""IsPinned"" INTEGER NOT NULL DEFAULT 0;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""PullRequests"" ADD COLUMN ""IsLocked"" INTEGER NOT NULL DEFAULT 0;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""PullRequests"" ADD COLUMN ""LockReason"" TEXT NULL;"); } catch { }

    // From 20260318200000: TimeEntries, SystemSettings signing columns
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""TimeEntries"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""RepoName"" TEXT NOT NULL,
            ""IssueNumber"" INTEGER NOT NULL,
            ""Username"" TEXT NOT NULL,
            ""Duration"" TEXT NOT NULL,
            ""StartedAt"" TEXT NULL,
            ""StoppedAt"" TEXT NULL,
            ""IsRunning"" INTEGER NOT NULL,
            ""Note"" TEXT NULL,
            ""CreatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_TimeEntries_RepoName_IssueNumber"" ON ""TimeEntries"" (""RepoName"", ""IssueNumber"");");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_TimeEntries_Username_IsRunning"" ON ""TimeEntries"" (""Username"", ""IsRunning"");");
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""SystemSettings"" ADD COLUMN ""SignMergeCommits"" INTEGER NOT NULL DEFAULT 0;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""SystemSettings"" ADD COLUMN ""ServerGpgKeyId"" TEXT NOT NULL DEFAULT '';"); } catch { }

    // From 20260322: TLS / HTTPS settings
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""SystemSettings"" ADD COLUMN ""EnableHttps"" INTEGER NOT NULL DEFAULT 0;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""SystemSettings"" ADD COLUMN ""HttpsPort"" INTEGER NOT NULL DEFAULT 8443;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""SystemSettings"" ADD COLUMN ""HttpsExternalPort"" INTEGER NOT NULL DEFAULT 8443;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""SystemSettings"" ADD COLUMN ""HttpsRedirect"" INTEGER NOT NULL DEFAULT 0;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""SystemSettings"" ADD COLUMN ""TlsCertSource"" TEXT NOT NULL DEFAULT 'none';"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""SystemSettings"" ADD COLUMN ""TlsCertPath"" TEXT NOT NULL DEFAULT '';"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""SystemSettings"" ADD COLUMN ""TlsKeyPath"" TEXT NOT NULL DEFAULT '';"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""SystemSettings"" ADD COLUMN ""TlsPfxPath"" TEXT NOT NULL DEFAULT '';"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""SystemSettings"" ADD COLUMN ""TlsPfxPassword"" TEXT NOT NULL DEFAULT '';"); } catch { }

    // From 20260318210000: Route-level scoped access tokens
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""PersonalAccessTokens"" ADD COLUMN ""AllowedRoutes"" TEXT NOT NULL DEFAULT '[]';"); } catch { }

    // Hashed PAT storage: tokens are stored as SHA-256 hashes; plaintext Token is blanked,
    // so the legacy unique index on Token must go before a second blank row is inserted.
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""PersonalAccessTokens"" ADD COLUMN ""TokenHash"" TEXT NOT NULL DEFAULT '';"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""PersonalAccessTokens"" ADD COLUMN ""TokenPrefix"" TEXT NOT NULL DEFAULT '';"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"DROP INDEX IF EXISTS ""IX_PersonalAccessTokens_Token"";"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_PersonalAccessTokens_TokenHash"" ON ""PersonalAccessTokens"" (""TokenHash"");"); } catch { }

    // From 20260318220000: OAuth2 Provider, WebAuthn, SSPI, AGit Flow
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""OAuth2Apps"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""ClientId"" TEXT NOT NULL,
            ""ClientSecret"" TEXT NOT NULL,
            ""Name"" TEXT NOT NULL,
            ""Description"" TEXT NULL,
            ""RedirectUri"" TEXT NOT NULL,
            ""Owner"" TEXT NOT NULL,
            ""IsConfidential"" INTEGER NOT NULL DEFAULT 1,
            ""CreatedAt"" TEXT NOT NULL,
            ""UpdatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_OAuth2Apps_ClientId"" ON ""OAuth2Apps"" (""ClientId"");");
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""OAuth2AuthCodes"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""Code"" TEXT NOT NULL,
            ""ClientId"" TEXT NOT NULL,
            ""Username"" TEXT NOT NULL,
            ""RedirectUri"" TEXT NOT NULL,
            ""Scope"" TEXT NULL,
            ""CodeChallenge"" TEXT NULL,
            ""CodeChallengeMethod"" TEXT NULL,
            ""ExpiresAt"" TEXT NOT NULL,
            ""Used"" INTEGER NOT NULL DEFAULT 0,
            ""CreatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_OAuth2AuthCodes_Code"" ON ""OAuth2AuthCodes"" (""Code"");");
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""OAuth2Tokens"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""AccessToken"" TEXT NOT NULL,
            ""RefreshToken"" TEXT NULL,
            ""ClientId"" TEXT NOT NULL,
            ""Username"" TEXT NOT NULL,
            ""Scope"" TEXT NULL,
            ""ExpiresAt"" TEXT NOT NULL,
            ""CreatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_OAuth2Tokens_AccessToken"" ON ""OAuth2Tokens"" (""AccessToken"");");
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""WebAuthnCredentials"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""Username"" TEXT NOT NULL,
            ""Name"" TEXT NOT NULL,
            ""CredentialId"" TEXT NOT NULL,
            ""PublicKey"" TEXT NOT NULL,
            ""SignCount"" INTEGER NOT NULL DEFAULT 0,
            ""AaGuid"" TEXT NULL,
            ""IsPlatform"" INTEGER NOT NULL DEFAULT 0,
            ""CreatedAt"" TEXT NOT NULL,
            ""LastUsedAt"" TEXT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_WebAuthnCredentials_Username_CredentialId"" ON ""WebAuthnCredentials"" (""Username"", ""CredentialId"");");
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""PinnedRepositories"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""Username"" TEXT NOT NULL,
            ""RepoName"" TEXT NOT NULL,
            ""SortOrder"" INTEGER NOT NULL DEFAULT 0,
            ""CreatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_PinnedRepositories_Username_RepoName"" ON ""PinnedRepositories"" (""Username"", ""RepoName"");");
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""SystemSettings"" ADD COLUMN ""SspiEnabled"" INTEGER NOT NULL DEFAULT 0;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""SystemSettings"" ADD COLUMN ""AGitFlowEnabled"" INTEGER NOT NULL DEFAULT 1;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""BranchProtectionRules"" ADD COLUMN ""RequireSignedCommits"" INTEGER NOT NULL DEFAULT 0;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""BranchProtectionRules"" ADD COLUMN ""ProtectedFilePatterns"" TEXT NOT NULL DEFAULT '[]';"); } catch { }

    // From 20260320200000: AutolinkPatterns table, External issue tracker columns
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""AutolinkPatterns"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""RepoName"" TEXT NOT NULL,
            ""Prefix"" TEXT NOT NULL,
            ""UrlTemplate"" TEXT NOT NULL,
            ""CreatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_AutolinkPatterns_RepoName_Prefix"" ON ""AutolinkPatterns"" (""RepoName"", ""Prefix"");");
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""Repositories"" ADD COLUMN ""ExternalIssueTrackerUrl"" TEXT NULL;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""Repositories"" ADD COLUMN ""ExternalIssueTrackerPattern"" TEXT NULL;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""Repositories"" ADD COLUMN ""UseExternalIssueTracker"" INTEGER NOT NULL DEFAULT 0;"); } catch { }

    // From 20260320210000: CI Runners table for distributed runner support
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""Runners"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""Name"" TEXT NOT NULL,
            ""Token"" TEXT NOT NULL,
            ""Labels"" TEXT NOT NULL DEFAULT '[]',
            ""IsOnline"" INTEGER NOT NULL DEFAULT 0,
            ""LastHeartbeat"" TEXT NULL,
            ""CreatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_Runners_Token"" ON ""Runners"" (""Token"");");

    // From 20260320220000: UserSecrets and OrganizationSecrets tables
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""UserSecrets"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""Username"" TEXT NOT NULL,
            ""Name"" TEXT NOT NULL,
            ""EncryptedValue"" TEXT NOT NULL,
            ""CreatedAt"" TEXT NOT NULL,
            ""UpdatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_UserSecrets_Username_Name"" ON ""UserSecrets"" (""Username"", ""Name"");");
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""OrganizationSecrets"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""OrganizationName"" TEXT NOT NULL,
            ""Name"" TEXT NOT NULL,
            ""EncryptedValue"" TEXT NOT NULL,
            ""CreatedAt"" TEXT NOT NULL,
            ""UpdatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_OrganizationSecrets_OrganizationName_Name"" ON ""OrganizationSecrets"" (""OrganizationName"", ""Name"");");

    // From 20260320230000: Secret scanning, Cherry-pick/Revert, Traffic, Environments, Dependency Updates, Issue Transfers
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""SecretScanResults"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""RepoName"" TEXT NOT NULL,
            ""CommitSha"" TEXT NOT NULL,
            ""FilePath"" TEXT NOT NULL,
            ""LineNumber"" INTEGER NOT NULL,
            ""SecretType"" TEXT NOT NULL,
            ""MatchSnippet"" TEXT NOT NULL,
            ""State"" INTEGER NOT NULL DEFAULT 0,
            ""ResolvedBy"" TEXT NULL,
            ""DetectedAt"" TEXT NOT NULL,
            ""ResolvedAt"" TEXT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_SecretScanResults_RepoName_State"" ON ""SecretScanResults"" (""RepoName"", ""State"");");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_SecretScanResults_RepoName_CommitSha"" ON ""SecretScanResults"" (""RepoName"", ""CommitSha"");");

    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""SecretScanPatterns"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""Name"" TEXT NOT NULL,
            ""Pattern"" TEXT NOT NULL,
            ""IsEnabled"" INTEGER NOT NULL DEFAULT 1,
            ""IsBuiltIn"" INTEGER NOT NULL DEFAULT 0
        );");

    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""DependencyScans"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""RepoName"" TEXT NOT NULL,
            ""CommitSha"" TEXT NOT NULL,
            ""ScannedAt"" TEXT NOT NULL,
            ""TotalCount"" INTEGER NOT NULL DEFAULT 0,
            ""VulnerableCount"" INTEGER NOT NULL DEFAULT 0,
            ""OutdatedCount"" INTEGER NOT NULL DEFAULT 0,
            ""ResultsJson"" TEXT NOT NULL DEFAULT '[]'
        );");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_DependencyScans_RepoName"" ON ""DependencyScans"" (""RepoName"");");

    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""DependencyUpdateConfigs"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""RepoName"" TEXT NOT NULL,
            ""Ecosystem"" TEXT NOT NULL,
            ""Schedule"" TEXT NOT NULL DEFAULT 'weekly',
            ""IsEnabled"" INTEGER NOT NULL DEFAULT 1,
            ""Directory"" TEXT NULL,
            ""OpenPRLimit"" INTEGER NOT NULL DEFAULT 5,
            ""LastRunAt"" TEXT NULL,
            ""CreatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_DependencyUpdateConfigs_RepoName_Ecosystem"" ON ""DependencyUpdateConfigs"" (""RepoName"", ""Ecosystem"");");

    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""DependencyUpdateLogs"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""ConfigId"" INTEGER NOT NULL,
            ""RepoName"" TEXT NOT NULL,
            ""PackageName"" TEXT NOT NULL,
            ""CurrentVersion"" TEXT NOT NULL,
            ""NewVersion"" TEXT NOT NULL,
            ""PullRequestNumber"" INTEGER NULL,
            ""CreatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_DependencyUpdateLogs_RepoName"" ON ""DependencyUpdateLogs"" (""RepoName"");");

    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""DeploymentEnvironments"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""RepoName"" TEXT NOT NULL,
            ""Name"" TEXT NOT NULL,
            ""Url"" TEXT NULL,
            ""WaitTimerMinutes"" INTEGER NOT NULL DEFAULT 0,
            ""RequireApproval"" INTEGER NOT NULL DEFAULT 0,
            ""RequiredReviewers"" TEXT NOT NULL DEFAULT '[]',
            ""AllowedBranches"" TEXT NOT NULL DEFAULT '[]',
            ""CreatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_DeploymentEnvironments_RepoName_Name"" ON ""DeploymentEnvironments"" (""RepoName"", ""Name"");");

    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""Deployments"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""EnvironmentId"" INTEGER NOT NULL,
            ""RepoName"" TEXT NOT NULL,
            ""EnvironmentName"" TEXT NOT NULL,
            ""WorkflowRunId"" INTEGER NULL,
            ""CommitSha"" TEXT NOT NULL,
            ""Ref"" TEXT NOT NULL,
            ""Creator"" TEXT NOT NULL,
            ""Status"" INTEGER NOT NULL DEFAULT 0,
            ""Description"" TEXT NULL,
            ""CreatedAt"" TEXT NOT NULL,
            ""StartedAt"" TEXT NULL,
            ""CompletedAt"" TEXT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_Deployments_RepoName_EnvironmentName"" ON ""Deployments"" (""RepoName"", ""EnvironmentName"");");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_Deployments_Status"" ON ""Deployments"" (""Status"");");

    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""DeploymentApprovals"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""DeploymentId"" INTEGER NOT NULL,
            ""Reviewer"" TEXT NOT NULL,
            ""Approved"" INTEGER NOT NULL,
            ""Comment"" TEXT NULL,
            ""CreatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_DeploymentApprovals_DeploymentId"" ON ""DeploymentApprovals"" (""DeploymentId"");");

    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""RepositoryTrafficEvents"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""RepoName"" TEXT NOT NULL,
            ""EventType"" TEXT NOT NULL,
            ""Referrer"" TEXT NULL,
            ""Path"" TEXT NULL,
            ""IpHash"" TEXT NULL,
            ""Timestamp"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_RepositoryTrafficEvents_RepoName_Timestamp"" ON ""RepositoryTrafficEvents"" (""RepoName"", ""Timestamp"");");

    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""RepositoryTrafficSummaries"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""RepoName"" TEXT NOT NULL,
            ""Date"" TEXT NOT NULL,
            ""Clones"" INTEGER NOT NULL DEFAULT 0,
            ""UniqueCloners"" INTEGER NOT NULL DEFAULT 0,
            ""PageViews"" INTEGER NOT NULL DEFAULT 0,
            ""UniqueVisitors"" INTEGER NOT NULL DEFAULT 0
        );");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_RepositoryTrafficSummaries_RepoName_Date"" ON ""RepositoryTrafficSummaries"" (""RepoName"", ""Date"");");

    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""IssueTransfers"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""FromRepoName"" TEXT NOT NULL,
            ""FromIssueNumber"" INTEGER NOT NULL,
            ""ToRepoName"" TEXT NOT NULL,
            ""ToIssueNumber"" INTEGER NOT NULL,
            ""TransferredBy"" TEXT NOT NULL,
            ""TransferredAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_IssueTransfers_FromRepoName_FromIssueNumber"" ON ""IssueTransfers"" (""FromRepoName"", ""FromIssueNumber"");");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_IssueTransfers_ToRepoName_ToIssueNumber"" ON ""IssueTransfers"" (""ToRepoName"", ""ToIssueNumber"");");

    // SavedReplies table
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""SavedReplies"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""Username"" TEXT NOT NULL,
            ""Title"" TEXT NOT NULL,
            ""Body"" TEXT NOT NULL,
            ""CreatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_SavedReplies_Username"" ON ""SavedReplies"" (""Username"");");

    // CodeSearchIndices table
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""CodeSearchIndices"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""RepoName"" TEXT NOT NULL,
            ""FilePath"" TEXT NOT NULL,
            ""ContentHash"" TEXT NOT NULL,
            ""Content"" TEXT NOT NULL,
            ""IndexedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_CodeSearchIndices_RepoName"" ON ""CodeSearchIndices"" (""RepoName"");");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_CodeSearchIndices_RepoName_FilePath"" ON ""CodeSearchIndices"" (""RepoName"", ""FilePath"");");

    // WorkflowJobs.Environment column
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""WorkflowJobs"" ADD COLUMN ""Environment"" TEXT NULL;"); } catch { }

    // SystemSettings.LdapGroupMappingsJson column. Must be NOT NULL DEFAULT '' to match the
    // non-nullable model property — earlier builds added it as TEXT NULL, so existing rows
    // hold NULL and crash EF when it materializes the string. The UPDATE backfills those rows
    // (the ALTER is a no-op once the column already exists).
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""SystemSettings"" ADD COLUMN ""LdapGroupMappingsJson"" TEXT NOT NULL DEFAULT '';"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"UPDATE ""SystemSettings"" SET ""LdapGroupMappingsJson"" = '' WHERE ""LdapGroupMappingsJson"" IS NULL;"); } catch { }

    // SystemSettings.GenericPackageRetentionCount column
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""SystemSettings"" ADD COLUMN ""GenericPackageRetentionCount"" INTEGER NOT NULL DEFAULT 0;"); } catch { }

    // RepositorySecrets.EnvironmentName column
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""RepositorySecrets"" ADD COLUMN ""EnvironmentName"" TEXT NULL;"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"DROP INDEX IF EXISTS ""IX_RepositorySecrets_RepoName_Name"";"); } catch { }
    try { db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_RepositorySecrets_RepoName_Name_EnvironmentName"" ON ""RepositorySecrets"" (""RepoName"", ""Name"", ""EnvironmentName"");"); } catch { }

    // CommentAttachments table (pasted/dropped images in issue & PR comments)
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""CommentAttachments"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""Uuid"" TEXT NOT NULL,
            ""FileName"" TEXT NOT NULL,
            ""ContentType"" TEXT NOT NULL,
            ""SizeBytes"" INTEGER NOT NULL,
            ""UploadedBy"" TEXT NOT NULL,
            ""RepoName"" TEXT NULL,
            ""CreatedAt"" TEXT NOT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_CommentAttachments_Uuid"" ON ""CommentAttachments"" (""Uuid"");");

    // RepositoryWatches.Level column (watch subscription levels: 0 = All, 1 = Ignore)
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""RepositoryWatches"" ADD COLUMN ""Level"" INTEGER NOT NULL DEFAULT 0;"); } catch { }

    // Issues.ParentIssueNumber column (sub-issues)
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""Issues"" ADD COLUMN ""ParentIssueNumber"" INTEGER NULL;"); } catch { }

    // MergeQueueEntries table
    db.Database.ExecuteSqlRaw(@"
        CREATE TABLE IF NOT EXISTS ""MergeQueueEntries"" (
            ""Id"" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            ""RepoName"" TEXT NOT NULL,
            ""PullRequestNumber"" INTEGER NOT NULL,
            ""TargetBranch"" TEXT NOT NULL,
            ""EnqueuedBy"" TEXT NOT NULL,
            ""State"" INTEGER NOT NULL DEFAULT 0,
            ""MergeStrategy"" TEXT NOT NULL DEFAULT 'MergeCommit',
            ""FailureReason"" TEXT NULL,
            ""EnqueuedAt"" TEXT NOT NULL,
            ""StartedAt"" TEXT NULL,
            ""CompletedAt"" TEXT NULL
        );");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_MergeQueueEntries_RepoName_State"" ON ""MergeQueueEntries"" (""RepoName"", ""State"");");
    db.Database.ExecuteSqlRaw(@"CREATE INDEX IF NOT EXISTS ""IX_MergeQueueEntries_RepoName_PullRequestNumber"" ON ""MergeQueueEntries"" (""RepoName"", ""PullRequestNumber"");");

    } // end of SQLite schema

    // One-time fixup: workflow runs stored with stripped ".git" suffix need to match the DB repo name
    try
    {
        var repos = db.Repositories.Select(r => r.Name).ToList();
        foreach (var repo in repos)
        {
            if (!repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) continue;
            var stripped = repo[..^4];
            var orphanedRuns = db.WorkflowRuns.Where(r => r.RepoName == stripped).ToList();
            if (orphanedRuns.Any())
            {
                foreach (var run in orphanedRuns)
                    run.RepoName = repo;
                db.SaveChanges();
                Console.WriteLine($"==> Fixed {orphanedRuns.Count} workflow run(s): '{stripped}' -> '{repo}'");
            }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Warning: Workflow run fixup failed: {ex.Message}");
    }

    // Full-text code search: FTS5 shadow table over CodeSearchIndices (SQLite only).
    try
    {
        CodeSearchFts.EnsureCreated(db, Console.WriteLine);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Warning: FTS5 code search setup failed (falling back to LIKE search): {ex.Message}");
    }

    // One-time migration to hashed PAT storage (DB plaintext rows + legacy *_tokens.json files)
    try
    {
        var patProjectRoot = app.Configuration["Git:ProjectRoot"] ?? "/repos";
        PatTokenService.MigrateToHashedStorage(db, Path.Combine(patProjectRoot, ".sorayagit"), Console.WriteLine);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Warning: PAT hashing migration failed: {ex.Message}");
    }

    // Seed built-in secret scan patterns
    try
    {
        var secretScanService = app.Services.GetRequiredService<ISecretScanService>();
        secretScanService.EnsureBuiltInPatternsAsync().GetAwaiter().GetResult();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Warning: Failed to seed secret scan patterns: {ex.Message}");
    }

    if (!db.Users.Any(u => u.IsAdmin))
    {
        // No admin yet — instead of seeding a default admin/admin, the first-run setup
        // wizard at /setup lets the operator create the admin account with a chosen password.
        Console.WriteLine("==> No admin account found. Complete first-run setup in your browser at /setup");
    }

    // Emergency password reset via environment variable
    // Usage: docker run -e RESET_ADMIN_PASSWORD=newpassword ...
    var resetPassword = Environment.GetEnvironmentVariable("RESET_ADMIN_PASSWORD");
    if (!string.IsNullOrEmpty(resetPassword))
    {
        var adminUser = db.Users.FirstOrDefault(u => u.IsAdmin);
        if (adminUser != null)
        {
            adminUser.PasswordHash = BCrypt.Net.BCrypt.HashPassword(resetPassword, workFactor: 12);
            db.SaveChanges();
            Console.WriteLine($"==> Password reset for admin account '{adminUser.Username}'");
        }
        else
        {
            // Admin was deleted — recreate it
            db.Users.Add(new User
            {
                Username = "admin",
                Email = "admin@localhost",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(resetPassword, workFactor: 12),
                IsAdmin = true,
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
            db.SaveChanges();
            Console.WriteLine("==> Admin account recreated with provided password");
        }
        Console.WriteLine("==> IMPORTANT: Remove the RESET_ADMIN_PASSWORD env var and restart!");
    }

    // Cleanup: fix orphaned fork records and recalculate fork counts
    try
    {
        // Get project root — read from SystemSettings in DB, fall back to config
        var forkCleanupRoot = builder.Configuration["Git:ProjectRoot"] ?? builder.Configuration["Git:ReposPath"] ?? "/repos";
        var settingsForRoot = db.SystemSettings.FirstOrDefault();
        if (settingsForRoot != null && !string.IsNullOrEmpty(settingsForRoot.ProjectRoot))
            forkCleanupRoot = settingsForRoot.ProjectRoot;

        var allRepoNames = db.Repositories.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allForks = db.RepositoryForks.ToList();

        // Remove fork records where forked repo doesn't exist in DB OR on disk
        var orphanedForks = allForks.Where(f =>
        {
            if (!allRepoNames.Contains(f.ForkedRepo)) return true;
            // Also check if the forked repo exists on disk
            var diskPath = Path.Combine(forkCleanupRoot, f.ForkedRepo);
            return !GitStorage.Exists(diskPath) && !GitStorage.Exists(diskPath + ".git");
        }).ToList();

        if (orphanedForks.Count > 0)
        {
            db.RepositoryForks.RemoveRange(orphanedForks);
            Console.WriteLine($"==> Cleaned up {orphanedForks.Count} orphaned fork record(s)");

            // Also remove the DB entry for forked repos that don't exist on disk
            foreach (var orphan in orphanedForks)
            {
                var deadRepo = db.Repositories.FirstOrDefault(r => r.Name == orphan.ForkedRepo);
                if (deadRepo != null)
                {
                    var diskPath = Path.Combine(forkCleanupRoot, deadRepo.Name);
                    if (!GitStorage.Exists(diskPath) && !GitStorage.Exists(diskPath + ".git"))
                    {
                        db.Repositories.Remove(deadRepo);
                        Console.WriteLine($"==> Removed dead repo record: {deadRepo.Name}");
                    }
                }
            }
        }

        // Recalculate fork counts from remaining valid fork records
        var remainingForks = allForks.Except(orphanedForks).ToList();
        var forkCountsBySource = remainingForks
            .GroupBy(f => f.OriginalRepo, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        foreach (var repo in db.Repositories)
        {
            var actualCount = forkCountsBySource.GetValueOrDefault(repo.Name, 0);
            if (repo.Forks != actualCount)
            {
                Console.WriteLine($"==> Fixed fork count for {repo.Name}: {repo.Forks} -> {actualCount}");
                repo.Forks = actualCount;
            }
        }

        db.SaveChanges();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Warning: Fork cleanup failed: {ex.Message}");
    }

    // From 20260711: canonicalize repo names — DB rows must never carry the ".git"
    // suffix (it belongs to the on-disk folder only). Older UI code stored the folder
    // name verbatim, which broke owner/permission lookups for non-admin users.
    // Skip any row whose clean name would collide with an existing clean row.
    // SQL Server databases are newer than that bug, and their schema is already complete.
    if (!db.Database.IsSqlServer())
    {
    try
    {
        db.Database.ExecuteSqlRaw(@"
            UPDATE ""Repositories""
            SET ""Name"" = substr(""Name"", 1, length(""Name"") - 4)
            WHERE ""Name"" LIKE '%.git'
              AND lower(substr(""Name"", 1, length(""Name"") - 4)) NOT IN (
                  SELECT lower(""Name"") FROM ""Repositories"" WHERE ""Name"" NOT LIKE '%.git'
              );");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Warning: Repo name normalization failed: {ex.Message}");
    }

    // From 20260712: import-as-mirror — imports can register an ongoing pull mirror
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""MigrationTasks"" ADD COLUMN ""SetupMirror"" INTEGER NOT NULL DEFAULT 0;"); } catch { }
    }

    // From 20260712: the admin-configured project root (SystemSettings.ProjectRoot)
    // must win over appsettings everywhere. Dozens of call sites read
    // config["Git:ProjectRoot"] directly, so instead of rewriting them all, project
    // the DB value into configuration once here (and again on save in AdminService).
    try
    {
        var dbProjectRoot = db.SystemSettings.Select(s => s.ProjectRoot).FirstOrDefault();
        if (!string.IsNullOrEmpty(dbProjectRoot))
            builder.Configuration["Git:ProjectRoot"] = dbProjectRoot;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Warning: Project root config sync failed: {ex.Message}");
    }
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    // Fixed: UseExceptionHandler in .NET 8 does not support 'createScopeForStatusCodePages'
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseSwagger();
app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "SorayaGit API v1"));

// Only redirect HTTP to HTTPS if explicitly enabled in settings
try
{
    var redirectTlsSettings = TlsBootstrap.ReadTlsSettings(builder.Configuration);
    if (redirectTlsSettings.Enabled && redirectTlsSettings.HttpsRedirect)
    {
        app.Use(async (context, next) =>
        {
            if (!context.Request.IsHttps)
            {
                var host = context.Request.Host.Host;
                var port = redirectTlsSettings.HttpsExternalPort;
                var path = context.Request.Path + context.Request.QueryString;
                var redirectUrl = $"https://{host}:{port}{path}";
                context.Response.Redirect(redirectUrl, permanent: false);
                return;
            }
            await next();
        });
    }
}
catch { }

// Localization — supported cultures for i18n
var supportedCultures = new[] { "en", "es", "fr", "de", "ja", "zh", "pt", "ko", "ru", "it", "tr" };
app.UseRequestLocalization(options =>
{
    options.SetDefaultCulture("en");
    options.AddSupportedCultures(supportedCultures);
    options.AddSupportedUICultures(supportedCultures);
    options.ApplyCurrentCultureToResponseHeaders = true;
});

// WebSocket support for integrated terminal
app.UseWebSockets();

// Use standard .NET 8 static file middleware
app.UseStaticFiles();

// First-run: redirect to /setup until an admin account exists (no default admin/admin)
app.UseSetupRedirect();

app.UseAntiforgery();

// Static site hosting for repository Pages
app.UsePages();

// Rate limiting (before auth so rejected requests don't waste auth work)
app.UseRateLimiter();
app.UseRateLimitHeaders();

// SSPI / Windows Integrated Authentication
app.UseSspiAuth();

// Container Registry authentication (OCI /v2/*)
app.UseRegistryAuth();

// REST API authentication
app.UseApiAuth();

// Git Smart HTTP (clone/fetch/push)
// NOTE: This uses `git http-backend` under the hood.
app.UseBasicAuthForGit();
app.UseGitHttpBackend();

// Public build info — lets deployments verify which version is actually running
// (no auth: it leaks nothing beyond what the release tags already publish).
app.MapGet("/api/version", () => Results.Ok(new
{
    version = Environment.GetEnvironmentVariable("APP_VERSION") ?? "dev",
    commit = Environment.GetEnvironmentVariable("APP_COMMIT") ?? ""
}));

// Health check endpoint
app.MapGet("/health", async (IDbContextFactory<AppDbContext> dbFactory) =>
{
    try
    {
        using var db = dbFactory.CreateDbContext();
        await db.Database.CanConnectAsync();
        return Results.Ok(new { status = "healthy", timestamp = DateTime.UtcNow, database = "connected" });
    }
    catch
    {
        return Results.Json(new { status = "unhealthy", timestamp = DateTime.UtcNow, database = "disconnected" }, statusCode: 503);
    }
});

// Dynamic sitemap for SEO
app.MapGet("/sitemap.xml", async (IDbContextFactory<AppDbContext> dbFactory, HttpContext ctx) =>
{
    using var db = dbFactory.CreateDbContext();
    var repos = await db.Repositories.Where(r => !r.IsPrivate).ToListAsync();
    var host = $"{ctx.Request.Scheme}://{ctx.Request.Host}";

    var sb = new System.Text.StringBuilder();
    sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
    sb.AppendLine("<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">");
    sb.AppendLine($"  <url><loc>{host}/</loc><changefreq>daily</changefreq></url>");
    sb.AppendLine($"  <url><loc>{host}/explore</loc><changefreq>daily</changefreq></url>");
    foreach (var repo in repos)
    {
        sb.AppendLine($"  <url><loc>{host}/repo/{repo.Name}</loc><lastmod>{repo.CreatedAt:yyyy-MM-dd}</lastmod></url>");
    }
    sb.AppendLine("</urlset>");
    return Results.Content(sb.ToString(), "application/xml");
});

app.MapControllers();

// Integrated terminal WebSocket endpoint
app.MapTerminalWebSocket();

// Language Server Protocol WebSocket endpoint
app.MapLspWebSocket();

// Task runner WebSocket endpoint
app.MapTaskRunnerWebSocket();

// Debug Adapter Protocol WebSocket endpoint
app.MapDapWebSocket();

// Real-time collaboration SignalR hub
app.MapHub<SorayaGit.Hubs.CollaborationHub>("/hubs/collaboration");

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
