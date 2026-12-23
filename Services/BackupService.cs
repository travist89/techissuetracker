using Microsoft.Data.Sqlite;
using TechIssueTracker.Data;

namespace TechIssueTracker.Services;

public class BackupService : BackgroundService
{
    private readonly IssueRepository _repo;
    private readonly ILogger<BackupService> _logger;
    private const int RetentionDays = 14;

    public string BackupsDirectory { get; }
    public DateTime? LastBackupUtc { get; private set; }

    public BackupService(IssueRepository repo, ILogger<BackupService> logger)
    {
        _repo = repo;
        _logger = logger;
        BackupsDirectory = Path.Combine(repo.DataDirectory, "backups");
        Directory.CreateDirectory(BackupsDirectory);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                RunDailyBackupIfNeeded();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SQLite backup failed.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromHours(6), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public void RunDailyBackupIfNeeded()
    {
        var todayFile = Path.Combine(BackupsDirectory, $"issues-{DateTime.Now:yyyy-MM-dd}.db");
        if (!File.Exists(todayFile))
        {
            var sourcePath = Path.Combine(_repo.DataDirectory, "issues.db");
            if (File.Exists(sourcePath))
            {
                using var source = new SqliteConnection($"Data Source={sourcePath};Mode=ReadOnly");
                using var destination = new SqliteConnection($"Data Source={todayFile}");
                source.Open();
                destination.Open();
                source.BackupDatabase(destination);

                LastBackupUtc = DateTime.UtcNow;
                _logger.LogInformation("Created daily SQLite backup: {File}", todayFile);
            }
        }
        else if (LastBackupUtc is null)
        {
            LastBackupUtc = File.GetLastWriteTimeUtc(todayFile);
        }

        PruneOldBackups();
    }

    private void PruneOldBackups()
    {
        var cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
        foreach (var file in Directory.GetFiles(BackupsDirectory, "issues-*.db"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
            catch { /* ignore */ }
        }
    }
}
