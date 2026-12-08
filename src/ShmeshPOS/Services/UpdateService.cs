using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Security;

namespace ShmeshPOS.Services;

/// <summary>Where software updates come from, bound from the "Update" configuration section.</summary>
public class UpdateOptions
{
    public const string SectionName = "Update";

    /// <summary>
    /// Address that answers with the newest release in GitHub's "latest release" format: a tag such as v1.2.0 and
    /// the installer (ShmeshPOS-Setup-*.exe) among its assets.
    /// </summary>
    public string ReleasesUrl { get; set; } = "https://api.github.com/repos/44shimon/ShameshPOS/releases/latest";

    /// <summary>
    /// A register that cannot make backups itself may update when another computer backed up the database within
    /// this many hours.
    /// </summary>
    public int BackupMaxAgeHours { get; set; } = 24;
}

/// <summary>A released version and its installer.</summary>
/// <param name="Sha256">The installer's SHA-256 as published with the release (hex), when the release gives one.</param>
public sealed record UpdateInfo(Version Version, string InstallerName, Uri InstallerUrl, long SizeBytes, string? Sha256);

/// <param name="Latest">The newest release, or null when no release with an installer was found.</param>
public sealed record UpdateCheck(Version Installed, UpdateInfo? Latest)
{
    public bool IsNewer => Latest is not null && Latest.Version > Installed;
}

/// <summary>A downloaded, checked installer, with the backup that was made before it may run.</summary>
/// <param name="Backup">The backup made on this computer, or null when a recent backup by another computer was accepted.</param>
public sealed record PreparedUpdate(UpdateInfo Update, string InstallerPath, BackupInfo? Backup);

/// <summary>Starts the installer. Separate so tests never run a real one.</summary>
public interface IInstallerLauncher
{
    /// <returns>The installer's exit code. On a successful update this never returns: setup closes the POS first.</returns>
    Task<int> RunAsync(string installerPath, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default);
}

public class InstallerLauncher : IInstallerLauncher
{
    public async Task<int> RunAsync(string installerPath, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
    {
        // Through the shell, so Windows asks for an administrator's permission (the installer needs it).
        var start = new ProcessStartInfo(installerPath) { UseShellExecute = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new PosException("The installer could not be started.");
        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode;
    }
}

public interface IUpdateService
{
    Version InstalledVersion { get; }

    /// <summary>Asks the release page for the newest version.</summary>
    Task<UpdateCheck> CheckAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads and checks the installer, then makes the backup. Nothing is installed yet. Throws
    /// <see cref="PosException"/> when the update may not go ahead (sale in progress, bad download, no backup).
    /// </summary>
    Task<PreparedUpdate> PrepareAsync(UpdateInfo update, IProgress<double>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs the installer, which closes the POS, replaces it and starts it again. Returns only when that did not
    /// happen (permission refused, setup cancelled or failed), with the installer's exit code.
    /// </summary>
    Task<int> InstallAsync(PreparedUpdate prepared, CancellationToken cancellationToken = default);
}

/// <summary>
/// In-app software update: an administrator presses the button; the POS never updates itself. The installer is
/// only run after it was downloaded intact and a database backup exists.
/// </summary>
public class UpdateService(
    HttpClient http,
    IBackupService backups,
    IInstallerLauncher launcher,
    IRegisterState register,
    ISessionService session,
    IOptions<UpdateOptions> options,
    TimeProvider clock,
    ILogger<UpdateService> logger) : IUpdateService
{
    public const string InstallerPrefix = "ShmeshPOS-Setup";
    private const long MaxInstallerBytes = 1024L * 1024 * 1024;

    /// <summary>
    /// Unattended upgrade: keeps this register's settings, closes the running POS, and starts it again when done
    /// (RESTARTPOS is read by installer\ShmeshPOS.iss). Errors are still shown by setup.
    /// </summary>
    public static readonly IReadOnlyList<string> InstallerArguments =
        ["/SILENT", "/NOCANCEL", "/CLOSEAPPLICATIONS", "/FORCECLOSEAPPLICATIONS", "/RESTARTPOS=1"];

    public Version InstalledVersion { get; init; } = Normalize(typeof(UpdateService).Assembly.GetName().Version ?? new Version(0, 0, 0));

    /// <summary>Where installers are downloaded to. Old downloads are removed before each new one.</summary>
    public string DownloadFolder { get; init; } = Path.Combine(Path.GetTempPath(), "ShmeshPOS-update");

    public async Task<UpdateCheck> CheckAsync(CancellationToken cancellationToken = default)
    {
        RequireAdmin();
        if (!Uri.TryCreate(options.Value.ReleasesUrl, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps)
            throw new PosException("The update address in the settings file (Update:ReleasesUrl) must start with https://.");

        JsonDocument release;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.UserAgent.ParseAdd("pos-updater");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return new UpdateCheck(InstalledVersion, null); // no release published yet
            response.EnsureSuccessStatusCode();
            release = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Checking for updates failed");
            throw new PosException("Could not check for updates. Check that this computer is connected to the internet and try again.", ex);
        }

        using (release)
        {
            var latest = ParseRelease(release.RootElement);
            logger.LogInformation("Update check: installed {Installed}, newest release {Latest}", InstalledVersion, latest?.Version.ToString() ?? "none");
            return new UpdateCheck(InstalledVersion, latest);
        }
    }

    /// <summary>Reads a release in GitHub's format. Null when it has no usable version or installer.</summary>
    internal static UpdateInfo? ParseRelease(JsonElement release)
    {
        if (release.ValueKind != JsonValueKind.Object) return null;
        if (!release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String) return null;
        if (!Version.TryParse(tag.GetString()!.Trim().TrimStart('v', 'V'), out var version)) return null;
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;

        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
            var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
            if (name is null || url is null) continue;
            if (!name.StartsWith(InstallerPrefix, StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps) continue;

            var size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var bytes) ? bytes : 0;
            string? sha256 = null;
            if (asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String &&
                d.GetString()!.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                sha256 = d.GetString()!["sha256:".Length..].Trim().ToLowerInvariant();
            return new UpdateInfo(Normalize(version), name, address, size, sha256);
        }
        return null;
    }

    public async Task<PreparedUpdate> PrepareAsync(UpdateInfo update, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var admin = RequireAdmin();
        if (update.Version <= InstalledVersion)
            throw new PosException("This register already has that version or a newer one.");
        if (register.SaleInProgress)
            throw new PosException("There is a sale in progress on this register. Finish, hold or clear it, then update.");

        var path = await DownloadAsync(update, progress, cancellationToken);

        BackupInfo? backup = null;
        if (backups.CanBackupHere)
        {
            backup = await backups.BackupBeforeAsync("the software update", cancellationToken);
        }
        else
        {
            // A register without the database tools: the main computer must have backed up recently.
            var hours = Math.Max(1, options.Value.BackupMaxAgeHours);
            var last = await backups.LastRecordedBackupUtcAsync(cancellationToken);
            if (last is null || last < clock.GetUtcNow().UtcDateTime.AddHours(-hours))
                throw new PosException($"This register cannot make backups itself, and no backup was made in the last {hours} hours. " +
                                       "Update the main computer first (it makes the backup), or press Back Up Now there, then update this register.");
            logger.LogInformation("Update on a register without backup tools: using the backup recorded at {BackupUtc:u}", last);
        }

        logger.LogInformation("Admin {AdminId} prepared the update {Installed} → {Version}: installer {Installer}, backup {Backup}",
            admin.Id, InstalledVersion, update.Version, path, backup?.Path ?? "made by another computer");
        return new PreparedUpdate(update, path, backup);
    }

    private async Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (update.SizeBytes is <= 0 or > MaxInstallerBytes)
            throw new PosException("The update's installer has an unexpected size. The update was not downloaded.");

        var path = Path.Combine(DownloadFolder, update.InstallerName);
        try
        {
            if (Directory.Exists(DownloadFolder)) Directory.Delete(DownloadFolder, recursive: true);
            Directory.CreateDirectory(DownloadFolder);

            using var request = new HttpRequestMessage(HttpMethod.Get, update.InstallerUrl);
            request.Headers.UserAgent.ParseAdd("pos-updater");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += read;
                    if (total > update.SizeBytes) break; // more than the release says: not the file we were promised
                    sha.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    progress?.Report((double)total / update.SizeBytes);
                }
            }

            var hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (total != update.SizeBytes || (update.Sha256 is not null && hash != update.Sha256))
            {
                File.Delete(path);
                logger.LogError("Downloaded installer {Installer} failed its check: {Bytes} bytes (expected {Expected}), SHA-256 {Hash} (expected {ExpectedHash})",
                    update.InstallerName, total, update.SizeBytes, hash, update.Sha256 ?? "not published");
                throw new PosException("The downloaded update is not the file that was released, so it was deleted. Try again later.");
            }
            if (update.Sha256 is null)
                logger.LogWarning("The release gives no SHA-256 for {Installer}; only its size was checked (SHA-256 {Hash})", update.InstallerName, hash);
            return path;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
                                       || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogError(ex, "Downloading the update {Version} failed", update.Version);
            throw new PosException("The update could not be downloaded. Check the internet connection and try again.", ex);
        }
    }

    public async Task<int> InstallAsync(PreparedUpdate prepared, CancellationToken cancellationToken = default)
    {
        var admin = RequireAdmin();
        if (register.SaleInProgress)
            throw new PosException("There is a sale in progress on this register. Finish, hold or clear it, then update.");
        if (!File.Exists(prepared.InstallerPath))
            throw new PosException("The downloaded update is no longer there. Check for updates again.");

        logger.LogInformation("Admin {AdminId} is starting the installer for {Version}", admin.Id, prepared.Update.Version);
        int exitCode;
        try
        {
            exitCode = await launcher.RunAsync(prepared.InstallerPath, InstallerArguments, cancellationToken);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // 1223: the administrator-permission prompt was cancelled.
            logger.LogWarning(ex, "The installer for {Version} was not started", prepared.Update.Version);
            return ex.NativeErrorCode == 0 ? -1 : ex.NativeErrorCode;
        }
        logger.LogWarning("The installer for {Version} ended with code {ExitCode} while the POS was still running", prepared.Update.Version, exitCode);
        return exitCode;
    }

    private Models.User RequireAdmin()
    {
        if (session.CurrentUser is not { } user || !session.HasPermission(Permission.ManageSettings))
            throw new PosException("You are not allowed to update the software.");
        return user;
    }

    /// <summary>Three parts (1.2.0), so a release tag and the program's own four-part version compare as equal.</summary>
    private static Version Normalize(Version version) => new(version.Major, version.Minor, Math.Max(0, version.Build));
}
