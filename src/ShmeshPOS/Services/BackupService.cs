using System.Diagnostics;
using System.Globalization;
using System.IO;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using ShmeshPOS.Data;
using ShmeshPOS.Models;
using ShmeshPOS.Security;

namespace ShmeshPOS.Services;

/// <summary>Database backup settings, bound from the "Backup" configuration section (per machine).</summary>
public class BackupOptions
{
    public const string SectionName = "Backup";

    /// <summary>Take an automatic backup once a day on this machine.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Where backups are written. Default: %ProgramData%\ShmeshPOS\backups.</summary>
    public string Folder { get; set; } = "";

    /// <summary>Backups older than this are deleted after a successful backup.</summary>
    public int KeepDays { get; set; } = 30;

    /// <summary>Full path to pg_dump.exe. Default: the newest one under C:\Program Files\PostgreSQL, or PATH.</summary>
    public string PgDumpPath { get; set; } = "";

    public string ResolvedFolder => string.IsNullOrWhiteSpace(Folder) ? Path.Combine(App.DataDirectory, "backups") : Folder;
}

public sealed record BackupInfo(string Path, DateTime Time, long SizeBytes);

public interface IBackupService
{
    /// <summary>Newest backup in the backup folder, if any.</summary>
    BackupInfo? LastBackup();

    string Folder { get; }

    /// <summary>Runs pg_dump now. Throws <see cref="PosException"/> with a readable reason on failure.</summary>
    Task<BackupInfo> BackupNowAsync(CancellationToken cancellationToken = default);

    /// <summary>Whether this computer has the PostgreSQL tools a backup needs (normally only the main computer).</summary>
    bool CanBackupHere { get; }

    /// <summary>
    /// Makes a backup before a change that touches many records or the whole system (a bulk update, a software
    /// update). The caller checks the permission for the change itself. Throws <see cref="PosException"/> when no
    /// backup could be made: the change must then not go ahead.
    /// </summary>
    /// <param name="what">The change, as it reads after "before", e.g. "the bulk product update".</param>
    Task<BackupInfo> BackupBeforeAsync(string what, CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes a backup before a new version changes the database at start-up, when nobody is signed in yet. Throws
    /// <see cref="PosException"/> when no backup could be made: the database must then be left as it is.
    /// </summary>
    Task<BackupInfo> BackupBeforeMigrationAsync(CancellationToken cancellationToken = default);

    /// <summary>When any computer last backed up the shared database (kept in the database itself), if ever.</summary>
    Task<DateTime?> LastRecordedBackupUtcAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Full backups with PostgreSQL's own pg_dump (custom format, restorable with pg_restore). The password is
/// passed to pg_dump through its environment, never on the command line or in a file.
/// </summary>
public class BackupService(
    IConfiguration configuration,
    IDbContextFactory<PosDbContext> dbFactory,
    IOptions<BackupOptions> options,
    ISessionService session,
    TimeProvider clock,
    ILogger<BackupService> logger) : IBackupService
{
    public const string FilePrefix = "shmesh_pos_";

    /// <summary>Store setting holding the UTC time of the newest backup made by any computer.</summary>
    public const string LastBackupKey = "backup.last_utc";
    private readonly SemaphoreSlim _running = new(1, 1);

    public string Folder => options.Value.ResolvedFolder;

    public BackupInfo? LastBackup()
    {
        if (!Directory.Exists(Folder)) return null;
        return new DirectoryInfo(Folder).GetFiles($"{FilePrefix}*.backup")
            .Where(f => f.Length > 0)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new BackupInfo(f.FullName, f.LastWriteTime, f.Length))
            .FirstOrDefault();
    }

    /// <summary>Manual backups need the settings permission; the daily scheduler runs without a user.</summary>
    public Task<BackupInfo> BackupNowAsync(CancellationToken cancellationToken = default)
    {
        if (!session.HasPermission(Permission.ManageSettings))
            throw new PosException("You are not allowed to run backups.");
        return RunAsync("manual", cancellationToken);
    }

    public bool CanBackupHere => FindPgDump() is not null;

    public Task<BackupInfo> BackupBeforeAsync(string what, CancellationToken cancellationToken = default)
    {
        if (session.CurrentUser is null)
            throw new PosException("Sign in first.");
        if (!CanBackupHere)
            throw new PosException($"A backup must be made before {what}, but this computer cannot make one: " +
                                   "the database tools are only on the main computer. Do this on the main computer.");
        return RunAsync($"before {what}", cancellationToken);
    }

    public Task<BackupInfo> BackupBeforeMigrationAsync(CancellationToken cancellationToken = default)
    {
        if (!CanBackupHere)
            throw new PosException("This computer cannot make a backup: the database tools are only on the main computer.");
        return RunAsync("before the database update", cancellationToken);
    }

    public async Task<DateTime?> LastRecordedBackupUtcAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var value = await db.StoreSettings.AsNoTracking().Where(s => s.Key == LastBackupKey).Select(s => s.Value)
            .FirstOrDefaultAsync(cancellationToken);
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)
            ? time.ToUniversalTime()
            : null;
    }

    /// <summary>Notes the backup in the database so registers that cannot back up know one exists.</summary>
    private async Task RecordAsync(CancellationToken cancellationToken)
    {
        try
        {
            var now = clock.GetUtcNow().UtcDateTime;
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var setting = await db.StoreSettings.FirstOrDefaultAsync(s => s.Key == LastBackupKey, cancellationToken);
            if (setting is null)
            {
                setting = new StoreSetting { Key = LastBackupKey, Value = "" };
                db.StoreSettings.Add(setting);
            }
            setting.Value = now.ToString("O", CultureInfo.InvariantCulture);
            setting.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The backup file itself is fine; only the note for other registers is missing.
            logger.LogWarning(ex, "The backup was made but could not be recorded in the database");
        }
    }

    internal async Task<BackupInfo> RunAsync(string reason, CancellationToken cancellationToken)
    {
        if (!await _running.WaitAsync(0, cancellationToken))
            throw new PosException("A backup is already running.");
        try
        {
            var pgDump = FindPgDump()
                ?? throw new PosException("pg_dump.exe was not found. Install the PostgreSQL command-line tools on this computer, or set Backup:PgDumpPath.");
            var connection = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString(DbConfigurator.ConnectionStringName));

            Directory.CreateDirectory(Folder);
            var stamp = clock.GetLocalNow().ToString("yyyyMMdd_HHmmss");
            var file = Path.Combine(Folder, $"{FilePrefix}{stamp}.backup");
            // Two backups in the same second (e.g. a manual one, then one before an update) keep both files.
            for (var n = 2; File.Exists(file); n++)
                file = Path.Combine(Folder, $"{FilePrefix}{stamp}_{n}.backup");
            var partial = file + ".partial";

            var start = new ProcessStartInfo(pgDump)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var arg in new[]
            {
                "--host", connection.Host ?? "localhost",
                "--port", connection.Port.ToString(),
                "--username", connection.Username ?? "",
                "--dbname", connection.Database ?? "",
                "--format", "custom",
                "--no-password",
                "--file", partial,
            })
            {
                start.ArgumentList.Add(arg);
            }
            if (!string.IsNullOrEmpty(connection.Password))
                start.Environment["PGPASSWORD"] = connection.Password;

            var watch = Stopwatch.StartNew();
            using var process = Process.Start(start) ?? throw new PosException("pg_dump could not be started.");
            // Drain both pipes so pg_dump can never block on a full output buffer.
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(15));
                try
                {
                    await process.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                    File.Delete(partial);
                    throw new PosException("The backup took too long and was stopped.");
                }
            }
            await stdoutTask;
            var stderr = (await stderrTask).Trim();

            if (process.ExitCode != 0 || !File.Exists(partial) || new FileInfo(partial).Length == 0)
            {
                if (File.Exists(partial)) File.Delete(partial);
                logger.LogError("Backup ({Reason}) failed with exit code {ExitCode}: {Error}", reason, process.ExitCode, stderr);
                throw new PosException("The backup failed. See the log for details.");
            }

            File.Move(partial, file);
            var info = new FileInfo(file);
            logger.LogInformation("Backup ({Reason}) written to {File}: {Size:N0} bytes in {Seconds:0.0}s",
                reason, file, info.Length, watch.Elapsed.TotalSeconds);
            DeleteOldBackups();
            await RecordAsync(cancellationToken);
            return new BackupInfo(file, info.LastWriteTime, info.Length);
        }
        finally
        {
            _running.Release();
        }
    }

    /// <summary>
    /// Tidying up only. It runs after the new backup is safely written, so nothing that goes wrong here (a read-only
    /// file, a folder that refuses deletes) may turn that backup into a failure: it is logged and left.
    /// </summary>
    internal void DeleteOldBackups()
    {
        var keepDays = Math.Max(1, options.Value.KeepDays);
        var cutoff = clock.GetUtcNow().UtcDateTime.AddDays(-keepDays);
        List<FileInfo> expired;
        try
        {
            expired = new DirectoryInfo(Folder).GetFiles($"{FilePrefix}*.backup").Where(f => f.LastWriteTimeUtc < cutoff).ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not look for old backups in {Folder}", Folder);
            return;
        }

        foreach (var old in expired)
        {
            try
            {
                old.Delete();
                logger.LogInformation("Deleted old backup {File}", old.Name);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not delete old backup {File}", old.Name);
            }
        }
    }

    /// <summary>
    /// Configured path, else the PostgreSQL bundled by the installer (database server computers), else the newest
    /// PostgreSQL install's pg_dump, else pg_dump on PATH.
    /// </summary>
    public string? FindPgDump()
    {
        if (!string.IsNullOrWhiteSpace(options.Value.PgDumpPath))
            return File.Exists(options.Value.PgDumpPath) ? options.Value.PgDumpPath : null;

        var bundled = Path.Combine(AppContext.BaseDirectory, "pgsql", "bin", "pg_dump.exe");
        if (File.Exists(bundled)) return bundled;

        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PostgreSQL");
        if (Directory.Exists(root))
        {
            var newest = Directory.GetDirectories(root)
                .Select(d => (Dir: d, Version: int.TryParse(Path.GetFileName(d).Split('.')[0], out var v) ? v : 0))
                .OrderByDescending(d => d.Version)
                .Select(d => Path.Combine(d.Dir, "bin", "pg_dump.exe"))
                .FirstOrDefault(File.Exists);
            if (newest is not null) return newest;
        }

        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, "pg_dump.exe"))
            .FirstOrDefault(File.Exists);
    }
}

/// <summary>Takes one automatic backup per day while the POS is running on this machine.</summary>
public class DailyBackupScheduler(BackupService backups, IOptions<BackupOptions> options, ILogger<DailyBackupScheduler> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("Automatic backups are turned off on this machine");
            return;
        }

        // Registers normally have no PostgreSQL tools; backups are made on the machine that does (usually the
        // server). Say so once instead of logging a failure every hour.
        if (backups.FindPgDump() is null)
        {
            logger.LogWarning("Automatic backups are off on this machine: pg_dump.exe was not found. Install the PostgreSQL " +
                              "command-line tools or set Backup:PgDumpPath to back up from here, or set Backup:Enabled to false");
            return;
        }

        // Let the register start up (and apply migrations) before the first check.
        await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            var last = backups.LastBackup();
            if (last is null || last.Time < DateTime.Now.AddHours(-24))
            {
                try
                {
                    await backups.RunAsync("daily", stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // Logged; the next hourly check tries again.
                    logger.LogError(ex, "Automatic backup failed");
                }
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
