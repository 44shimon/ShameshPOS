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
/// <param name="CanSettle">
/// A refund or take-back that got no answer: the administrator looks it up at Cardknox and says whether the
/// money went back. Until then nothing more is sent to that card.
/// </param>
/// <param name="CanDismiss">
/// "Mark as Checked" is offered. Not for a line that has to be settled, nor for a charge that is waiting for
/// one: dismissed now, it could no longer be taken back from the list afterwards.
/// </param>
public sealed record CardAttentionItem(
    long Id, DateTime Time, string Terminal, string User, CardTransactionKind Kind, CardTransactionStatus Status, decimal Amount,
    string CardLabel, string? RefNum, string Problem, bool CanReverse, bool CanSettle = false, bool CanDismiss = true);

/// <summary>What can go back to the card of one charge when items are returned.</summary>
/// <param name="Refundable">What was approved less every approved refund; zero once the charge was voided.</param>
/// <param name="Unresolved">A refund or take-back of this charge was sent and its result is not known.</param>
/// <param name="Unsaved">Amounts that already went back to the card for a return that could not be saved afterwards.</param>
public sealed record CardRefundState(decimal Refundable, bool Unresolved, IReadOnlyList<decimal> Unsaved)
{
    /// <summary>This amount already went back to the card: the return only has to be saved, nothing more is sent.</summary>
    public bool IsUnsaved(decimal amount) => Unsaved.Contains(amount);

    /// <summary>Why <paramref name="amount"/> cannot go back to this card for a return, or null when it can.</summary>
    public string? Problem(decimal amount) => IsUnsaved(amount) ? null : SendProblem(amount);

    /// <summary>Why a new refund of <paramref name="amount"/> cannot be sent to this card, or null when it can.</summary>
    public string? SendProblem(decimal amount) =>
        Unresolved
            ? "An earlier refund to this card got no answer, so it is not known whether the money went back.\n" +
              "A manager must check it first (Administration → Settings → Card terminal), or give the money back another way."
        : amount <= Refundable ? null
        : Refundable == 0
            ? "The card payment on this sale was already refunded in full.\nChoose another way to give the money back."
            : $"Only {Refundable:C} can still go back to the card used for this sale.\nReturn fewer items at a time, or choose another way to give the money back.";
}

/// <summary>Card-charge checks shared by everything a charge can pay for (a sale, an account payment) and by returns.</summary>
public static class CardLedger
{
    /// <summary>
    /// Locks one card transaction until the surrounding transaction ends. Attaching a charge and starting a
    /// take-back of it both lock the charge first, so the two can never overlap.
    /// </summary>
    public static async Task<CardTransaction?> LockAsync(PosDbContext db, long cardTransactionId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Card transactions must be locked inside a transaction.");

        return (await db.CardTransactions
                .FromSqlInterpolated($"SELECT * FROM card_transactions WHERE id = {cardTransactionId} FOR UPDATE")
                .ToListAsync(ct))
            .SingleOrDefault();
    }

    /// <summary>
    /// Locks the charge until the surrounding transaction ends and checks that it can pay
    /// <paramref name="amount"/>: approved, not taken back, for exactly this amount, and not used for anything
    /// else. The lock stops two registers attaching the same charge; a unique index backs that up. A take-back
    /// that was approved, is still on its way, or got no answer all rule the charge out: the money may be gone.
    /// </summary>
    public static async Task<CardTransaction> LockForAttachAsync(PosDbContext db, long cardTransactionId, decimal amount, CancellationToken ct)
    {
        var card = await LockAsync(db, cardTransactionId, ct) ?? throw new PosException("The card payment could not be found.");

        if (card is not { Kind: CardTransactionKind.Sale, Status: CardTransactionStatus.Approved, VoidedAt: null })
            throw new PosException("That card payment is not an approved charge, or it was taken back.");
        if (card.ApprovedAmount != amount)
            throw new PosException($"The card was charged {card.ApprovedAmount:C}, not {amount:C}.");
        if (await db.Payments.AnyAsync(p => p.CardTransactionId == card.Id, ct) ||
            await db.CustomerTransactions.AnyAsync(t => t.CardTransactionId == card.Id, ct))
            throw new PosException("That card payment was already used.");
        if (await db.CardTransactions.AnyAsync(c => c.OriginalId == card.Id && c.Status == CardTransactionStatus.Approved, ct))
            throw new PosException("That card payment was already refunded.");
        if (await HasUnresolvedTakeBackAsync(db, card.Id, ct))
            throw new PosException(
                "It is not known whether that card payment was taken back, so it cannot pay for this.\n" +
                "Take the payment another way, and tell a manager: Administration → Settings → Card terminal.");
        return card;
    }

    /// <summary>
    /// A refund or take-back of this charge is on record without a result: it is being sent right now, or no
    /// answer came back. Either way the money may have gone back, so nothing else is done with the charge until
    /// an administrator has settled it.
    /// </summary>
    public static Task<bool> HasUnresolvedTakeBackAsync(PosDbContext db, long chargeId, CancellationToken ct) =>
        db.CardTransactions.AnyAsync(c => c.OriginalId == chargeId &&
            (c.Status == CardTransactionStatus.Pending || c.Status == CardTransactionStatus.Unknown), ct);

    /// <summary>Approved amount of a charge less approved refunds of it; zero when it was voided or never approved.</summary>
    public static async Task<decimal> RefundableAsync(PosDbContext db, long chargeId, CancellationToken ct)
    {
        var original = await db.CardTransactions.AsNoTracking().FirstOrDefaultAsync(c => c.Id == chargeId, ct);
        if (original is not { Kind: CardTransactionKind.Sale, Status: CardTransactionStatus.Approved, VoidedAt: null }) return 0m;
        var refunded = await db.CardTransactions.AsNoTracking()
            .Where(c => c.OriginalId == chargeId && c.Kind == CardTransactionKind.Refund && c.Status == CardTransactionStatus.Approved)
            .SumAsync(c => c.ApprovedAmount, ct) ?? 0m;
        return Math.Max(0m, (original.ApprovedAmount ?? 0m) - refunded);
    }

    /// <summary>
    /// An approved refund of exactly <paramref name="amount"/> that no return points at: the money went back, but
    /// the return could not be saved. The next return of that amount uses it instead of refunding the card twice.
    /// One that an administrator marked as checked was dealt with some other way and is left alone.
    /// </summary>
    public static Task<CardTransaction?> UnsavedRefundAsync(PosDbContext db, long chargeId, decimal amount, CancellationToken ct) =>
        UnsavedRefunds(db, chargeId).Where(c => c.ApprovedAmount == amount).OrderBy(c => c.Id).FirstOrDefaultAsync(ct);

    public static async Task<CardRefundState> RefundStateAsync(PosDbContext db, long chargeId, CancellationToken ct) => new(
        await RefundableAsync(db, chargeId, ct),
        await HasUnresolvedTakeBackAsync(db, chargeId, ct),
        await UnsavedRefunds(db, chargeId).Select(c => c.ApprovedAmount ?? 0m).ToListAsync(ct));

    private static IQueryable<CardTransaction> UnsavedRefunds(PosDbContext db, long chargeId) =>
        db.CardTransactions.AsNoTracking().Where(c =>
            c.OriginalId == chargeId && c.Kind == CardTransactionKind.Refund && c.Status == CardTransactionStatus.Approved
            && c.ReviewedAt == null && !db.Refunds.Any(r => r.CardTransactionId == c.Id));
}

public interface ICardTerminalService
{
    /// <summary>Card payments on this register go through Cardknox: on the card terminal, or on Cardknox's payment screen.</summary>
    Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Card payments on this register are typed or swiped on Cardknox's own payment screen, which opens on this
    /// computer for each charge: there is no card terminal.
    /// </summary>
    Task<bool> UsesPaymentScreenAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// This register only records card payments (terminal off, no key saved), so it cannot send money back to a
    /// card either: a card refund is given by hand there, as it always was.
    /// </summary>
    Task<bool> RefundsByHandAsync(CancellationToken cancellationToken = default);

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

    /// <summary>
    /// Sends <paramref name="amount"/> back to the card of an earlier charge (a return). No card or terminal is
    /// needed. When that amount already went back for a return that could not be saved, that refund is returned
    /// again and nothing is sent.
    /// </summary>
    Task<CardCharge> RefundAsync(long originalCardTransactionId, decimal amount, CancellationToken cancellationToken = default);

    /// <summary>Charges and refunds that are attached to nothing, and attempts whose outcome is unknown.</summary>
    Task<IReadOnlyList<CardAttentionItem>> GetNeedingAttentionAsync(CancellationToken cancellationToken = default);

    /// <summary>Dismisses an item from the attention list after an administrator has dealt with it.</summary>
    Task MarkReviewedAsync(long cardTransactionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Settles a refund or take-back that got no answer, after an administrator looked it up at Cardknox:
    /// <paramref name="wentThrough"/> says whether the money went back to the card.
    /// </summary>
    Task SettleAsync(long cardTransactionId, bool wentThrough, CancellationToken cancellationToken = default);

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

    public async Task<bool> UsesPaymentScreenAsync(CancellationToken cancellationToken = default) =>
        await settings.GetCardTerminalSettingsAsync(Terminal, cancellationToken) is { Enabled: true, IsScreen: true };

    public async Task<bool> RefundsByHandAsync(CancellationToken cancellationToken = default) =>
        !keys.HasKey && !(await settings.GetCardTerminalSettingsAsync(Terminal, cancellationToken)).Enabled;

    public async Task<CardCharge> ChargeAsync(decimal amount, IProgress<string>? status = null, CancellationToken cancelOnTerminal = default)
    {
        var user = Require(Permission.TakePayment, "take payments");
        if (amount <= 0 || amount > MaxAmount || decimal.Round(amount, 2) != amount)
            throw new CardDeclinedException("Enter the amount to charge to the card.");
        var (terminal, key) = await ReadyAsync();

        var row = await StartAsync(amount, user, terminal.IsSimulator);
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
            if (!await CanReverseAsync(db, original, cancellationToken)) return; // already taken back
        }

        RequireReference(original);
        var (terminal, key) = await ReadyAsync(original);
        // Checked again with the charge locked, and the attempt is on record before the lock is let go: from
        // here on no register can save a sale with this charge, whatever the gateway answers.
        var row = await StartTakeBackAsync(CardTransactionKind.Void, original.ApprovedAmount ?? original.Amount, original, user,
            (db, locked) => CanReverseAsync(db, locked, CancellationToken.None));
        if (row is null) return;

        var response = await RunAsync(row, new CardBridgeCall("voidrefund", terminal, key, row.Amount, row.Invoice, original.RefNum), null, default);
        if (!response.IsApproved)
            throw new CardDeclinedException(NotApprovedMessage(response, "The card payment was not taken back."));
    }

    /// <summary>False when the charge was already taken back (nothing to do). Throws when it must not be taken back.</summary>
    private static async Task<bool> CanReverseAsync(PosDbContext db, CardTransaction charge, CancellationToken ct)
    {
        if (charge.Kind != CardTransactionKind.Sale || charge.Status != CardTransactionStatus.Approved)
            throw new PosException("Only an approved card payment can be taken back.");
        if (charge.VoidedAt is not null) return false;
        if (await IsAttachedAsync(db, charge.Id, ct))
            throw new PosException("That card payment belongs to a saved sale. Use Returns to refund it.");
        if (await db.CardTransactions.AnyAsync(c => c.OriginalId == charge.Id && c.Status == CardTransactionStatus.Approved, ct))
            throw new PosException("Part of that card payment was already refunded.");
        if (await CardLedger.HasUnresolvedTakeBackAsync(db, charge.Id, ct))
            throw new PosException(
                "An earlier attempt to take this card payment back got no answer, so the money may already have gone back.\n" +
                "A manager must look it up at Cardknox and settle that attempt first: Administration → Settings → Card terminal.");
        return true;
    }

    public async Task<decimal> GetRefundableAsync(long cardTransactionId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await CardLedger.RefundableAsync(db, cardTransactionId, cancellationToken);
    }

    public async Task<CardCharge> RefundAsync(long originalCardTransactionId, decimal amount, CancellationToken cancellationToken = default)
    {
        var user = Require(Permission.ProcessReturns, "refund cards");
        if (amount <= 0 || decimal.Round(amount, 2) != amount)
            throw new CardDeclinedException("Enter the amount to refund to the card.");

        CardTransaction original;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken))
        {
            original = await db.CardTransactions.AsNoTracking().FirstOrDefaultAsync(c => c.Id == originalCardTransactionId, cancellationToken)
                ?? throw new PosException("The original card payment could not be found.");

            // The money already went back for a return that could not be saved: use that refund, send nothing.
            if (await CardLedger.UnsavedRefundAsync(db, original.Id, amount, cancellationToken) is { } unsaved)
            {
                logger.LogWarning(
                    "Card refund {Id} of {Amount} (ref {RefNum}) had no return saved for it; it is used for this return and nothing more is sent to the card",
                    unsaved.Id, amount, unsaved.RefNum);
                return new CardCharge(unsaved.Id, amount, original.CardLabel, unsaved.AuthCode, unsaved.RefNum, unsaved.IsSimulated);
            }
            if ((await CardLedger.RefundStateAsync(db, original.Id, cancellationToken)).SendProblem(amount) is { } problem)
                throw new CardDeclinedException(problem);
        }

        RequireReference(original);
        var (terminal, key) = await ReadyAsync(original);
        var whole = false;
        var row = await StartTakeBackAsync(CardTransactionKind.Refund, amount, original, user, async (db, locked) =>
        {
            // Again, now that the charge is locked: no other refund of it can start until this one is on record.
            var state = await CardLedger.RefundStateAsync(db, locked.Id, CancellationToken.None);
            if (state.SendProblem(amount) is { } problem) throw new CardDeclinedException(problem);
            // The whole charge with nothing refunded before: void it if it has not settled, so the customer
            // never sees the charge at all. Anything else is a refund of the amount.
            whole = amount == locked.ApprovedAmount && state.Refundable == locked.ApprovedAmount;
            return true;
        });
        var response = await RunAsync(row!,
            new CardBridgeCall(whole ? "voidrefund" : "refund", terminal, key, amount, row!.Invoice, original.RefNum), null, default);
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
            .Where(c => c.ReviewedAt == null)
            .Where(c =>
                // No answer came back: that will not change, so it is shown straight away.
                c.Status == CardTransactionStatus.Unknown ||
                // Anything younger than this may still be in progress on a payment screen.
                (c.CreatedAt < before && (
                    c.Status == CardTransactionStatus.Pending ||
                    (c.Status == CardTransactionStatus.Approved && c.Kind == CardTransactionKind.Sale && c.VoidedAt == null
                     && !db.Payments.Any(p => p.CardTransactionId == c.Id)
                     && !db.CustomerTransactions.Any(t => t.CardTransactionId == c.Id)) ||
                    (c.Status == CardTransactionStatus.Approved && c.Kind == CardTransactionKind.Refund
                     && !db.Refunds.Any(r => r.CardTransactionId == c.Id)))))
            .OrderByDescending(c => c.CreatedAt)
            .Take(100)
            .ToListAsync(cancellationToken);

        // Charges with a take-back that has no result: that line is settled first, then the charge.
        var unresolved = (await db.CardTransactions.AsNoTracking()
                .Where(c => c.OriginalId != null && (c.Status == CardTransactionStatus.Pending || c.Status == CardTransactionStatus.Unknown))
                .Select(c => c.OriginalId!.Value)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        return rows.Select(c =>
        {
            var approvedCharge = c is { Status: CardTransactionStatus.Approved, Kind: CardTransactionKind.Sale };
            var waiting = approvedCharge && unresolved.Contains(c.Id);
            var canSettle = IsUnresolvedTakeBack(c);
            var problem = c.Status switch
            {
                CardTransactionStatus.Approved when waiting =>
                    "The card was charged and no sale was saved for it. An attempt to take it back got no answer: settle that line first.",
                CardTransactionStatus.Approved when approvedCharge => "The card was charged, but no sale was saved for it.",
                CardTransactionStatus.Approved =>
                    "Money was refunded to the card, but the return was not saved. Do the return again (Returns, by card, the same items): nothing more is sent to the card.",
                _ when c.Kind == CardTransactionKind.Sale =>
                    "No answer came back. The card may have been charged: look this up in the Cardknox portal.",
                _ when c.Kind == CardTransactionKind.Void =>
                    "No answer came back when this card payment was taken back. Look it up in the Cardknox portal, then say whether the money went back.",
                _ => "No answer came back for this refund. Look it up in the Cardknox portal, then say whether the money went back.",
            };
            var card = c.CardType is null && c.MaskedCard is null && c.Original is { } o ? o.CardLabel : c.CardLabel;
            // A take-back with no answer has no reference of its own: the one to look up is the charge's.
            return new CardAttentionItem(c.Id, ToLocal(c.CreatedAt), c.TerminalName, c.User?.DisplayName ?? "", c.Kind, c.Status,
                c.ApprovedAmount ?? c.Amount, card, c.RefNum ?? (canSettle ? c.Original?.RefNum : null), problem,
                approvedCharge && !waiting, canSettle, !canSettle && !waiting);
        }).ToList();
    }

    public async Task MarkReviewedAsync(long cardTransactionId, CancellationToken cancellationToken = default)
    {
        var admin = Require(Permission.ManageSettings, "change settings");
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.CardTransactions.FirstOrDefaultAsync(c => c.Id == cardTransactionId, cancellationToken)
            ?? throw new PosException("That card transaction could not be found.");
        if (IsUnresolvedTakeBack(row))
            throw new PosException("Look this one up in the Cardknox portal and say whether the money went back.");
        if (row.Kind == CardTransactionKind.Sale && await CardLedger.HasUnresolvedTakeBackAsync(db, row.Id, cancellationToken))
            throw new PosException("An attempt to take this card payment back got no answer. Settle that line first.");
        row.ReviewedAt = clock.GetUtcNow().UtcDateTime;
        row.ReviewedById = admin.Id;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Admin {AdminId} marked card transaction {Id} ({Kind} {Status} {Amount}, ref {RefNum}) as checked",
            admin.Id, row.Id, row.Kind, row.Status, row.Amount, row.RefNum);
    }

    public async Task SettleAsync(long cardTransactionId, bool wentThrough, CancellationToken cancellationToken = default)
    {
        var admin = Require(Permission.ManageSettings, "change settings");
        var now = clock.GetUtcNow().UtcDateTime;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var originalId = await db.CardTransactions.AsNoTracking()
            .Where(c => c.Id == cardTransactionId).Select(c => c.OriginalId).FirstOrDefaultAsync(cancellationToken);
        // The charge first, as everything else that touches a charge and its take-backs does.
        var original = originalId is { } id ? await CardLedger.LockAsync(db, id, cancellationToken) : null;
        var row = await CardLedger.LockAsync(db, cardTransactionId, cancellationToken)
            ?? throw new PosException("That card transaction could not be found.");
        if (original is null || !IsUnresolvedTakeBack(row))
            throw new PosException("Only a refund or take-back that got no answer can be settled.");
        if (row.Status == CardTransactionStatus.Pending && row.CreatedAt > now - AttentionAfter)
            throw new PosException("That one may still be on its way to the card company. Try again in a few minutes.");

        var before = row.Status;
        if (wentThrough)
        {
            row.Status = CardTransactionStatus.Approved;
            row.ApprovedAmount = row.Amount;
            if (row.Kind == CardTransactionKind.Void) original.VoidedAt = now;
        }
        else
        {
            row.Status = CardTransactionStatus.Failed;
            // The charge is still with the store: it goes back on the list, to be taken back.
            if (row.Kind == CardTransactionKind.Void)
            {
                original.ReviewedAt = null;
                original.ReviewedById = null;
            }
        }
        row.CompletedAt ??= now;
        row.Message = Cut($"{(wentThrough ? "Went through" : "Did not go through")}: set by {admin.DisplayName} after checking Cardknox. {row.Message}", 500);
        // A refund that went through still has no return saved for it, so it stays on the list until one is.
        if (!(wentThrough && row.Kind == CardTransactionKind.Refund))
        {
            row.ReviewedAt = now;
            row.ReviewedById = admin.Id;
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        logger.LogWarning("Admin {AdminId} settled card {Kind} {Id} of {Amount} (was {Before}, charge {OriginalId}, ref {RefNum}) as {Outcome}",
            admin.Id, row.Kind, row.Id, row.Amount, before, original.Id, original.RefNum, wentThrough ? "went through" : "did not go through");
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

    private CardTransaction NewRow(CardTransactionKind kind, decimal amount, CardTransaction? original, User user, bool simulated)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return new CardTransaction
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
    }

    /// <summary>Records a charge before anything is sent, in its own transaction, so it survives whatever happens next.</summary>
    private async Task<CardTransaction> StartAsync(decimal amount, User user, bool simulated)
    {
        var row = NewRow(CardTransactionKind.Sale, amount, null, user, simulated);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            db.CardTransactions.Add(row);
            await db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without a record of it, nothing is sent to the terminal.
            logger.LogError(ex, "Could not record the card charge of {Amount} before sending it", amount);
            throw new CardDeclinedException("The card terminal was not used because the database could not be reached. Please try again.", ex);
        }
        return row;
    }

    /// <summary>
    /// Records a refund or take-back of <paramref name="original"/> before it is sent. The charge is locked while
    /// <paramref name="check"/> looks at it once more and the new row is saved; attaching a charge to a sale takes
    /// the same lock and refuses a charge that has such a row. So a charge is never taken back twice at once, and
    /// never while it is being used to pay for something. Returns null when the check finds nothing to do.
    /// </summary>
    private async Task<CardTransaction?> StartTakeBackAsync(
        CardTransactionKind kind, decimal amount, CardTransaction original, User user, Func<PosDbContext, CardTransaction, Task<bool>> check)
    {
        var row = NewRow(kind, amount, original, user, original.IsSimulated);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var locked = await CardLedger.LockAsync(db, original.Id, CancellationToken.None)
                ?? throw new PosException("That card payment could not be found.");
            if (!await check(db, locked)) return null;
            // Only the new row is saved here; the charge itself is not changed.
            db.Entry(locked).State = EntityState.Detached;
            db.CardTransactions.Add(row);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        catch (Exception ex) when (ex is not PosException and not OperationCanceledException)
        {
            // Without a record of it, nothing is sent.
            logger.LogError(ex, "Could not record the card {Kind} of {Amount} for charge {OriginalId} before sending it", kind, amount, original.Id);
            throw new CardDeclinedException("Nothing was sent to the card because the database could not be reached. Please try again.", ex);
        }
        return row;
    }

    /// <summary>Sends the request and writes the answer onto the row. Never leaves a row "Pending" behind.</summary>
    private async Task<CardBridgeResponse> RunAsync(
        CardTransaction row, CardBridgeCall call, IProgress<string>? status, CancellationToken cancelOnTerminal)
    {
        CardBridgeResponse? response = null;
        string? noAnswer = null;
        var unknown = false;
        Exception? cause = null;
        try
        {
            response = await bridge.RunAsync(call, status, cancelOnTerminal);
            // The helper answered, but only to say that the request went out and nothing came back.
            if (response.IsUnknown)
            {
                noAnswer = string.IsNullOrWhiteSpace(response.Error) ? "No answer came back from the card terminal." : response.Error.Trim();
                unknown = true;
            }
        }
        catch (CardBridgeException ex)
        {
            noAnswer = ex.Message;
            unknown = ex.OutcomeUnknown;
            cause = ex;
        }

        if (response is null || noAnswer is not null)
        {
            row.Status = unknown ? CardTransactionStatus.Unknown : CardTransactionStatus.Failed;
            row.Message = Cut(noAnswer, 500);
            await FinishAsync(row);
            logger.LogError(cause, "Card {Kind} {Id} of {Amount} got no answer (invoice {Invoice}, outcome unknown: {Unknown}): {Message}",
                row.Kind, row.Id, row.Amount, row.Invoice, unknown, noAnswer);
            if (!unknown)
                throw new CardDeclinedException(noAnswer ?? "The card terminal gave no answer.", cause);
            throw new CardOutcomeUnknownException(row.Kind == CardTransactionKind.Sale
                ? $"{noAnswer}\nThe card MAY have been charged {row.Amount:C}. Do not charge it again until a manager has checked (Administration → Settings → Card terminal)."
                : $"{noAnswer}\nThe {row.Amount:C} MAY have gone back to the card. Ask a manager to check (Administration → Settings → Card terminal).", cause);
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

    private static bool IsUnresolvedTakeBack(CardTransaction c) =>
        c.Kind != CardTransactionKind.Sale && c.OriginalId is not null &&
        c.Status is CardTransactionStatus.Pending or CardTransactionStatus.Unknown;

    private static async Task<bool> IsAttachedAsync(PosDbContext db, long id, CancellationToken ct) =>
        await db.Payments.AnyAsync(p => p.CardTransactionId == id, ct) ||
        await db.CustomerTransactions.AnyAsync(t => t.CardTransactionId == id, ct);

    private static CardCharge ToCharge(CardTransaction row) =>
        new(row.Id, row.ApprovedAmount ?? row.Amount, row.CardLabel, row.AuthCode, row.RefNum, row.IsSimulated);

    private static string NotApprovedMessage(CardBridgeResponse response, string consequence)
    {
        var reason = string.IsNullOrWhiteSpace(response.Error) ? "No reason was given." : response.Error.Trim();
        // What Cardknox answers when the saved key is wrong or was withdrawn: not something a cashier can read.
        if (reason.Contains("Key Not Found", StringComparison.OrdinalIgnoreCase))
            reason += "\nCardknox does not accept the key saved on this register. An administrator enters it in Administration → Settings → Card terminal.";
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
