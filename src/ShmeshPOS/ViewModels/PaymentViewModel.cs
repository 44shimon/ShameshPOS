using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Models;
using ShmeshPOS.Services;

namespace ShmeshPOS.ViewModels;

public partial class PaymentMethodOptionViewModel(PaymentMethod method) : ObservableObject
{
    public PaymentMethod Method { get; } = method;
    public string Name => Method.Name;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>A part of a split payment, taken before the sale is completed.</summary>
/// <param name="Card">The approved charge, when this part was taken on the card terminal: real money has already moved.</param>
public sealed record PartPayment(PaymentMethod Method, decimal Amount, CardCharge? Card = null)
{
    public string Name => Card is { } card ? $"{Method.Name} ({card.CardLabel})" : Method.Name;
}

/// <summary>What to tell the cashier when a card charge was not, or may not have been, taken back.</summary>
/// <param name="Unknown">
/// No answer came back, so the money may or may not have gone back. Such a charge can no longer pay for
/// anything (the POS refuses it), and an administrator has to settle it.
/// </param>
public sealed record CardReversalFailure(string Message, bool Unknown);

/// <summary>Taking back a card charge that ended up paying for nothing, with a message for the cashier when that fails.</summary>
public static class CardReversal
{
    /// <summary>Returns null when the charge was taken back, otherwise what to tell the cashier.</summary>
    public static async Task<CardReversalFailure?> TryAsync(ICardTerminalService cards, CardCharge charge, ILogger logger)
    {
        string reason;
        var unknown = false;
        try
        {
            await cards.ReverseAsync(charge.CardTransactionId);
            return null;
        }
        catch (CardOutcomeUnknownException ex)
        {
            reason = ex.Message;
            unknown = true;
        }
        catch (PosException ex)
        {
            reason = ex.Message;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Taking back card transaction {Id} failed unexpectedly", charge.CardTransactionId);
            reason = "Something went wrong.";
        }
        logger.LogError("Card transaction {Id} ({Amount} on {Card}, ref {RefNum}) was {Outcome}: {Reason}",
            charge.CardTransactionId, charge.Amount, charge.CardLabel, charge.RefNum, unknown ? "MAYBE taken back (no answer)" : "NOT taken back", reason);
        return new CardReversalFailure(unknown
            ? $"It is not known whether {charge.Amount:C} on {charge.CardLabel} (reference {charge.RefNum}) was taken back:\n{reason}"
            : $"{charge.Amount:C} on {charge.CardLabel} (reference {charge.RefNum}) was NOT taken back:\n{reason}", unknown);
    }
}

/// <summary>
/// F8 payment overlay for the current cart. The sale can be paid in parts (e.g. some cash, the rest by card):
/// an amount below what is due is added as a part, and the part that covers the rest completes the sale.
/// Nothing is saved until then; all parts are written in the sale's single transaction.
/// </summary>
public partial class PaymentViewModel : ObservableObject, IKeyboardHandler
{
    private readonly ISaleService _saleService;
    private readonly IDialogService _dialogs;
    private readonly ILogger _logger;
    private readonly IReadOnlyList<SaleLineInput> _lines;
    private readonly Discount? _saleDiscount;
    private readonly ICardTerminalService? _cardTerminal;
    private CancellationTokenSource? _cardCancel;
    private readonly bool _cardOnScreen;

    /// <param name="cardTerminal">
    /// Given when card payments on this register go through the card terminal; null when cards are taken on a
    /// separate terminal and only recorded here.
    /// </param>
    /// <param name="cardOnScreen">
    /// There is no terminal: the card is typed or swiped on Cardknox's payment screen, which opens over the POS.
    /// </param>
    public PaymentViewModel(
        IReadOnlyList<SaleLineInput> lines,
        decimal total,
        IReadOnlyList<PaymentMethod> methods,
        CustomerAccount? customer,
        ISaleService saleService,
        IDialogService dialogs,
        ILogger logger,
        Discount? saleDiscount = null,
        ICardTerminalService? cardTerminal = null,
        bool cardOnScreen = false)
    {
        _cardOnScreen = cardOnScreen && cardTerminal is not null;
        _lines = lines;
        _saleDiscount = saleDiscount;
        _cardTerminal = cardTerminal;
        _saleService = saleService;
        _dialogs = dialogs;
        _logger = logger;
        Total = total;
        Customer = customer;
        // Charging to an account is only offered once a customer is attached to the sale.
        Methods = methods
            .Where(m => m.Kind != PaymentKind.Account || customer is not null)
            .Select(m => new PaymentMethodOptionViewModel(m)).ToList();
        Parts.CollectionChanged += (_, _) => OnPartsChanged();
        OnPartsChanged();
        SelectMethod(Methods.FirstOrDefault(m => m.Method.Kind == PaymentKind.Cash) ?? Methods.FirstOrDefault());
    }

    public decimal Total { get; }
    public CustomerAccount? Customer { get; }
    public bool HasCustomer => Customer is not null;
    public IReadOnlyList<PaymentMethodOptionViewModel> Methods { get; }

    /// <summary>Parts already taken (split payment), oldest first.</summary>
    public ObservableCollection<PartPayment> Parts { get; } = [];
    public bool HasParts => Parts.Count > 0;

    /// <summary>What is still to be paid.</summary>
    public decimal Remaining => Total - Parts.Sum(p => p.Amount);

    [ObservableProperty]
    private IReadOnlyList<decimal> _quickCashAmounts = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCash), nameof(IsAccount), nameof(IsCardOrOther), nameof(AmountLabel))]
    [NotifyPropertyChangedFor(nameof(AmountApplied), nameof(Change), nameof(AmountShort), nameof(Problem), nameof(CanComplete),
        nameof(CompletesSale), nameof(ActionText), nameof(UsesCardTerminal), nameof(CardInstruction))]
    private PaymentMethodOptionViewModel? _selectedMethod;

    /// <summary>Cash received (cash), or the amount for this part (card, other, account). Blank means "all that is due".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EnteredAmount), nameof(AmountApplied), nameof(Change), nameof(AmountShort), nameof(Problem))]
    [NotifyPropertyChangedFor(nameof(CanComplete), nameof(CompletesSale), nameof(ActionText))]
    private string _amountText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanComplete))]
    private bool _isBusy;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>Shown over the screen while busy.</summary>
    [ObservableProperty]
    private string _busyText = "Completing sale…";

    /// <summary>The customer is at the card terminal; the wait can be cancelled.</summary>
    [ObservableProperty]
    private bool _isWaitingForCard;

    public bool IsCash => SelectedMethod?.Method.Kind == PaymentKind.Cash;
    public bool IsAccount => SelectedMethod?.Method.Kind == PaymentKind.Account;
    public bool IsCardOrOther => SelectedMethod is not null && !IsCash && !IsAccount;

    /// <summary>The selected method charges the card on the card terminal, from here.</summary>
    public bool UsesCardTerminal => _cardTerminal is not null && SelectedMethod?.Method.Kind == PaymentKind.Card;

    public string CardInstruction => !UsesCardTerminal
        ? "Process the amount on the card terminal, then press COMPLETE. Enter less to pay the rest another way."
        : _cardOnScreen
            ? "Press CHARGE: Cardknox's payment screen opens. Type the card there, or swipe it on the swiper. Enter less to pay the rest another way."
            : "Press CHARGE, then the customer taps, inserts or swipes the card on the terminal. Enter less to pay the rest another way.";
    public string AmountLabel => IsCash ? "CASH RECEIVED" : "AMOUNT (blank = all that is due)";

    public decimal? EnteredAmount =>
        decimal.TryParse(AmountText, NumberStyles.Number, CultureInfo.CurrentCulture, out var value) && value >= 0
            ? SaleCalculator.RoundMoney(value)
            : null;

    /// <summary>What this part pays towards the sale.</summary>
    public decimal? AmountApplied => IsCash
        ? EnteredAmount is { } cash ? Math.Min(cash, Remaining) : Remaining == 0 ? 0m : null
        : EnteredAmount ?? Remaining;

    public decimal? Change => IsCash && EnteredAmount is { } received ? SaleCalculator.CalculateChange(Remaining, received) : null;

    /// <summary>How much more is needed after this part; null once it covers what is due.</summary>
    public decimal? AmountShort => AmountApplied is { } applied && applied < Remaining && applied > 0 ? Remaining - applied : null;

    /// <summary>This part pays everything that is still due.</summary>
    public bool CompletesSale => AmountApplied is { } applied && applied == Remaining;

    public string ActionText => UsesCardTerminal && AmountApplied is > 0 ? $"CHARGE {AmountApplied:C}"
        : CompletesSale ? "COMPLETE"
        : AmountApplied is > 0 ? $"ADD {AmountApplied:C}" : "COMPLETE";

    /// <summary>Why this part can't be taken, or null when it can.</summary>
    public string? Problem
    {
        get
        {
            if (SelectedMethod is null) return null;
            // Checked here, before anything is taken: a card part is charged the moment it is added, and a sale
            // with too many parts could never be saved afterwards.
            if (Remaining > 0 && Parts.Count >= SaleService.MaxPayments)
                return $"A sale can be paid in at most {SaleService.MaxPayments} parts. Remove one to pay another way.";
            if (Remaining > 0 && Parts.Count == SaleService.MaxPayments - 1 && AmountApplied is { } last && last > 0 && last < Remaining)
                return $"This is the last of the {SaleService.MaxPayments} parts a sale can have: it must pay the whole {Remaining:C} still due.";
            if (!IsCash && EnteredAmount is { } amount && amount > Remaining)
                return $"That's more than the {Remaining:C} still due.";
            if (IsAccount && Parts.Any(p => p.Method.Kind == PaymentKind.Account))
                return "The account is already charged for part of this sale.";
            if (IsAccount && Customer is { } c && AmountApplied is { } charge && charge > c.AvailableCredit)
                return $"Over the limit: {c.Name} has only {c.AvailableCredit:C} available (limit {c.CreditLimit:C}). Charge part and pay the rest another way.";
            return null;
        }
    }

    public bool CanComplete => !IsBusy && SelectedMethod is not null && Problem is null
        && AmountApplied is { } applied && (applied > 0 || Remaining == 0)
        && (!IsAccount || Customer is not null);

    /// <summary>Raised after the sale has been committed to the database.</summary>
    public event EventHandler<CompletedSale>? Completed;
    public event EventHandler? Cancelled;

    private void OnPartsChanged()
    {
        QuickCashAmounts = Remaining > 0 ? BuildQuickCashAmounts(Remaining) : [];
        OnPropertyChanged(nameof(HasParts));
        OnPropertyChanged(nameof(Remaining));
        OnPropertyChanged(nameof(AmountApplied));
        OnPropertyChanged(nameof(Change));
        OnPropertyChanged(nameof(AmountShort));
        OnPropertyChanged(nameof(Problem));
        OnPropertyChanged(nameof(CompletesSale));
        OnPropertyChanged(nameof(ActionText));
        OnPropertyChanged(nameof(CanComplete));
    }

    [RelayCommand]
    private void SelectMethod(PaymentMethodOptionViewModel? option)
    {
        if (IsBusy || option is null) return;
        foreach (var m in Methods) m.IsSelected = m == option;
        SelectedMethod = option;
        AmountText = "";
        ErrorMessage = null;
    }

    [RelayCommand]
    private void QuickCash(decimal amount)
    {
        if (IsBusy) return;
        SelectMethod(Methods.FirstOrDefault(m => m.Method.Kind == PaymentKind.Cash));
        AmountText = amount.ToString("0.00", CultureInfo.CurrentCulture);
    }

    [RelayCommand]
    private void Keypad(string key)
    {
        if (IsBusy || SelectedMethod is null) return;
        var decimalSeparator = CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator;
        AmountText = key switch
        {
            "BKSP" => AmountText.Length > 0 ? AmountText[..^1] : "",
            "CLR" => "",
            "." when AmountText.Contains(decimalSeparator) => AmountText,
            "." => (AmountText.Length == 0 ? "0" : AmountText) + decimalSeparator,
            _ when AmountText.Length >= 9 => AmountText,
            _ => AmountText + key,
        };
    }

    [RelayCommand]
    private async Task RemovePartAsync(PartPayment? part)
    {
        if (IsBusy || part is null) return;

        if (part.Card is { } charge)
        {
            // Charged through the card terminal: removing it gives the money back.
            if (!await _dialogs.ConfirmAsync("Remove Card Payment",
                    $"Take back the {charge.Amount:C} charged to {charge.CardLabel}?", "Take Back", "Keep"))
                return;
            IsBusy = true;
            BusyText = "Taking back the card payment…";
            try
            {
                var failure = await CardReversal.TryAsync(_cardTerminal!, charge, _logger);
                if (failure is { Unknown: false })
                {
                    ErrorMessage = $"{failure.Message}\nThe payment is kept.";
                }
                else
                {
                    // Taken back, or nobody knows: either way this charge can no longer pay for the sale.
                    Parts.Remove(part);
                    ErrorMessage = failure is null ? null : $"{failure.Message}\n{CardGoneNote}";
                }
            }
            finally
            {
                IsBusy = false;
            }
            return;
        }

        if (part.Method.Kind != PaymentKind.Cash && !await _dialogs.ConfirmAsync("Remove Payment",
                $"Remove {part.Name} {part.Amount:C}?\nIf the card was already charged, reverse it on the card terminal.", "Remove", "Keep"))
            return;
        Parts.Remove(part);
        ErrorMessage = null;
    }

    /// <summary>
    /// COMPLETE / CHARGE / Enter: takes this part, and completes the sale when it covers what is due. A card
    /// on the card terminal is charged first; once approved it is a part like any other, already paid.
    /// </summary>
    [RelayCommand]
    private async Task CompleteAsync()
    {
        if (!CanComplete || SelectedMethod is null || AmountApplied is not { } applied) return;
        var method = SelectedMethod.Method;

        if (UsesCardTerminal && applied > 0)
        {
            if (await ChargeCardAsync(applied) is not { } charge) return;
            Parts.Add(new PartPayment(method, charge.Amount, charge));
            AmountText = "";
            // More is due: a split payment, or (rarely) the card was approved for less than was asked.
            if (Remaining > 0) return;
            await FinishSaleAsync(null);
            return;
        }

        // Everything is already paid by parts (the card was charged but saving the sale failed): just save.
        if (Remaining == 0 && Parts.Count > 0)
        {
            await FinishSaleAsync(null);
            return;
        }

        if (!CompletesSale)
        {
            Parts.Add(new PartPayment(method, applied));
            AmountText = "";
            ErrorMessage = null;
            // Most splits are some cash, then the rest on a card: suggest the next method.
            if (IsCash) SelectMethod(Methods.FirstOrDefault(m => m.Method.Kind == PaymentKind.Card) ?? SelectedMethod);
            return;
        }

        await FinishSaleAsync(IsCash ? new PaymentInput(method.Id, applied, EnteredAmount ?? applied) : new PaymentInput(method.Id, applied));
    }

    /// <summary>Saves the sale, paid by the parts taken so far plus <paramref name="last"/> (the part on screen), if any.</summary>
    private async Task FinishSaleAsync(PaymentInput? last)
    {
        IsBusy = true;
        BusyText = "Completing sale…";
        ErrorMessage = null;
        try
        {
            var payments = Parts
                .Select(p => new PaymentInput(p.Method.Id, p.Amount, p.Method.Kind == PaymentKind.Cash ? p.Amount : null, p.Card?.CardTransactionId))
                .ToList();
            if (last is not null) payments.Add(last);
            var sale = await _saleService.CompleteSaleAsync(new CompleteSaleRequest(_lines, payments, Customer?.Id, _saleDiscount));
            Completed?.Invoke(this, sale);
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message + CardKeptNote;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error completing payment");
            ErrorMessage = "Unable to complete the sale.\nPlease try again." + CardKeptNote;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Added when a take-back got no answer: the charge is off the sale whatever happened to the money.</summary>
    private const string CardGoneNote = "That card payment can no longer pay for this sale. Take the payment another way.";

    /// <summary>Added to a failed save when a card has already been charged, so the cashier knows it is not lost.</summary>
    private string CardKeptNote => Parts.Any(p => p.Card is not null)
        ? "\nThe card payment is kept: press COMPLETE to try again, or Cancel to take it back."
        : "";

    /// <summary>Charges the card on the terminal and waits for the customer. Returns null (with a message) when it was not charged.</summary>
    private async Task<CardCharge?> ChargeCardAsync(decimal amount)
    {
        IsBusy = true;
        IsWaitingForCard = true;
        BusyText = CardWaitText.For(amount, _cardOnScreen);
        ErrorMessage = null;
        _cardCancel = new CancellationTokenSource();
        try
        {
            // Cardknox's screen shows its own progress; what to do with it stays on the POS behind it.
            var progress = new Progress<string>(text =>
            {
                if (IsWaitingForCard && !_cardOnScreen) BusyText = $"CARD  {amount:C}\n{text}";
            });
            return await _cardTerminal!.ChargeAsync(amount, progress, _cardCancel.Token);
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error charging the card terminal");
            ErrorMessage = "The card terminal could not be used.\nPlease try again.";
            return null;
        }
        finally
        {
            IsWaitingForCard = false;
            IsBusy = false;
            _cardCancel.Dispose();
            _cardCancel = null;
        }
    }

    /// <summary>Stops waiting for a card. The terminal answers "cancelled", or "approved" if the card got in first.</summary>
    [RelayCommand]
    private void CancelCard()
    {
        if (!IsWaitingForCard || _cardCancel is not { IsCancellationRequested: false } cancel) return;
        cancel.Cancel();
        BusyText = CardWaitText.Cancelling(_cardOnScreen);
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        // At the card terminal, Esc / Cancel stops waiting for the card.
        if (IsWaitingForCard)
        {
            CancelCard();
            return;
        }
        // Once the sale is being written, the cashier must wait for the result.
        if (IsBusy) return;

        var charged = Parts.Where(p => p.Card is not null).ToList();
        // Taken on a separate device (another card machine, a gift card …): only the cashier can reverse those.
        var byHand = Parts.Where(p => p.Card is null && p.Method.Kind is PaymentKind.Card or PaymentKind.Other).ToList();
        if (charged.Count > 0)
        {
            var question = $"{charged.Sum(p => p.Amount):C} was already charged to the card.\nCancelling takes it back.";
            if (byHand.Count > 0)
                question += $"\n\n{string.Join(", ", byHand.Select(p => $"{p.Name} {p.Amount:C}"))} was taken separately and is NOT taken back from here: reverse it by hand.";
            if (!await _dialogs.ConfirmAsync("Cancel Payment", question, "Cancel and Take Back", "Keep Paying"))
                return;

            IsBusy = true;
            BusyText = "Taking back the card payment…";
            var kept = new List<string>();
            var unknown = new List<string>();
            try
            {
                foreach (var part in charged)
                {
                    var failure = await CardReversal.TryAsync(_cardTerminal!, part.Card!, _logger);
                    if (failure is { Unknown: false })
                    {
                        kept.Add(failure.Message);
                        continue;
                    }
                    // Taken back, or nobody knows: either way this charge can no longer pay for the sale.
                    Parts.Remove(part);
                    if (failure is not null) unknown.Add(failure.Message);
                }
            }
            finally
            {
                IsBusy = false;
            }

            if (kept.Count > 0)
            {
                // Leaving anyway is allowed (the terminal may be unreachable); the charge then shows up for a manager.
                if (!await _dialogs.ConfirmAsync("Card Payment NOT Taken Back",
                        string.Join("\n\n", kept.Concat(unknown)) +
                        "\n\nStay to try again or to complete the sale. If you leave, a manager must take it back in Administration → Settings → Card terminal.",
                        "Leave Anyway", "Stay"))
                {
                    if (unknown.Count > 0) ErrorMessage = $"{string.Join("\n\n", unknown)}\n{CardGoneNote}";
                    return;
                }
            }
            else if (unknown.Count > 0)
            {
                await _dialogs.ShowMessageAsync("Card Payment May Not Be Taken Back",
                    string.Join("\n\n", unknown) + "\n\nThe payment is cancelled. Tell a manager now.");
            }
        }
        else if (byHand.Count > 0 && !await _dialogs.ConfirmAsync("Cancel Payment",
                     "Part of this sale was already paid by card.\nReverse it on the card terminal, then cancel.", "Cancel Payment", "Keep Paying"))
        {
            return;
        }
        Cancelled?.Invoke(this, EventArgs.Empty);
    }

    public bool HandleKey(Key key, bool textInputFocused)
    {
        // While a card is being charged or the sale is being written, only Esc does anything. A card swiped on
        // a USB swiper is typed like a keyboard: if it ever lands here and not in Cardknox's screen, none of it
        // may reach the amount box.
        if (IsBusy)
        {
            if (key == Key.Escape) CancelCommand.Execute(null);
            return true;
        }

        switch (key)
        {
            case Key.Escape:
                CancelCommand.Execute(null);
                return true;
            case Key.Enter:
                CompleteCommand.Execute(null);
                return true;
            case Key.F8:
                // Never let a second F8 press submit the payment.
                return true;
        }

        if (!textInputFocused && KeyInput.ToDigit(key) is { } digit)
        {
            Keypad(digit.ToString());
            return true;
        }
        // Leave editing keys to the amount box; swallow other shortcuts so the POS underneath stays put.
        return !textInputFocused || key is >= Key.F1 and <= Key.F24;
    }

    /// <summary>Exact amount plus the likely bills above it, e.g. $7.25 → 7.25, 8, 10, 20, 50.</summary>
    public static IReadOnlyList<decimal> BuildQuickCashAmounts(decimal total)
    {
        var amounts = new SortedSet<decimal> { total };
        foreach (var step in new[] { 1m, 5m, 10m, 20m, 50m, 100m })
            amounts.Add(Math.Ceiling(total / step) * step);
        return amounts.Take(5).ToList();
    }
}
