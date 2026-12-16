using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShmeshPOS.Data;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Models;
using ShmeshPOS.Security;

namespace ShmeshPOS.Services;

/// <summary>An approved charge or card refund, as the screens and receipts need it.</summary>
/// <param name="CardTransactionId">Row in card_transactions; passed back when the sale or payment is saved.</param>
/// <param name="Amount">What was approved.</param>
public sealed record CardCharge(
    long CardTransactionId, decimal Amount, string CardLabel, string? AuthCode, string? RefNum, bool IsSimulated = false);

/// <summary>The card was not charged: declined, cancelled, or the terminal could not be used.</summary>
public class CardDeclinedException(string message, Exception? inner = null) : PosException(message, inner);

/// <summary>
/// No answer came back from the terminal, so the card may or may not have been charged. The attempt is on
/// record as "unknown" for an administrator to check.
/// </summary>
public class CardOutcomeUnknownException(string message, Exception? inner = null) : PosException(message, inner);

/// <summary>A card transaction an administrator should look at (Administration → Settings → Card terminal).</summary>
/// <param name="CanReverse">An approved charge that paid for nothing: it can be voided/refunded from the list.</param>
public sealed record CardAttentionItem(
    long Id, DateTime Time, string Terminal, string User, CardTransactionKind Kind, CardTransactionStatus Status, decimal Amount,
    string CardLabel, string? RefNum, string Problem, bool CanReverse);

/// <summary>Card-charge checks shared by everything a charge can pay for (a sale, an account payment).</summary>
public static class CardLedger
{
    /// <summary>
    /// Locks the charge until the surrounding transaction ends and checks that it can pay
    /// <paramref name="amount"/>: approved, not taken back, for exactly this amount, and not used for anything
    /// else. The lock stops two registers attaching the same charge; a unique index backs that up.
    /// </summary>
    public static async Task<CardTransaction> LockForAttachAsync(PosDbContext db, long cardTransactionId, decimal amount, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Card charges must be attached inside a transaction.");

        var card = (await db.CardTransactions
                .FromSqlInterpolated($"SELECT * FROM card_transactions WHERE id = {cardTransactionId} FOR UPDATE")
                .ToListAsync(ct))
            .SingleOrDefault() ?? throw new PosException("The card payment could not be found.");

        if (card is not { Kind: CardTransactionKind.Sale, Status: CardTransactionStatus.Approved, VoidedAt: null })
            throw new PosException("That card payment is not an approved charge, or it was taken back.");
        if (card.ApprovedAmount != amount)
            throw new PosException($"The card was charged {card.ApprovedAmount:C}, not {amount:C}.");
        if (await db.Payments.AnyAsync(p => p.CardTransactionId == card.Id, ct) ||
            await db.CustomerTransactions.AnyAsync(t => t.CardTransactionId == card.Id, ct))
            throw new PosException("That card payment was already used.");
        if (await db.CardTransactions.AnyAsync(c => c.OriginalId == card.Id && c.Status == CardTransactionStatus.Approved, ct))
            throw new PosException("That card payment was already refunded.");
        return card;
    }
}

public interface ICardTerminalService
{
    /// <summary>Card payments on this register go through the card terminal.</summary>
    Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Charges <paramref name="amount"/> on the card terminal and waits for the customer. Returns the approved
    /// charge; throws <see cref="CardDeclinedException"/> or <see cref="CardOutcomeUnknownException"/> otherwise.
    /// <paramref name="cancelOnTerminal"/> asks the terminal to stop waiting for a card.
    /// </summary>
    Task<CardCharge> ChargeAsync(decimal amount, IProgress<string>? status = null, CancellationToken cancelOnTerminal = default);

    /// <summary>
    /// Takes back, in full, an approved charge that has not paid for a sale or an account payment (the payment
    /// was removed or cancelled, or the sale could not be saved). A void when the batch is still open, else a refund.
    /// </summary>
    Task ReverseAsync(long cardTransactionId, CancellationToken cancellationToken = default);

    /// <summary>What can still be sent back to the card of this charge: what was approved less earlier refunds.</summary>
    Task<decimal> GetRefundableAsync(long cardTransactionId, CancellationToken cancellationToken = default);

    /// <summary>Sends <paramref name="amount"/> back to the card of an earlier charge (a return). No card or terminal is needed.</summary>
    Task<CardCharge> RefundAsync(long originalCardTransactionId, decimal amount, CancellationToken cancellationToken = default);

    /// <summary>Charges and refunds that are attached to nothing, and attempts whose outcome is unknown.</summary>
    Task<IReadOnlyList<CardAttentionItem>> GetNeedingAttentionAsync(CancellationToken cancellationToken = default);

    /// <summary>Dismisses an item from the attention list after an administrator has dealt with it.</summary>
    Task MarkReviewedAsync(long cardTransactionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks the settings on screen (saved or not) without charging anything: the key with Cardknox, and a
    /// message on the terminal. Returns what happened, for display.
    /// </summary>
    Task<string> TestAsync(CardTerminalSettings settings, string? newKey, CancellationToken cancellationToken = default);
}

public class CardTerminalService(
    IDbContextFactory<PosDbContext> dbFactory,
    ISessionService session,
    ISettingsService settings,
    ICardKeyStore keys,
    ICardBridge bridge,
    IOptions<PosOptions> options,
    IOptions<CardOptions> cardOptions,
    TimeProvider clock,
    ILogger<CardTerminalService> logger) : ICardTerminalService
{
    /// <summary>A charge this young may still be a part of a payment that is on screen, so it is not a problem yet.</summary>
    public static readonly TimeSpan AttentionAfter = TimeSpan.FromMinutes(5);

    public const decimal MaxAmount = 99_999.99m;

    private string Terminal => options.Value.TerminalName;

    public async Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default) =>
        (await settings.GetCardTerminalSettingsAsync(Terminal, cancellationToken)).Enabled;

    public async Task<CardCharge> ChargeAsync(decimal amount, IProgress<string>? status = null, CancellationToken cancelOnTerminal = default)
    {
        var user = Require(Permission.TakePayment, "take payments");
        if (amount <= 0 || amount > MaxAmount || decimal.Round(amount, 2) != amount)
            throw new CardDeclinedException("Enter the amount to charge to the card.");
        var (terminal, key) = await ReadyAsync();

        var row = await StartAsync(CardTransactionKind.Sale, amount, null, user, terminal.IsSimulator);
        var response = await RunAsync(row, new CardBridgeCall("sale", terminal, key, amount, row.Invoice), status, cancelOnTerminal);
        if (!response.IsApproved)
            throw new CardDeclinedException(NotApprovedMessage(response, "The card was not charged."));

        return ToCharge(row);
    }

    public async Task ReverseAsync(long cardTransactionId, CancellationToken cancellationToken = default)
    {
        var user = Require(Permission.TakePayment, "take payments");
        CardTransaction original;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            original = await db.CardTransactions.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cardTransactionId, cancellationToken)
                ?? throw new PosException("That card payment could not be found.");
            if (original.Kind != CardTransactionKind.Sale || original.Status != CardTransactionStatus.Approved)
                throw new PosException("Only an approved card payment can be taken back.");
            if (original.VoidedAt is not null) return; // already taken back
            if (await IsAttachedAsync(db, original.Id, cancellationToken))
                throw new PosException("That card payment belongs to a saved sale. Use Returns to refund it.");
            if (await db.CardTransactions.AnyAsync(c => c.OriginalId == original.Id && c.Status == CardTransactionStatus.Approved, cancellationToken))
                throw new PosException("Part of that card payment was already refunded.");
        }

        RequireReference(original);
        var (terminal, key) = await ReadyAsync(original);
        var row = await StartAsync(CardTransactionKind.Void, original.ApprovedAmount ?? original.Amount, original, user, original.IsSimulated);
        var response = await RunAsync(row, new CardBridgeCall("voidrefund", terminal, key, row.Amount, row.Invoice, original.RefNum), null, default);
        if (!response.IsApproved)
            throw new CardDeclinedException(NotApprovedMessage(response, "The card payment was not taken back."));
    }

    public async Task<decimal> GetRefundableAsync(long cardTransactionId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await RefundableAsync(db, cardTransactionId, cancellationToken);
    }

    /// <summary>Approved amount of a charge less approved refunds of it; zero when it was voided or never approved.</summary>
    public static async Task<decimal> RefundableAsync(PosDbContext db, long cardTransactionId, CancellationToken ct)
    {
        var original = await db.CardTransactions.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cardTransactionId, ct);
        if (original is not { Kind: CardTransactionKind.Sale, Status: CardTransactionStatus.Approved, VoidedAt: null }) return 0m;
        var refunded = await db.CardTransactions.AsNoTracking()
            .Where(c => c.OriginalId == cardTransactionId && c.Kind == CardTransactionKind.Refund && c.Status == CardTransactionStatus.Approved)
            .SumAsync(c => c.ApprovedAmount, ct) ?? 0m;
        return Math.Max(0m, (original.ApprovedAmount ?? 0m) - refunded);
    }

    public async Task<CardCharge> RefundAsync(long originalCardTransactionId, decimal amount, CancellationToken cancellationToken = default)
    {
        var user = Require(Permission.ProcessReturns, "refund cards");
        if (amount <= 0 || decimal.Round(amount, 2) != amount)
            throw new CardDeclinedException("Enter the amount to refund to the card.");

        CardTransaction original;
        decimal refundable;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            original = await db.CardTransactions.AsNoTracking().FirstOrDefaultAsync(c => c.Id == originalCardTransactionId, cancellationToken)
                ?? throw new PosException("The original card payment could not be found.");
            refundable = await RefundableAsync(db, original.Id, cancellationToken);
        }
        if (amount > refundable)
            throw new CardDeclinedException(refundable == 0
                ? "That card payment was already refunded in full."
                : $"Only {refundable:C} of that card payment can still be refunded.");

        RequireReference(original);
        var (terminal, key) = await ReadyAsync(original);
        var row = await StartAsync(CardTransactionKind.Refund, amount, original, user, original.IsSimulated);
        // The whole charge with nothing refunded before: void it if it has not settled, so the customer never
        // sees the charge at all. Anything else is a refund of the amount.
        var whole = amount == original.ApprovedAmount && refundable == original.ApprovedAmount;
        var response = await RunAsync(row,
            new CardBridgeCall(whole ? "voidrefund" : "refund", terminal, key, amount, row.Invoice, original.RefNum), null, default);
        if (!response.IsApproved)
            throw new CardDeclinedException(NotApprovedMessage(response, "Nothing was refunded to the card."));

        // The answer to a refund names no card; the money went back to the card of the original charge.
        return new CardCharge(row.Id, row.ApprovedAmount ?? amount, original.CardLabel, row.AuthCode, row.RefNum, row.IsSimulated);
    }

    public async Task<IReadOnlyList<CardAttentionItem>> GetNeedingAttentionAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var before = clock.GetUtcNow().UtcDateTime - AttentionAfter;

        var rows = await db.CardTransactions.AsNoTracking()
            .Include(c => c.User)
            .Include(c => c.Original)
            .Where(c => c.ReviewedAt == null && c.CreatedAt < before)
            .Where(c =>
                c.Status == CardTransactionStatus.Unknown || c.Status == CardTransactionStatus.Pending ||
                (c.Status == CardTransactionStatus.Approved && c.Kind == CardTransactionKind.Sale && c.VoidedAt == null
                 && !db.Payments.Any(p => p.CardTransactionId == c.Id)
                 && !db.CustomerTransactions.Any(t => t.CardTransactionId == c.Id)) ||
                (c.Status == CardTransactionStatus.Approved && c.Kind == CardTransactionKind.Refund
                 && !db.Refunds.Any(r => r.CardTransactionId == c.Id)))
            .OrderByDescending(c => c.CreatedAt)
            .Take(100)
            .ToListAsync(cancellationToken);

        return rows.Select(c =>
        {
            var approvedCharge = c is { Status: CardTransactionStatus.Approved, Kind: CardTransactionKind.Sale };
            var problem = c.Status switch
            {
                CardTransactionStatus.Approved when approvedCharge => "The card was charged, but no sale was saved for it.",
                CardTransactionStatus.Approved => "Money was refunded to the card, but the return was not saved.",
                _ => c.Kind == CardTransactionKind.Sale
                    ? "No answer came back. The card may have been charged: look this up in the Cardknox portal."
                    : "No answer came back. The refund may have gone through: look this up in the Cardknox portal.",
            };
            var card = c.CardType is null && c.MaskedCard is null && c.Original is { } o ? o.CardLabel : c.CardLabel;
            return new CardAttentionItem(c.Id, ToLocal(c.CreatedAt), c.TerminalName, c.User?.DisplayName ?? "", c.Kind, c.Status,
                c.ApprovedAmount ?? c.Amount, card, c.RefNum, problem, approvedCharge);
        }).ToList();
    }

    public async Task MarkReviewedAsync(long cardTransactionId, CancellationToken cancellationToken = default)
    {
        var admin = Require(Permission.ManageSettings, "change settings");
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.CardTransactions.FirstOrDefaultAsync(c => c.Id == cardTransactionId, cancellationToken)
            ?? throw new PosException("That card transaction could not be found.");
        row.ReviewedAt = clock.GetUtcNow().UtcDateTime;
        row.ReviewedById = admin.Id;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Admin {AdminId} marked card transaction {Id} ({Kind} {Status} {Amount}, ref {RefNum}) as checked",
            admin.Id, row.Id, row.Kind, row.Status, row.Amount, row.RefNum);
    }

    public async Task<string> TestAsync(CardTerminalSettings terminal, string? newKey, CancellationToken cancellationToken = default)
    {
        Require(Permission.ManageSettings, "change settings");
        terminal = terminal.Normalized();
        if ((terminal with { Enabled = true }).Problem(cardOptions.Value.AllowSimulator) is { } problem)
            throw new PosException(problem);

        var key = string.IsNullOrWhiteSpace(newKey) ? keys.Load() : DpapiCardKeyStore.Validate(newKey);
        if (key is null && !terminal.IsSimulator)
            throw new PosException("Enter the Cardknox key first.");

        try
        {
            var response = await bridge.RunAsync(new CardBridgeCall("test", terminal, key));
            logger.LogInformation("Card terminal test on {Terminal} ({Device}): {Result} {Message}", Terminal, terminal.Device, response.Result, response.Error);
            if (!response.IsApproved)
                throw new PosException(response.Error ?? "The terminal test failed.");
            return response.Error ?? "The terminal answered.";
        }
        catch (CardBridgeException ex)
        {
            throw new PosException(ex.Message, ex);
        }
    }

    // ---- Plumbing ------------------------------------------------------------------------------

    /// <summary>The saved terminal settings and key, or a cashier-safe reason why the terminal can't be used.</summary>
    /// <param name="original">
    /// Null for a new charge, which needs the terminal turned on and set up. For taking back or refunding an
    /// earlier charge only the key is needed (no card is read), and a charge made with the simulator goes back
    /// to the simulator whatever the register uses now.
    /// </param>
    private async Task<(CardTerminalSettings Terminal, string? Key)> ReadyAsync(CardTransaction? original = null)
    {
        var terminal = (await settings.GetCardTerminalSettingsAsync(Terminal)).Normalized();
        if (original is null)
        {
            if (!terminal.Enabled)
                throw new CardDeclinedException("The card terminal is turned off on this register (Administration → Settings).");
            if (terminal.Problem(cardOptions.Value.AllowSimulator) is { } problem)
                throw new CardDeclinedException($"The card terminal is not set up: {problem}");
            if (terminal.IsSimulator)
                return (terminal, null);
        }
        else if (original.IsSimulated)
        {
            return (terminal with { Device = CardTerminalSettings.SimulatorDevice }, null);
        }
        else if (terminal.IsSimulator)
        {
            // A real charge is never "taken back" by the simulator.
            terminal = terminal with { Device = "" };
        }

        var key = keys.Load()
            ?? throw new CardDeclinedException("No Cardknox key is saved on this register. An administrator enters it in Administration → Settings.");
        return (terminal, key);
    }

    /// <summary>Records the attempt before anything is sent, in its own transaction, so it survives whatever happens next.</summary>
    private async Task<CardTransaction> StartAsync(CardTransactionKind kind, decimal amount, CardTransaction? original, User user, bool simulated)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var row = new CardTransaction
        {
            Kind = kind,
            Status = CardTransactionStatus.Pending,
            Amount = amount,
            // Unique per attempt, so the gateway's duplicate check never blocks a customer buying the same thing twice.
            Invoice = $"{now:yyMMddHHmmss}{Guid.NewGuid():N}"[..20],
            OriginalId = original?.Id,
            IsSimulated = simulated,
            TerminalName = Terminal,
            UserId = user.Id,
            CreatedAt = now,
        };
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            db.CardTransactions.Add(row);
            await db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without a record of it, nothing is sent to the terminal.
            logger.LogError(ex, "Could not record the card {Kind} of {Amount} before sending it", kind, amount);
            throw new CardDeclinedException("The card terminal was not used because the database could not be reached. Please try again.", ex);
        }
        return row;
    }

    /// <summary>Sends the request and writes the answer onto the row. Never leaves a row "Pending" behind.</summary>
    private async Task<CardBridgeResponse> RunAsync(
        CardTransaction row, CardBridgeCall call, IProgress<string>? status, CancellationToken cancelOnTerminal)
    {
        CardBridgeResponse response;
        try
        {
            response = await bridge.RunAsync(call, status, cancelOnTerminal);
        }
        catch (CardBridgeException ex)
        {
            row.Status = ex.OutcomeUnknown ? CardTransactionStatus.Unknown : CardTransactionStatus.Failed;
            row.Message = ex.Message;
            await FinishAsync(row);
            logger.LogError(ex, "Card {Kind} {Id} of {Amount} got no answer (invoice {Invoice}, outcome unknown: {Unknown})",
                row.Kind, row.Id, row.Amount, row.Invoice, ex.OutcomeUnknown);
            if (!ex.OutcomeUnknown)
                throw new CardDeclinedException(ex.Message, ex);
            throw new CardOutcomeUnknownException(row.Kind == CardTransactionKind.Sale
                ? $"{ex.Message}\nThe card MAY have been charged {row.Amount:C}. Do not charge it again until a manager has checked (Administration → Settings → Card terminal)."
                : $"{ex.Message}\nThe {row.Amount:C} MAY have gone back to the card. Ask a manager to check (Administration → Settings → Card terminal).", ex);
        }

        row.Status = response.IsApproved ? CardTransactionStatus.Approved
            : response.IsDeclined ? CardTransactionStatus.Declined
            : CardTransactionStatus.Failed;
        row.RefNum = Cut(response.RefNum, 30);
        row.AuthCode = Cut(response.AuthCode, 20);
        row.CardType = Cut(response.CardType, 30);
        row.MaskedCard = Cut(response.MaskedCard, 30);
        row.EntryMethod = Cut(response.EntryMethod, 30);
        row.Batch = Cut(response.Batch, 20);
        row.Details = Cut(response.Details, 4000);
        row.Message = Cut(response.IsApproved ? null : response.Error ?? "No reason was given.", 500);
        if (response.IsApproved)
        {
            // Partial approvals are not asked for, so this is normally the full amount.
            var approved = decimal.TryParse(response.AuthAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var a) ? decimal.Round(a, 2) : row.Amount;
            if (approved <= 0 || approved > row.Amount)
            {
                logger.LogWarning("Card {Kind} {Id}: the gateway reported {AuthAmount} for a request of {Amount}; recorded as the requested amount",
                    row.Kind, row.Id, response.AuthAmount, row.Amount);
                approved = row.Amount;
            }
            row.ApprovedAmount = approved;
        }
        await FinishAsync(row, voidOriginal: response.IsApproved && row.Kind == CardTransactionKind.Void);

        logger.LogInformation("Card {Kind} {Id}: {Status} {Amount} ({Card}, ref {RefNum}, invoice {Invoice}) user {UserId} terminal {Terminal}: {Message}",
            row.Kind, row.Id, row.Status, row.ApprovedAmount ?? row.Amount, row.CardLabel, row.RefNum, row.Invoice, row.UserId, row.TerminalName, row.Message);
        return response;
    }

    private async Task FinishAsync(CardTransaction row, bool voidOriginal = false)
    {
        row.CompletedAt = clock.GetUtcNow().UtcDateTime;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            db.CardTransactions.Update(row);
            if (voidOriginal && row.OriginalId is { } originalId &&
                await db.CardTransactions.FirstOrDefaultAsync(c => c.Id == originalId) is { } original)
                original.VoidedAt = row.CompletedAt;
            await db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The row stays "Pending" and so shows up for an administrator; the log has the answer.
            logger.LogCritical(ex,
                "Could not save the answer for card {Kind} {Id}: {Status} {Amount}, ref {RefNum}, auth {AuthCode}, invoice {Invoice}",
                row.Kind, row.Id, row.Status, row.ApprovedAmount ?? row.Amount, row.RefNum, row.AuthCode, row.Invoice);
        }
    }

    /// <summary>A void or refund names the charge by the gateway's reference number; without one nothing can be sent.</summary>
    private static void RequireReference(CardTransaction original)
    {
        if (!long.TryParse(original.RefNum, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
            throw new CardDeclinedException("That card payment has no reference number, so it cannot be refunded from here.\nRefund it in the Cardknox portal.");
    }

    private static async Task<bool> IsAttachedAsync(PosDbContext db, long id, CancellationToken ct) =>
        await db.Payments.AnyAsync(p => p.CardTransactionId == id, ct) ||
        await db.CustomerTransactions.AnyAsync(t => t.CardTransactionId == id, ct);

    private static CardCharge ToCharge(CardTransaction row) =>
        new(row.Id, row.ApprovedAmount ?? row.Amount, row.CardLabel, row.AuthCode, row.RefNum, row.IsSimulated);

    private static string NotApprovedMessage(CardBridgeResponse response, string consequence)
    {
        var reason = string.IsNullOrWhiteSpace(response.Error) ? "No reason was given." : response.Error.Trim();
        return response.IsDeclined ? $"Card declined: {reason}\n{consequence}" : $"{reason}\n{consequence}";
    }

    private static string? Cut(string? text, int max) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim() is { } t && t.Length > max ? t[..max] : text.Trim();

    private DateTime ToLocal(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), clock.LocalTimeZone);

    private User Require(Permission permission, string action)
    {
        if (session.CurrentUser is not { } user || !session.HasPermission(permission))
            throw new PosException($"You are not allowed to {action}.");
        return user;
    }
}
