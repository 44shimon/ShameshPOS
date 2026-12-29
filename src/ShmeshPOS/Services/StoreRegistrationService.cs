using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShmeshPOS.Data;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Models;
using ShmeshPOS.Security;

namespace ShmeshPOS.Services;

/// <summary>Where a store's registration is sent, bound from the "Registration" configuration section.</summary>
public class RegistrationOptions
{
    public const string SectionName = "Registration";

    /// <summary>
    /// Address that takes a registration as a JSON POST and answers {"ok":true,"registered":true}. It is the same
    /// web app that collects feedback (see scripts\feedback-sheet). Must start with https://. Set it to "" in a
    /// computer's settings file to turn registration off there: nothing is asked and nothing is sent.
    /// </summary>
    public string Url { get; set; } = FeedbackOptions.DefaultUrl;

    /// <summary>How long one attempt to send may take.</summary>
    public int TimeoutSeconds { get; set; } = 20;

    /// <summary>How often a registration that has not reached the sheet is tried again, and changed details are looked for.</summary>
    public int RetryMinutes { get; set; } = 30;

    /// <summary>How long after the POS starts the registration is sent, so that start-up is not slowed down.</summary>
    public int StartDelaySeconds { get; set; } = 30;

    /// <summary>
    /// Not set: the store is registered by whichever of its computers asks first, and the database remembers
    /// which one that was. True: this computer takes that over (after the registering computer was replaced,
    /// say). False: this computer never asks for the store's details and never sends them.
    /// </summary>
    public bool? Server { get; set; }
}

/// <summary>The store's own details: entered once, kept in the database, used by every register.</summary>
/// <param name="Address">One to three lines.</param>
public sealed record StoreInfo(string Name, string Address, string Phone, string Email, string Contact)
{
    public const int MaxNameLength = 100;
    public const int MaxAddressLength = 200;
    public const int MaxAddressLines = 3;

    /// <summary>A line of the address is printed on receipts as it is, so it is no longer than a receipt line may be.</summary>
    public const int MaxAddressLineLength = 100;
    public const int MaxContactLength = 100;

    /// <summary>The name the POS carries until a store gives its own.</summary>
    public const string PlaceholderName = "Shmesh POS";

    public static StoreInfo Empty { get; } = new("", "", "", "", "");

    public IReadOnlyList<string> AddressLines => Address.Length == 0 ? [] : Address.Split('\n');

    /// <summary>The address on one line, as it is sent.</summary>
    public string AddressOnOneLine => string.Join(", ", AddressLines);

    /// <summary>As it is kept: trimmed, no stray characters, empty address lines dropped.</summary>
    public StoreInfo Tidy() => new(
        FeedbackService.Tidy(Name, keepLines: false),
        string.Join("\n", FeedbackService.Tidy(Address, keepLines: true).Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0)),
        FeedbackService.Tidy(Phone, keepLines: false),
        FeedbackService.Tidy(Email, keepLines: false),
        FeedbackService.Tidy(Contact, keepLines: false));

    /// <summary>What is still missing or wrong, each as the end of "Still needed: ...". Empty when the details can be saved.</summary>
    public IReadOnlyList<string> Missing()
    {
        var tidy = Tidy();
        var missing = new List<string>();

        if (tidy.Name.Length == 0) missing.Add("the store's name");
        else if (tidy.Name.Equals(PlaceholderName, StringComparison.OrdinalIgnoreCase)) missing.Add("the store's own name");
        else if (tidy.Name.Length > MaxNameLength) missing.Add($"a store name of at most {MaxNameLength} characters");

        if (tidy.Address.Length == 0) missing.Add("the store's address");
        else if (tidy.Address.Length > MaxAddressLength) missing.Add($"an address of at most {MaxAddressLength} characters");
        else if (tidy.AddressLines.Count > MaxAddressLines) missing.Add($"an address of at most {MaxAddressLines} lines");
        else if (tidy.AddressLines.Any(line => line.Length > MaxAddressLineLength)) missing.Add($"address lines of at most {MaxAddressLineLength} characters each");

        switch (FeedbackService.CheckPhone(tidy.Phone))
        {
            case PhoneFault.Missing: missing.Add("the store's phone number"); break;
            case PhoneFault.Incomplete: missing.Add("a complete phone number, with the area code"); break;
            case PhoneFault.NotANumber: missing.Add("only the phone number, like 718-555-0100"); break;
            case PhoneFault.NotReal: missing.Add("a real phone number (outside the US, start with + and the country code)"); break;
        }

        if (tidy.Email.Length == 0) missing.Add("the store's e-mail address");
        else if (!FeedbackService.IsEmail(tidy.Email)) missing.Add("an e-mail address like name@example.com");

        if (tidy.Contact.Length == 0) missing.Add("the name of the person to contact");
        else if (tidy.Contact.Length > MaxContactLength) missing.Add($"a contact name of at most {MaxContactLength} characters");

        return missing;
    }
}

/// <summary>The keys the store's details are kept under in the store settings (shared by every register).</summary>
public static class StoreKeys
{
    public const string Name = "store.name";
    public const string Address = "store.address";
    public const string Phone = "store.phone";
    public const string Email = "store.email";
    public const string Contact = "store.contact";

    /// <summary>When the details were first saved (UTC).</summary>
    public const string RegisteredAt = "store.registered_at";

    public static readonly string[] Details = [Name, Address, Phone, Email, Contact];

    /// <summary>
    /// The machine ID of the computer that registered the store. It is the one that sends the registration, and
    /// any change to the details, to the sheet: a store is registered once, whatever number of computers it has.
    /// </summary>
    public const string Registrar = "registration.machine";

    public const string SentPrefix = "registration.sent.";

    /// <summary>What the registration sheet last confirmed for one machine: when, and a fingerprint of what it was sent.</summary>
    public static string Sent(string machineId) => SentPrefix + machineId.ToLowerInvariant();

    /// <summary>
    /// Whether <paramref name="machineId"/> is the computer that registered the store, or is the one to become
    /// it. A store registered by version 0.5.3 has no record of its registering computer: there it is the
    /// computer the sheet confirmed, and where the sheet confirmed none yet, the first to send.
    /// </summary>
    public static bool IsRegistrar(string? registrar, IReadOnlyCollection<string> sentKeys, string machineId) =>
        registrar is { Length: > 0 }
            ? string.Equals(registrar, machineId, StringComparison.OrdinalIgnoreCase)
            : sentKeys.Count == 0 || sentKeys.Contains(Sent(machineId));

    /// <summary>The store's details from the values kept under <see cref="Details"/>, or null when no store has been registered.</summary>
    public static StoreInfo? Read(IReadOnlyDictionary<string, string> values)
    {
        string Value(string key) => values.TryGetValue(key, out var value) ? value : "";
        return Value(Name).Length == 0 ? null : new StoreInfo(Value(Name), Value(Address), Value(Phone), Value(Email), Value(Contact));
    }
}

/// <summary>What became of sending the registration.</summary>
public enum RegistrationSend
{
    /// <summary>The sheet did not know this machine and has added it.</summary>
    Registered,

    /// <summary>The sheet knew this machine already and has brought its row up to date.</summary>
    AlreadyRegistered,

    /// <summary>Not sent this time (no connection, or the sheet did not take it); it is tried again by itself.</summary>
    Waiting,

    /// <summary>There was nothing to send: no store details yet, another computer registered the store, or registration is turned off.</summary>
    NothingToSend,
}

/// <summary>How things stand, for the Settings screen.</summary>
/// <param name="ConfirmedUtc">When the sheet last confirmed the store's registering computer, or null when it never has.</param>
/// <param name="UpToDate">The sheet has the details as they are now (known only on the registering computer).</param>
/// <param name="SentFromHere">This computer is the one that registered the store, or is the one to do it.</param>
public sealed record RegistrationStatus(StoreInfo? Store, DateTime? ConfirmedUtc, bool UpToDate, bool SentFromHere = true);

public interface IStoreRegistrationService
{
    /// <summary>An address to register at is set. When false, nothing is asked and nothing is sent.</summary>
    bool IsAvailable { get; }

    /// <summary>This computer's machine ID.</summary>
    string MachineId { get; }

    /// <summary>The store's details as last read from the database; null until a store is registered.</summary>
    StoreInfo? Current { get; }

    /// <summary>Raised when <see cref="Current"/> changes.</summary>
    event EventHandler? Changed;

    /// <summary>Reads the store's details again. Every screen that shows the store's name gets it from here.</summary>
    Task<StoreInfo?> RefreshAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the store's details (as <see cref="RefreshAsync"/> does) and says whether the POS has to ask for
    /// them first: true while the database has none, on whichever computer of the store starts first.
    /// </summary>
    Task<bool> NeedsRegistrationAsync(CancellationToken cancellationToken = default);

    /// <summary>What is known before anyone has typed anything: the store name given to the installer.</summary>
    StoreInfo Suggested();

    /// <summary>
    /// Saves the store's details. The first time nobody has to be logged in (it is part of setting the POS
    /// up); after that only a user who may change settings can. Throws
    /// <see cref="PosException"/> when something is missing.
    /// </summary>
    Task<StoreInfo> SaveAsync(StoreInfo details, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends the registration from the computer that registered the store; on any other computer nothing is
    /// sent. A store that no computer has registered yet becomes this computer's. With
    /// <paramref name="onlyWhenChanged"/> it is sent only when the sheet does not have the details as they are now.
    /// </summary>
    Task<RegistrationSend> SendAsync(bool onlyWhenChanged = false, CancellationToken cancellationToken = default);

    Task<RegistrationStatus> GetStatusAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Registers the store, once. While the database has no store details, the POS asks for them when it starts,
/// on whichever computer of the store that is first (normally the main computer, which is set up first). The
/// details are kept in the database for every register to use, together with the machine ID of the computer
/// that registered: that computer, and no other, sends them to the registration sheet. The sheet looks the
/// machine ID up: a machine it does not know is added, one it knows is brought up to date.
///
/// Nothing here ever stops the POS from selling: when the sheet cannot be reached the details are kept and
/// sent again later, and no answer from the sheet locks or unlocks anything.
/// </summary>
public class StoreRegistrationService(
    HttpClient http,
    IDbContextFactory<PosDbContext> dbFactory,
    ISessionService session,
    IMachineIdentity machine,
    IOptions<PosOptions> pos,
    IOptions<RegistrationOptions> options,
    TimeProvider clock,
    ILogger<StoreRegistrationService> logger) : IStoreRegistrationService
{
    /// <summary>The name the sheet's script checks for, so that stray requests to its address are not written down.</summary>
    public const string AppName = FeedbackService.AppName;

    /// <summary>What tells the script that this is a registration and not feedback.</summary>
    public const string MessageType = "registration";

    /// <summary>The name in this computer's settings file, kept from before the store's details replace it.</summary>
    private readonly string _nameInSettingsFile = pos.Value.StoreName;

    /// <summary>One request at a time: the screen and the background sender never send the same thing twice at once.</summary>
    private readonly SemaphoreSlim _sending = new(1, 1);

    /// <summary>The address to send to, or null when none (or not a safe one) is set.</summary>
    private Uri? Address =>
        Uri.TryCreate(options.Value.Url?.Trim(), UriKind.Absolute, out var address)
        && (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback))
            ? address
            : null;

    public bool IsAvailable => Address is not null;

    /// <summary>Registration:Server is false: this computer leaves registering to the others.</summary>
    private bool StaysOut => options.Value.Server == false;

    public string MachineId => machine.Get().Value;

    public StoreInfo? Current { get; private set; }

    public event EventHandler? Changed;

    public async Task<StoreInfo?> RefreshAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var store = await ReadStoreAsync(db, cancellationToken);
        Apply(store);
        return store;
    }

    public async Task<bool> NeedsRegistrationAsync(CancellationToken cancellationToken = default)
    {
        return await RefreshAsync(cancellationToken) is null && IsAvailable && !StaysOut;
    }

    public StoreInfo Suggested()
    {
        var name = FeedbackService.Tidy(_nameInSettingsFile, keepLines: false);
        return StoreInfo.Empty with { Name = name.Equals(StoreInfo.PlaceholderName, StringComparison.OrdinalIgnoreCase) ? "" : name };
    }

    public async Task<StoreInfo> SaveAsync(StoreInfo details, CancellationToken cancellationToken = default)
    {
        var store = details.Tidy();
        if (store.Missing() is { Count: > 0 } missing)
            throw new PosException("The store's details are not complete yet. Still needed: " + string.Join("; ", missing) + ".");

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var before = await ReadStoreAsync(db, cancellationToken);
        var mayChangeSettings = session.CurrentUser is not null && session.HasPermission(Permission.ManageSettings);
        // Registering for the first time is part of setting the store up, before anyone logs in.
        // Changing what a store has registered is a settings change like any other.
        if (!mayChangeSettings && (before is not null || StaysOut))
            throw new PosException("You are not allowed to change the store's details.");

        if (before == store) return store;

        var now = clock.GetUtcNow().UtcDateTime;
        await WriteAsync(db, StoreKeys.Name, store.Name, now, cancellationToken);
        await WriteAsync(db, StoreKeys.Address, store.Address, now, cancellationToken);
        await WriteAsync(db, StoreKeys.Phone, store.Phone, now, cancellationToken);
        await WriteAsync(db, StoreKeys.Email, store.Email, now, cancellationToken);
        await WriteAsync(db, StoreKeys.Contact, store.Contact, now, cancellationToken);
        if (!await db.StoreSettings.AnyAsync(s => s.Key == StoreKeys.RegisteredAt, cancellationToken))
            await WriteAsync(db, StoreKeys.RegisteredAt, now.ToString("O", CultureInfo.InvariantCulture), now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        // Who and where, not the details themselves: the log is for what the POS did.
        logger.LogInformation("The store's details were {Action} on {Register} by {Who}",
            before is null ? "registered" : "changed", pos.Value.TerminalName,
            session.CurrentUser is { } user ? $"user {user.Id}" : "whoever set this computer up (nobody was logged in)");
        Apply(store);
        return store;
    }

    public async Task<RegistrationSend> SendAsync(bool onlyWhenChanged = false, CancellationToken cancellationToken = default)
    {
        if (Address is not { } address || StaysOut) return RegistrationSend.NothingToSend;

        await _sending.WaitAsync(cancellationToken);
        try
        {
            var id = machine.Get();
            StoreInfo? store;
            string? sentBefore;
            await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
            {
                store = await ReadStoreAsync(db, cancellationToken);
                sentBefore = await db.StoreSettings.AsNoTracking().Where(s => s.Key == StoreKeys.Sent(id.Value))
                    .Select(s => s.Value).FirstOrDefaultAsync(cancellationToken);
            }
            if (store is null) return RegistrationSend.NothingToSend;
            // One computer registers the store. Every other one has nothing to send.
            if (!await IsRegistrarAsync(id.Value, cancellationToken)) return RegistrationSend.NothingToSend;

            var message = Message(store, id);
            var print = Fingerprint(message);
            if (onlyWhenChanged && SentState.Parse(sentBefore) is { } sent && sent.Fingerprint == print)
                return RegistrationSend.NothingToSend;

            var outcome = await PostAsync(address, message, cancellationToken);
            if (outcome is RegistrationSend.Registered or RegistrationSend.AlreadyRegistered)
            {
                var now = clock.GetUtcNow().UtcDateTime;
                await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
                await WriteAsync(db, StoreKeys.Sent(id.Value), new SentState(now, print).ToString(), now, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                logger.LogInformation("The registration sheet has machine {MachineId} ({Outcome})", id.Value,
                    outcome == RegistrationSend.Registered ? "added" : "it knew this machine and updated it");
            }
            return outcome;
        }
        finally
        {
            _sending.Release();
        }
    }

    public async Task<RegistrationStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var id = machine.Get();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var store = await ReadStoreAsync(db, cancellationToken);
        var kept = await db.StoreSettings.AsNoTracking().Where(s => s.Key == StoreKeys.Registrar || s.Key.StartsWith(StoreKeys.SentPrefix))
            .ToDictionaryAsync(s => s.Key, s => s.Value, cancellationToken);
        var registrar = kept.GetValueOrDefault(StoreKeys.Registrar);
        var sentKeys = kept.Keys.Where(key => key.StartsWith(StoreKeys.SentPrefix, StringComparison.Ordinal)).ToList();
        var fromHere = !StaysOut && StoreKeys.IsRegistrar(registrar, sentKeys, id.Value);

        // What the sheet confirmed is kept per machine: this computer's, or that of the one that registered the store.
        var whose = fromHere ? StoreKeys.Sent(id.Value) : registrar is { Length: > 0 } ? StoreKeys.Sent(registrar) : sentKeys.FirstOrDefault();
        var sent = whose is null ? null : SentState.Parse(kept.GetValueOrDefault(whose));
        return new RegistrationStatus(store, sent?.ConfirmedUtc,
            fromHere && store is not null && sent is not null && sent.Fingerprint == Fingerprint(Message(store, id)), fromHere);
    }

    /// <summary>
    /// Whether this computer is the one that registered the store, by the record in the database. A store with
    /// no such record becomes this computer's, here and now: the record's key can be written only once, so of
    /// two computers that try in the same moment one gets it. With Registration:Server set to true this
    /// computer takes a store over from the one that had it.
    /// </summary>
    private async Task<bool> IsRegistrarAsync(string machineId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var kept = await db.StoreSettings.Where(s => s.Key == StoreKeys.Registrar || s.Key.StartsWith(StoreKeys.SentPrefix))
            .ToListAsync(cancellationToken);
        var record = kept.FirstOrDefault(s => s.Key == StoreKeys.Registrar);
        var sentKeys = kept.Where(s => s.Key != StoreKeys.Registrar).Select(s => s.Key).ToList();
        var takesOver = options.Value.Server == true;

        if (record is { Value.Length: > 0 })
        {
            if (string.Equals(record.Value, machineId, StringComparison.OrdinalIgnoreCase)) return true;
            if (!takesOver) return false;
            logger.LogWarning("Machine {MachineId} takes the store's registration over from machine {Before} (Registration:Server is true here)",
                machineId, record.Value);
            record.Value = machineId;
            record.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }

        if (!takesOver && !StoreKeys.IsRegistrar(null, sentKeys, machineId)) return false;
        if (record is null) db.StoreSettings.Add(record = new StoreSetting { Key = StoreKeys.Registrar, Value = machineId });
        record.Value = machineId;
        record.UpdatedAt = now;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Another computer of the store wrote the record in this same moment: the store is that one's.
            await using var again = await dbFactory.CreateDbContextAsync(cancellationToken);
            var winner = await again.StoreSettings.AsNoTracking().Where(s => s.Key == StoreKeys.Registrar)
                .Select(s => s.Value).FirstOrDefaultAsync(cancellationToken);
            return string.Equals(winner, machineId, StringComparison.OrdinalIgnoreCase);
        }
        logger.LogInformation("Machine {MachineId} is the computer that registers this store", machineId);
        return true;
    }

    // ---- The store's details in the database ------------------------------------------------------

    private static async Task<StoreInfo?> ReadStoreAsync(PosDbContext db, CancellationToken cancellationToken)
    {
        var values = await db.StoreSettings.AsNoTracking().Where(s => StoreKeys.Details.Contains(s.Key))
            .ToDictionaryAsync(s => s.Key, s => s.Value, cancellationToken);
        return StoreKeys.Read(values);
    }

    private static async Task WriteAsync(PosDbContext db, string key, string value, DateTime now, CancellationToken cancellationToken)
    {
        var setting = await db.StoreSettings.FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
        if (setting is null)
        {
            setting = new StoreSetting { Key = key, Value = value };
            db.StoreSettings.Add(setting);
        }
        setting.Value = value;
        setting.UpdatedAt = now;
    }

    /// <summary>
    /// The store's name is what every screen and report shows as the store name from here on; they read it from
    /// the register's options, as they always have.
    /// </summary>
    private void Apply(StoreInfo? store)
    {
        if (store is not null) pos.Value.StoreName = store.Name;
        if (Current == store) return;
        Current = store;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ---- Sending ---------------------------------------------------------------------------------

    /// <summary>What the sheet confirmed, as it is kept: "2026-12-29T15:04:05Z|fingerprint".</summary>
    private sealed record SentState(DateTime ConfirmedUtc, string Fingerprint)
    {
        public override string ToString() =>
            ConfirmedUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) + "|" + Fingerprint;

        public static SentState? Parse(string? value)
        {
            if (value?.Split('|') is not { Length: 2 } parts) return null;
            return DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
                ? new SentState(at, parts[1])
                : null;
        }
    }

    /// <summary>
    /// Everything that is sent. The machine ID is a fingerprint (see <see cref="MachineIdentity"/>), not a serial
    /// number. Nothing about sales, customers, users or cards is part of it.
    /// </summary>
    private SortedDictionary<string, string> Message(StoreInfo store, MachineId id) => new(StringComparer.Ordinal)
    {
        ["app"] = AppName,
        ["type"] = MessageType,
        ["machine"] = id.Value,
        ["basis"] = id.Basis,
        ["store"] = store.Name,
        ["address"] = store.AddressOnOneLine,
        ["phone"] = store.Phone,
        ["email"] = store.Email,
        ["contact"] = store.Contact,
        ["computer"] = Cut(Environment.MachineName),
        ["register"] = Cut(pos.Value.TerminalName),
        ["version"] = Version,
        ["windows"] = Cut(RuntimeInformation.OSDescription),
    };

    private static string Fingerprint(SortedDictionary<string, string> message) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message))))[..32];

    private async Task<RegistrationSend> PostAsync(Uri address, SortedDictionary<string, string> message, CancellationToken cancellationToken)
    {
        var machineId = message["machine"];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.TimeoutSeconds, 5, 120)));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address)
            {
                Content = new StringContent(JsonSerializer.Serialize(message), Encoding.UTF8, "application/json"),
            };
            request.Headers.UserAgent.ParseAdd("ShmeshPOS-registration");
            // A Google Apps Script web app answers a POST with a redirect to the page that holds its answer;
            // HttpClient follows it by itself.
            using var response = await http.SendAsync(request, timeout.Token);
            var answer = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("The registration of machine {MachineId} was not taken: the sheet's address answered {Status}", machineId, (int)response.StatusCode);
                return RegistrationSend.Waiting;
            }
            return Read(answer, machineId);
        }
        catch (HttpRequestException ex)
        {
            // The ordinary case of a computer that is offline: it is sent later.
            logger.LogInformation("The registration could not be sent now ({Reason}); it is tried again", ex.Message);
            return RegistrationSend.Waiting;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("The registration could not be sent now (no answer in time); it is tried again");
            return RegistrationSend.Waiting;
        }
    }

    /// <summary>
    /// Only the sheet's own answer to a registration counts: {"ok":true,"registered":true}. A sign-in page, an
    /// error page, or the answer of a script that only knows about feedback all mean the sheet does not have
    /// this machine, so the registration is sent again later.
    /// </summary>
    private RegistrationSend Read(string answer, string machineId)
    {
        try
        {
            using var json = JsonDocument.Parse(answer);
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("ok", out var ok))
            {
                if (ok.ValueKind == JsonValueKind.True && root.TryGetProperty("registered", out var registered) && registered.ValueKind == JsonValueKind.True)
                    return root.TryGetProperty("known", out var known) && known.ValueKind == JsonValueKind.True
                        ? RegistrationSend.AlreadyRegistered
                        : RegistrationSend.Registered;

                var reason = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                    ? error.GetString()
                    : "its script does not take registrations yet";
                logger.LogWarning("The registration of machine {MachineId} was not taken by the sheet: {Reason}. It is tried again", machineId, reason);
                return RegistrationSend.Waiting;
            }
        }
        catch (JsonException)
        {
            // Not JSON at all: handled below.
        }
        logger.LogWarning("The registration of machine {MachineId} was not taken: the address did not give the registration sheet's answer. " +
                          "Check Registration:Url, and that the sheet's web app is deployed for \"Anyone\"", machineId);
        return RegistrationSend.Waiting;
    }

    private static string Version => typeof(StoreRegistrationService).Assembly.GetName().Version?.ToString(3) ?? "0";

    private static string Cut(string? text)
    {
        var tidy = FeedbackService.Tidy(text, keepLines: false);
        return tidy.Length > 100 ? tidy[..100] : tidy;
    }
}

/// <summary>
/// While the POS is running, on the computer that registered the store: sends the registration once after
/// every start (the sheet then shows the version in use and when the machine was last seen), sends it again
/// until the sheet has it, and sends it when the store's details were changed, on this computer or on another
/// register. On the store's other computers every round finds that there is nothing for them to send.
/// </summary>
public class RegistrationSender(IStoreRegistrationService registration, IOptions<RegistrationOptions> options, ILogger<RegistrationSender> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!registration.IsAvailable || options.Value.Server == false) return;

        // Let the POS start up (and the database be brought up to date) first.
        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(options.Value.StartDelaySeconds, 0, 3600)), stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Clamp(options.Value.RetryMinutes, 1, 24 * 60)));
        var sentSinceStart = false;
        do
        {
            try
            {
                var outcome = await registration.SendAsync(onlyWhenChanged: sentSinceStart, stoppingToken);
                if (outcome is RegistrationSend.Registered or RegistrationSend.AlreadyRegistered) sentSinceStart = true;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // Logged; the next round tries again.
                logger.LogError(ex, "Sending the registration failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
