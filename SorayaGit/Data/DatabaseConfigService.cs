using System.Text.Json;

namespace SorayaGit.Data;

public class DatabaseConfig
{
    public string Provider { get; set; } = "sqlite";
    public string ConnectionString { get; set; } = "Data Source=sorayagit.db";

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSqlServer => Provider.ToLowerInvariant() is "sqlserver" or "mssql";

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsPostgres => Provider.ToLowerInvariant() is "postgresql" or "postgres" or "npgsql";
}

public interface IDatabaseConfigService
{
    DatabaseConfig GetCurrentConfig();
    DatabaseConfig GetActiveConfig();
    void SaveConfig(DatabaseConfig config);
    string GetConfigFilePath();
}

/// <summary>
/// Manages the database configuration file (database.json) stored in the data directory.
/// This file is read at startup to determine which DB provider to use.
/// Changes require a restart to take effect.
/// </summary>
public class DatabaseConfigService : IDatabaseConfigService
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<DatabaseConfigService> _logger;
    private readonly string _configPath;

    public DatabaseConfigService(IConfiguration configuration, ILogger<DatabaseConfigService>? logger = null)
    {
        _configuration = configuration;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<DatabaseConfigService>.Instance;

        var dataDir = configuration["Ssh:DataDir"]
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sorayagit");
        var baseDir = Path.GetDirectoryName(dataDir) ?? dataDir;

        // Store database.json alongside the SSH data directory
        _configPath = Path.Combine(baseDir, "database.json");
    }

    public string GetConfigFilePath() => _configPath;

    public DatabaseConfig GetCurrentConfig()
    {
        // Read from the config file if it exists
        if (File.Exists(_configPath))
        {
            try
            {
                var json = File.ReadAllText(_configPath);
                var config = JsonSerializer.Deserialize<DatabaseConfig>(json);
                if (config != null) return config;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read database config from {Path}, using defaults", _configPath);
            }
        }

        // Fall back to what's in appsettings / env vars (the active config)
        return new DatabaseConfig
        {
            Provider = _configuration["Database:Provider"] ?? "sqlite",
            ConnectionString = _configuration.GetConnectionString("Default") ?? "Data Source=sorayagit.db"
        };
    }

    /// <summary>
    /// The configuration to start with: the Database__Provider environment variable wins, then
    /// database.json (saved from Admin > Settings), then appsettings. Provider and connection
    /// string always come from the same source, so they can never be mixed up.
    /// </summary>
    public DatabaseConfig GetActiveConfig()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("Database__Provider")))
            return GetCurrentConfig();

        return new DatabaseConfig
        {
            Provider = _configuration["Database:Provider"] ?? "sqlite",
            ConnectionString = _configuration.GetConnectionString("Default") ?? "Data Source=sorayagit.db"
        };
    }

    public void SaveConfig(DatabaseConfig config)
    {
        var dir = Path.GetDirectoryName(_configPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });

        // Atomic write: write to temp file then rename to avoid corruption on crash
        var tempPath = _configPath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, _configPath, overwrite: true);
    }
}
