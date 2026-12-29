using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShmeshPOS.Infrastructure;

namespace ShmeshPOS.Services;

/// <summary>Where feedback written in the POS is sent, bound from the "Feedback" configuration section.</summary>
public class FeedbackOptions
{
    public const string SectionName = "Feedback";

    /// <summary>
    /// The address built into this version: the web app of the Google Sheet that collects feedback from every
    /// store (see scripts\feedback-sheet). While it is empty, Send Feedback is not offered.
    /// </summary>
    public const string DefaultUrl =
        "https://script.google.com/macros/s/AKfycby_pptKoxNJpkOk0FFRc5yA1IX1V_T-XqBLvhThOHAwRYXXcmldgLFsw3MrrL-zPtSTpg/exec";

    /// <summary>
    /// Address that takes one feedback as a JSON POST and answers {"ok":true}. Must start with https://.
    /// A register's settings file can name another one.
    /// </summary>
    public string Url { get; set; } = DefaultUrl;

    /// <summary>How long one attempt to send may take.</summary>
    public int TimeoutSeconds { get; set; } = 20;

    /// <summary>How often feedback that could not be sent is tried again while the POS is running.</summary>
    public int RetryMinutes { get; set; } = 15;

    /// <summary>How long after the POS starts the first of those tries is made, so that start-up is not slowed down.</summary>
    public int StartDelaySeconds { get; set; } = 60;
}

public enum FeedbackKind
{
    Problem,
    Idea,
    Other,
}

/// <summary>What keeps a phone number from being accepted on the feedback form.</summary>
public enum PhoneFault
{
    /// <summary>Nothing: it can be a real phone number.</summary>
    None,

    /// <summary>Nothing was entered.</summary>
    Missing,

    /// <summary>Too few digits: the area code (or the rest of the number) is not there yet.</summary>
    Incomplete,

    /// <summary>Something other than a phone number was entered, or words were written after it.</summary>
    NotANumber,

    /// <summary>Enough digits, but no telephone has this number (1212121212, 000-000-0000, 222-222-2222).</summary>
    NotReal,
}

/// <summary>
/// One feedback as it is kept on the register until it is sent, and as it is sent. Nothing about sales,
/// customers or cards is part of it.
/// </summary>
/// <param name="Id">Made up on the register. The sheet ignores an id it already has, so sending twice adds one row.</param>
public sealed record FeedbackItem(
    string Id, DateTime WrittenUtc, string Store, string Register, string User, string Version, string Kind, string Message, string Phone, string Email);

public interface IFeedbackService
{
    /// <summary>An address to send feedback to is set. When false, the POS does not offer Send Feedback.</summary>
    bool IsAvailable { get; }

    /// <summary>Feedback written on this register (by this Windows account) that has not been sent yet.</summary>
    int WaitingCount { get; }

    /// <summary>
    /// Keeps the feedback on this register, then tries to send it. The writer's phone number and e-mail address
    /// are both required. Throws <see cref="PosException"/> when it cannot be accepted (nothing written, too
    /// long, no phone number or e-mail address) or could not be kept.
    /// </summary>
    /// <returns>True when it was sent now; false when it is kept and will be sent later by itself.</returns>
    Task<bool> SubmitAsync(FeedbackKind kind, string message, string phone, string email, CancellationToken cancellationToken = default);

    /// <summary>Tries to send everything that is waiting, oldest first.</summary>
    /// <returns>How many were sent.</returns>
    Task<int> SendWaitingAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Feedback from the people who use the POS, collected in one Google Sheet. Each feedback is written to a file
/// in <paramref name="outboxDirectory"/> first and deleted once the sheet has confirmed it, so nothing is lost
/// while the internet connection is down.
/// </summary>
public partial class FeedbackService(
    HttpClient http,
    ISessionService session,
    ISettingsService settings,
    IOptions<PosOptions> pos,
    IOptions<FeedbackOptions> options,
    TimeProvider clock,
    ILogger<FeedbackService> logger,
    string outboxDirectory,
    IStoreRegistrationService? store = null) : IFeedbackService
{
    public const int MaxMessageLength = 2000;
    public const int MaxPhoneLength = 30;
    public const int MaxEmailLength = 100;

    /// <summary>More than this waiting means nothing is getting through; new feedback is then refused, not piled up.</summary>
    public const int MaxWaiting = 100;

    /// <summary>The name the sheet's script checks for, so that stray requests to its address are not written down.</summary>
    public const string AppName = "ShmeshPOS";

    private const string DefaultStoreName = "Shmesh POS";
    private const int MaxNameLength = 100;
    private static readonly JsonSerializerOptions FileFormat = new() { WriteIndented = true };

    /// <summary>One request at a time: a feedback being sent by the screen is never also sent by the background retry.</summary>
    private readonly SemaphoreSlim _sending = new(1, 1);

    private enum Outcome
    {
        /// <summary>The sheet has it.</summary>
        Sent,

        /// <summary>The sheet answered that it will never take this one; it is not tried again.</summary>
        Refused,

        /// <summary>Not sent this time (no connection, no answer, not the sheet's answer); it is tried again later.</summary>
        NotNow,

        /// <summary>No longer waiting: the other sender (the screen, or the background retry) dealt with it meanwhile.</summary>
        Gone,
    }

    /// <summary>The address to send to, or null when none (or not a safe one) is set.</summary>
    private Uri? Address =>
        Uri.TryCreate(options.Value.Url?.Trim(), UriKind.Absolute, out var address)
        && (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback))
            ? address
            : null;

    public bool IsAvailable => Address is not null;

    public int WaitingCount => WaitingFiles().Count;

    public async Task<bool> SubmitAsync(FeedbackKind kind, string message, string phone, string email, CancellationToken cancellationToken = default)
    {
        var user = session.CurrentUser ?? throw new PosException("Log in to send feedback.");
        var sheet = Address ?? throw new PosException("Sending feedback is not set up in this version of Shmesh POS.");

        var text = TidyMessage(message);
        if (text.Length == 0)
            throw new PosException("Write your feedback first.");
        if (text.Length > MaxMessageLength)
            throw new PosException($"The message is too long: {text.Length:N0} characters, and the most is {MaxMessageLength:N0}. Shorten it, or send it in two parts.");
        // Both are a must: feedback that cannot be answered is not taken.
        var number = Tidy(phone, keepLines: false);
        switch (CheckPhone(number))
        {
            case PhoneFault.Missing:
                throw new PosException("Enter your phone number.");
            case PhoneFault.Incomplete:
                throw new PosException("The phone number does not look complete. Enter it with the area code, for example 718-555-0100.");
            case PhoneFault.NotANumber:
                throw new PosException("Enter only the phone number, for example 718-555-0100. An extension can follow it, as in x12.");
            case PhoneFault.NotReal:
                throw new PosException("That phone number cannot be a real one. Enter the number you can be reached at, with the area code.\n" +
                                       "For a number outside the US, start with + and the country code.");
        }
        var address = Tidy(email, keepLines: false);
        if (address.Length == 0)
            throw new PosException("Enter your e-mail address.");
        if (!IsEmail(address))
            throw new PosException("The e-mail address does not look right. It should look like name@example.com.");

        var waiting = WaitingCount;
        if (waiting >= MaxWaiting)
            throw new PosException($"Feedback from this register is not getting through: {waiting} are still waiting to be sent.\n" +
                                   "Check the internet connection and try again later.");

        var item = new FeedbackItem(
            Guid.NewGuid().ToString("N"), clock.GetUtcNow().UtcDateTime, await StoreNameAsync(cancellationToken),
            Cut(pos.Value.TerminalName), Cut(user.DisplayName), Version, kind.ToString(), text, number, address);

        var path = Keep(item);
        // The words themselves are not logged: the log is for what the POS did, not for what people wrote.
        logger.LogInformation("Feedback {Id} ({Kind}, {Length} characters) written by user {UserId} on {Register}",
            item.Id, item.Kind, item.Message.Length, user.Id, item.Register);

        var outcome = await SendAsync(path, sheet, cancellationToken);
        if (outcome == Outcome.Refused)
            throw new PosException("The feedback sheet did not accept this feedback, so it was not sent. Check what you wrote and try again.");
        // Gone: the background retry picked the file up in the same moment and has sent it.
        return outcome is Outcome.Sent or Outcome.Gone;
    }

    public async Task<int> SendWaitingAsync(CancellationToken cancellationToken = default)
    {
        if (Address is not { } address) return 0;

        var sent = 0;
        foreach (var path in WaitingFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var outcome = await SendAsync(path, address, cancellationToken);
            if (outcome == Outcome.Sent) sent++;
            // No connection, or the sheet is not answering: the others would fare no better right now.
            if (outcome == Outcome.NotNow) break;
        }
        if (sent > 0)
            logger.LogInformation("Sent {Count} feedback that had been waiting; {Waiting} still waiting", sent, WaitingCount);
        return sent;
    }

    /// <summary>Oldest first: the file name starts with the time it was written.</summary>
    private List<string> WaitingFiles()
    {
        try
        {
            return Directory.Exists(outboxDirectory)
                ? [.. Directory.EnumerateFiles(outboxDirectory, "*.json").OrderBy(Path.GetFileName, StringComparer.Ordinal)]
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not look in the feedback folder {Folder}", outboxDirectory);
            return [];
        }
    }

    /// <summary>Writes the feedback to its file. A half-written file is never left under the name that is sent.</summary>
    private string Keep(FeedbackItem item)
    {
        // The same digits whatever calendar and language Windows is set to: the name is what puts the oldest first.
        var path = Path.Combine(outboxDirectory, $"{item.WrittenUtc.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture)}-{item.Id}.json");
        try
        {
            Directory.CreateDirectory(outboxDirectory);
            var partial = path + ".partial";
            File.WriteAllText(partial, JsonSerializer.Serialize(item, FileFormat), new UTF8Encoding(false));
            File.Move(partial, path, overwrite: true);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Could not keep feedback {Id} in {Folder}", item.Id, outboxDirectory);
            throw new PosException("Your feedback could not be saved on this register, so it was not sent. Please try again.", ex);
        }
    }

    private async Task<Outcome> SendAsync(string path, Uri address, CancellationToken cancellationToken)
    {
        await _sending.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(path)) return Outcome.Gone;

            FeedbackItem? item;
            try
            {
                item = JsonSerializer.Deserialize<FeedbackItem>(await File.ReadAllTextAsync(path, cancellationToken));
            }
            catch (JsonException ex)
            {
                item = null;
                logger.LogError(ex, "The feedback file {File} cannot be read", path);
            }
            if (item is null || string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Message))
            {
                // Kept under another name for whoever looks into it; it must not block the feedback behind it.
                File.Move(path, path + ".unreadable", overwrite: true);
                return Outcome.Refused;
            }

            var outcome = await PostAsync(address, item, cancellationToken);
            if (outcome != Outcome.NotNow)
                File.Delete(path);
            return outcome;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "The feedback file {File} could not be read or removed", path);
            return Outcome.NotNow;
        }
        finally
        {
            _sending.Release();
        }
    }

    private async Task<Outcome> PostAsync(Uri address, FeedbackItem item, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["app"] = AppName,
            ["id"] = item.Id,
            ["written"] = DateTime.SpecifyKind(item.WrittenUtc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["store"] = item.Store,
            ["register"] = item.Register,
            ["user"] = item.User,
            ["version"] = item.Version,
            ["kind"] = item.Kind,
            ["message"] = item.Message,
            ["phone"] = item.Phone ?? "",
            ["email"] = item.Email ?? "",
        });

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.TimeoutSeconds, 5, 120)));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.UserAgent.ParseAdd("ShmeshPOS-feedback");
            // A Google Apps Script web app answers a POST with a redirect to the page that holds its answer;
            // HttpClient follows it by itself.
            using var response = await http.SendAsync(request, timeout.Token);
            var answer = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Feedback {Id} was not taken: the sheet's address answered {Status}", item.Id, (int)response.StatusCode);
                return Outcome.NotNow;
            }
            return Read(answer, item.Id);
        }
        catch (HttpRequestException ex)
        {
            // The ordinary case of a register that is offline: it is sent later.
            logger.LogInformation("Feedback {Id} could not be sent now ({Reason}); it is kept and tried again", item.Id, ex.Message);
            return Outcome.NotNow;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Feedback {Id} could not be sent now (no answer in time); it is kept and tried again", item.Id);
            return Outcome.NotNow;
        }
    }

    /// <summary>
    /// Only the sheet's own answer counts: {"ok":true}. A sign-in page or an error page (which also arrive as
    /// "200 OK") mean the feedback is not in the sheet, so it is kept.
    /// </summary>
    private Outcome Read(string answer, string id)
    {
        try
        {
            using var json = JsonDocument.Parse(answer);
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("ok", out var ok))
            {
                if (ok.ValueKind == JsonValueKind.True) return Outcome.Sent;
                var reason = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? error.GetString() : "no reason given";
                var again = !root.TryGetProperty("retry", out var retry) || retry.ValueKind != JsonValueKind.False;
                logger.LogWarning("Feedback {Id} was not taken by the sheet: {Reason} (tried again later: {Again})", id, reason, again);
                return again ? Outcome.NotNow : Outcome.Refused;
            }
        }
        catch (JsonException)
        {
            // Not JSON at all: handled below.
        }
        logger.LogWarning("Feedback {Id} was not taken: the address did not give the feedback sheet's answer. " +
                          "Check Feedback:Url, and that the sheet's web app is deployed for \"Anyone\"", id);
        return Outcome.NotNow;
    }

    /// <summary>
    /// The name the store registered. A store that has not registered yet: the name it prints on its receipts,
    /// or the one in this register's settings file.
    /// </summary>
    private async Task<string> StoreNameAsync(CancellationToken cancellationToken)
    {
        if (store?.Current is { Name.Length: > 0 } registered) return Cut(registered.Name);

        var fromReceipt = "";
        try
        {
            var receipt = await settings.GetReceiptSettingsAsync(cancellationToken);
            fromReceipt = receipt.Header.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line)) ?? "";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the store name for feedback; using the one in the settings file");
        }

        var names = new[] { fromReceipt, pos.Value.StoreName }.Select(n => Tidy(n, keepLines: false)).Where(n => n.Length > 0).ToList();
        return Cut(names.FirstOrDefault(n => !n.Equals(DefaultStoreName, StringComparison.OrdinalIgnoreCase)) ?? names.FirstOrDefault() ?? DefaultStoreName);
    }

    private static string Version => typeof(FeedbackService).Assembly.GetName().Version?.ToString(3) ?? "0";

    private static string Cut(string? text)
    {
        var tidy = Tidy(text, keepLines: false);
        return tidy.Length > MaxNameLength ? tidy[..MaxNameLength] : tidy;
    }

    /// <summary>The message as it is sent: trimmed, line breaks kept. Its length is what <see cref="MaxMessageLength"/> limits.</summary>
    public static string TidyMessage(string? message) => Tidy(message, keepLines: true);

    /// <summary>A number that can be a real phone number. See <see cref="CheckPhone"/>.</summary>
    public static bool IsPhone(string? phone) => CheckPhone(phone) == PhoneFault.None;

    /// <summary>
    /// What is wrong with a phone number, if anything. Whether anyone answers there is not something the POS can
    /// know; what it can tell is that a number is one no telephone has.
    /// <list type="bullet">
    /// <item>Only the number: digits with the usual signs between them (spaces - ( ) .), a + in front for
    /// another country, and an extension after it (x12, ext. 12, #12).</item>
    /// <item>Without a +, it is a US number (the North American plan, which Canada shares): ten digits, or
    /// eleven that start with 1. The area code and the three digits after it each start with 2 to 9, the area
    /// code is not one of the short service numbers (211 ... 911), and the ten digits are not one digit, or
    /// one pair of digits, over and over.</item>
    /// <item>With a +, it is a country code and number of 8 to 15 digits that does not start with 0; after +1
    /// the US rules apply.</item>
    /// </list>
    /// </summary>
    public static PhoneFault CheckPhone(string? phone)
    {
        var number = Tidy(phone, keepLines: false);
        if (number.Length == 0) return PhoneFault.Missing;
        if (number.Length > MaxPhoneLength) return PhoneFault.NotANumber;
        var shape = PhoneShape().Match(number);
        if (!shape.Success) return PhoneFault.NotANumber;

        var main = shape.Groups["number"].Value;
        var digits = string.Concat(main.Where(char.IsAsciiDigit));
        if (digits.Length == 0) return PhoneFault.NotANumber;

        if (main[0] == '+')
        {
            var northAmerican = digits[0] == '1';
            if (digits.Length < (northAmerican ? 11 : 8)) return PhoneFault.Incomplete;
            if (digits.Length > 15 || digits[0] == '0' || digits.All(d => d == digits[0])) return PhoneFault.NotReal;
            return !northAmerican || IsNorthAmerican(digits.AsSpan(1)) ? PhoneFault.None : PhoneFault.NotReal;
        }

        if (digits.Length < 10) return PhoneFault.Incomplete;
        var ten = digits.Length == 11 && digits[0] == '1' ? digits.AsSpan(1) : digits.AsSpan();
        return IsNorthAmerican(ten) ? PhoneFault.None : PhoneFault.NotReal;
    }

    /// <summary>Ten digits that the North American numbering plan could give to a telephone.</summary>
    private static bool IsNorthAmerican(ReadOnlySpan<char> digits)
    {
        if (digits.Length != 10) return false;
        // An area code and an exchange never start with 0 or 1, and 211 ... 911 are services, not area codes.
        if (digits[0] < '2' || digits[3] < '2') return false;
        if (digits[1] == '1' && digits[2] == '1') return false;
        // 2222222222 and 2323232323: what is typed to get past the form, not a number to call back.
        for (var i = 2; i < digits.Length; i++)
            if (digits[i] != digits[i - 2]) return true;
        return false;
    }

    /// <summary>The number itself (a + only in front), then an extension if there is one.</summary>
    [GeneratedRegex(@"^(?<number>\+?[0-9 \-().]+?) *(?:(?:x|ext\.?|#) *[0-9]{1,6})?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PhoneShape();

    /// <summary>Shaped like an e-mail address: something, @, and a name with a dot in it. No spaces.</summary>
    public static bool IsEmail(string? email)
    {
        var address = Tidy(email, keepLines: false);
        return address.Length is > 0 and <= MaxEmailLength && EmailShape().IsMatch(address);
    }

    [GeneratedRegex(@"^[^@\s]+@[^@\s.]+(\.[^@\s.]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex EmailShape();

    /// <summary>Trimmed, with control characters removed; line breaks are kept only where asked.</summary>
    internal static string Tidy(string? text, bool keepLines)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.ReplaceLineEndings("\n"))
        {
            if (c == '\n') builder.Append(keepLines ? '\n' : ' ');
            else if (c == '\t') builder.Append(' ');
            else if (!char.IsControl(c)) builder.Append(c);
        }
        return builder.ToString().Trim();
    }
}

/// <summary>While the POS is running, tries again to send feedback that could not be sent when it was written.</summary>
public class FeedbackSender(IFeedbackService feedback, IOptions<FeedbackOptions> options, ILogger<FeedbackSender> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!feedback.IsAvailable) return;

        // Let the register start up first.
        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(options.Value.StartDelaySeconds, 0, 3600)), stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Clamp(options.Value.RetryMinutes, 1, 24 * 60)));
        do
        {
            try
            {
                if (feedback.WaitingCount > 0)
                    await feedback.SendWaitingAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // Logged; the next round tries again.
                logger.LogError(ex, "Sending the feedback that is waiting failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
