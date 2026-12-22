using System.Formats.Tar;
using System.IO.Compression;
using Microsoft.AspNetCore.Mvc;
using SorayaGit.Data;
using SorayaGit.Services;

namespace SorayaGit.Controllers;

/// <summary>
/// Admin-only backup/restore endpoints.
/// Uses session-based auth (same as Blazor pages) rather than API Bearer tokens.
/// Routes are outside /api/ to bypass the ApiAuth middleware.
/// </summary>
[ApiController]
[Route("admin/api")]
public class BackupController : ControllerBase
{
    private readonly IConfiguration _config;
    private readonly ILogger<BackupController> _logger;
    private readonly IAuthService _authService;

    public BackupController(IConfiguration config, ILogger<BackupController> logger, IAuthService authService)
    {
        _config = config;
        _logger = logger;
        _authService = authService;
    }

    [HttpGet("backup")]
    public async Task<IActionResult> CreateBackup([FromQuery] string? session)
    {
        // Authenticate via session ID (passed from Blazor page)
        if (string.IsNullOrEmpty(session))
            return Unauthorized(new { error = "Missing session parameter" });

        var user = await _authService.GetUserBySessionAsync(session);
        if (user == null || !user.IsAdmin)
            return Forbid();

        if (GitStorage.Sql != null)
            return BadRequest("Repositories are SQL Server databases: back them up and restore them with SQL Server.");

        var projectRoot = _config["Git:ProjectRoot"] ?? "/repos";
        var dbPath = GetDbPath();

        var tempFile = Path.GetTempFileName();
        try
        {
            await using (var fileStream = new FileStream(tempFile, FileMode.Create))
            await using (var gzipStream = new GZipStream(fileStream, CompressionLevel.Optimal))
            await using (var tarWriter = new TarWriter(gzipStream))
            {
                // Add SQLite database (a server database is backed up with its own tools)
                if (dbPath == null)
                {
                    _logger.LogWarning("Backup contains repositories only: back up the database server separately");
                }
                else if (System.IO.File.Exists(dbPath))
                {
                    await tarWriter.WriteEntryAsync(dbPath, "database/sorayagit.db");
                }

                // Add all repo directories
                if (Directory.Exists(projectRoot))
                {
                    foreach (var dir in Directory.GetDirectories(projectRoot))
                    {
                        var repoName = Path.GetFileName(dir);
                        await AddDirectoryToTar(tarWriter, dir, $"repos/{repoName}");
                    }
                }

                // Add LFS storage if present
                var lfsRoot = Path.Combine(projectRoot, ".lfs");
                if (Directory.Exists(lfsRoot))
                {
                    await AddDirectoryToTar(tarWriter, lfsRoot, "lfs");
                }
            }

            var bytes = await System.IO.File.ReadAllBytesAsync(tempFile);
            var timestamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
            _logger.LogInformation("Backup created by {User}: {Size} bytes", user.Username, bytes.Length);
            return File(bytes, "application/gzip", $"sorayagit-backup-{timestamp}.tar.gz");
        }
        finally
        {
            if (System.IO.File.Exists(tempFile)) System.IO.File.Delete(tempFile);
        }
    }

    [HttpPost("restore")]
    [RequestSizeLimit(long.MaxValue)]
    public async Task<IActionResult> RestoreBackup(IFormFile file, [FromQuery] string? session)
    {
        if (string.IsNullOrEmpty(session))
            return Unauthorized(new { error = "Missing session parameter" });

        var user = await _authService.GetUserBySessionAsync(session);
        if (user == null || !user.IsAdmin)
            return Forbid();

        if (file == null || file.Length == 0)
            return BadRequest("No file uploaded.");

        if (GitStorage.Sql != null)
            return BadRequest("Repositories are SQL Server databases: back them up and restore them with SQL Server.");

        var projectRoot = _config["Git:ProjectRoot"] ?? "/repos";
        var dbPath = GetDbPath();

        var tempDir = Path.Combine(Path.GetTempPath(), $"mpg-restore-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // Extract tar.gz to temp dir
            var tempFile = Path.Combine(tempDir, "upload.tar.gz");
            await using (var fs = new FileStream(tempFile, FileMode.Create))
            {
                await file.CopyToAsync(fs);
            }

            await using (var fileStream = new FileStream(tempFile, FileMode.Open))
            await using (var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress))
            await using (var tarReader = new TarReader(gzipStream))
            {
                while (await tarReader.GetNextEntryAsync() is { } entry)
                {
                    if (entry.EntryType == TarEntryType.Directory)
                        continue;

                    var entryName = entry.Name.Replace('\\', '/');
                    string targetPath;

                    if (entryName.StartsWith("database/"))
                    {
                        if (dbPath == null)
                        {
                            _logger.LogWarning("Skipping SQLite database in backup: this server uses another database engine");
                            continue;
                        }
                        targetPath = dbPath;
                    }
                    else if (entryName.StartsWith("repos/"))
                    {
                        // Entry names come from the uploaded archive — route every segment
                        // through SafePath so a "repos/../../etc/cron.d/x" entry (Zip-Slip)
                        // can't escape projectRoot and overwrite arbitrary files.
                        var relativePath = entryName.Substring("repos/".Length);
                        var safe = SafePath.CombineUnder(projectRoot, relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries));
                        if (safe == null)
                        {
                            _logger.LogWarning("Skipping unsafe backup entry: {Entry}", entry.Name);
                            continue;
                        }
                        targetPath = safe;
                    }
                    else if (entryName.StartsWith("lfs/"))
                    {
                        var relativePath = entryName.Substring("lfs/".Length);
                        var safe = SafePath.CombineUnder(Path.Combine(projectRoot, ".lfs"), relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries));
                        if (safe == null)
                        {
                            _logger.LogWarning("Skipping unsafe backup entry: {Entry}", entry.Name);
                            continue;
                        }
                        targetPath = safe;
                    }
                    else
                    {
                        continue;
                    }

                    var targetDir = Path.GetDirectoryName(targetPath)!;
                    Directory.CreateDirectory(targetDir);
                    await entry.ExtractToFileAsync(targetPath, overwrite: true);
                }
            }

            _logger.LogInformation("Backup restored by {User} ({Size} bytes)", user.Username, file.Length);
            return Ok(new { message = "Backup restored successfully. Restart the application to apply database changes." });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    /// <summary>Path of the SQLite file, or null when the data lives on a database server.</summary>
    private string? GetDbPath()
    {
        var active = new DatabaseConfigService(_config).GetActiveConfig();
        if (active.IsSqlServer || active.IsPostgres) return null;

        var connString = active.ConnectionString;
        // Extract path from "Data Source=..." connection string
        var parts = connString.Split('=', 2);
        return parts.Length > 1 ? parts[1].Trim() : "/data/sorayagit.db";
    }

    private static async Task AddDirectoryToTar(TarWriter writer, string sourceDir, string tarPrefix)
    {
        foreach (var filePath in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourceDir, filePath).Replace('\\', '/');
            var entryName = $"{tarPrefix}/{relativePath}";
            await writer.WriteEntryAsync(filePath, entryName);
        }
    }
}
