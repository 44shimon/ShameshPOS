using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Models;
using ShmeshPOS.Services;

namespace ShmeshPOS.ViewModels.Admin;

/// <summary>
/// Settings → Card terminal (this register only): how the card is read (a terminal, or Cardknox's payment
/// screen), the terminal model and how it is connected, the Cardknox key, a test, and the card transactions
/// an administrator has to look at.
/// </summary>
public partial class SettingsAdminViewModel
{
    public const string ConnectionAuto = "USB (found automatically)";
    public const string ConnectionCom = "COM port";
    public const string ConnectionNetwork = "Network (IP address)";

    public const string EntryTerminal = "On a card terminal";
    public const string EntryScreen = "On Cardknox's payment screen (type the card, or swipe it on a USB swiper)";

    private ICardTerminalService? _cards;
    private ICardKeyStore? _cardKeys;
    private bool _allowCardSimulator;

    /// <summary>False when this build has no card terminal support wired in; the section is then hidden.</summary>
    public bool HasCardTerminal => _cards is not null && _cardKeys is not null;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private bool _cardEnabled;

    /// <summary><see cref="EntryTerminal"/> or <see cref="EntryScreen"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty), nameof(IsCardScreen), nameof(ShowCardTerminalFields), nameof(IsCardSimulator),
        nameof(ShowCardCom), nameof(ShowCardNetwork), nameof(CardTestLabel), nameof(CardTestBusyText), nameof(CardTestHint))]
    private string _cardEntry = EntryTerminal;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty), nameof(IsCardSimulator), nameof(ShowCardCom), nameof(ShowCardNetwork))]
    private string _cardDevice = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty), nameof(ShowCardCom), nameof(ShowCardNetwork))]
    private string _cardConnection = ConnectionAuto;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private string _cardComPort = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private string _cardBaud = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private string _cardIpAddress = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private string _cardPort = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private bool _cardShowWindow;

    /// <summary>A new key typed or pasted in; saved (and cleared from the screen) by Save. The saved key is never shown.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private string _cardKeyText = "";

    [ObservableProperty] private string _cardKeyStatus = "";
    [ObservableProperty] private bool _hasCardKey;
    [ObservableProperty] private IReadOnlyList<string> _cardDevices = [];
    [ObservableProperty] private bool _isTestingCard;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCardAttention))]
    private IReadOnlyList<CardAttentionItem> _cardAttention = [];

    public IReadOnlyList<string> CardConnections { get; } = [ConnectionAuto, ConnectionCom, ConnectionNetwork];
    public IReadOnlyList<string> CardEntries { get; } = [EntryTerminal, EntryScreen];

    /// <summary>No terminal: the card is typed or swiped on Cardknox's own payment screen.</summary>
    public bool IsCardScreen => CardEntry == EntryScreen;

    /// <summary>The model, connection and troubleshooting window only mean something for a terminal.</summary>
    public bool ShowCardTerminalFields => !IsCardScreen;

    public bool IsCardSimulator => !IsCardScreen && string.Equals(CardDevice.Trim(), CardTerminalSettings.SimulatorDevice, StringComparison.OrdinalIgnoreCase);
    public bool ShowCardCom => !IsCardScreen && !IsCardSimulator && CardConnection == ConnectionCom;
    public bool ShowCardNetwork => !IsCardScreen && !IsCardSimulator && CardConnection == ConnectionNetwork;
    public bool HasCardAttention => CardAttention.Count > 0;

    public string CardTestLabel => IsCardScreen ? "Test Key" : "Test Terminal";
    public string CardTestBusyText => IsCardScreen ? "Checking the key with Cardknox…" : "Talking to the card terminal…";
    public string CardTestHint => IsCardScreen
        ? "The test checks the key with Cardknox, using what is on this screen. It charges nothing and does not open Cardknox's payment screen."
        : "The test checks the key with Cardknox and shows a message on the terminal, using what is on this screen. It charges nothing.";

    private string CardSnapshot() => string.Join("|", CardEnabled, CardEntry, CardDevice, CardConnection, CardComPort, CardBaud, CardIpAddress, CardPort,
        CardShowWindow, CardKeyText.Length > 0);

    private async Task LoadCardAsync()
    {
        if (!HasCardTerminal) return;
        var card = await _settings.GetCardTerminalSettingsAsync(TerminalName);

        var devices = CardTerminalSettings.KnownDevices.ToList();
        if (_allowCardSimulator) devices.Add(CardTerminalSettings.SimulatorDevice);
        if (card.Device.Length > 0 && !card.IsScreen && !devices.Contains(card.Device, StringComparer.OrdinalIgnoreCase)) devices.Add(card.Device);
        CardDevices = devices;

        CardEnabled = card.Enabled;
        CardEntry = card.IsScreen ? EntryScreen : EntryTerminal;
        CardDevice = card.IsScreen ? "" : card.Device;
        CardConnection = card.Connection switch
        {
            Services.CardConnection.Com => ConnectionCom,
            Services.CardConnection.Network => ConnectionNetwork,
            _ => ConnectionAuto,
        };
        CardComPort = card.ComPort;
        CardBaud = card.Baud;
        CardIpAddress = card.IpAddress;
        CardPort = card.Port;
        CardShowWindow = card.ShowVendorWindow;
        CardKeyText = "";
        RefreshCardKeyStatus();
        await RefreshCardAttentionAsync();
    }

    private void RefreshCardKeyStatus()
    {
        HasCardKey = _cardKeys!.HasKey;
        CardKeyStatus = !HasCardKey ? "No key is saved for this Windows account."
            : _cardKeys.Hint is { } hint ? $"A key ending in …{hint} is saved for this Windows account."
            : "The saved key cannot be read (it may have been copied from another computer or Windows account). Enter it again.";
    }

    private async Task RefreshCardAttentionAsync()
    {
        try
        {
            CardAttention = await _cards!.GetNeedingAttentionAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not load the card transactions that need attention");
        }
    }

    /// <summary>The card terminal settings as they are on screen.</summary>
    private CardTerminalSettings CardOnScreen() => new CardTerminalSettings(
        CardEnabled, IsCardScreen ? CardTerminalSettings.ScreenDevice : CardDevice,
        CardConnection == ConnectionCom ? Services.CardConnection.Com
            : CardConnection == ConnectionNetwork ? Services.CardConnection.Network
            : Services.CardConnection.Auto,
        CardComPort, CardBaud, CardIpAddress, CardPort, CardShowWindow).Normalized();

    /// <summary>Why the card section can't be saved, or null. Checked before anything on the screen is saved.</summary>
    private string? CardProblem()
    {
        if (!HasCardTerminal) return null;
        var card = CardOnScreen();
        if (card.Problem(_allowCardSimulator) is { } problem) return $"Card terminal: {problem}";
        try
        {
            if (CardKeyText.Trim().Length > 0) DpapiCardKeyStore.Validate(CardKeyText);
        }
        catch (PosException ex)
        {
            return ex.Message;
        }
        if (card is { Enabled: true, IsSimulator: false } && CardKeyText.Trim().Length == 0 && _cardKeys!.Load() is null)
            return "Card terminal: enter the Cardknox key before turning card payments on.";
        return null;
    }

    private async Task SaveCardAsync()
    {
        if (!HasCardTerminal) return;
        // The key first: turning the terminal on without a usable key would only give cashiers an error.
        if (CardKeyText.Trim().Length > 0)
        {
            _cardKeys!.Save(CardKeyText);
            _logger.LogInformation("A new Cardknox key was saved for register {Terminal}", TerminalName);
            CardKeyText = "";
        }
        await _settings.SaveCardTerminalSettingsAsync(TerminalName, CardOnScreen());
        RefreshCardKeyStatus();
    }

    [RelayCommand]
    private async Task RemoveCardKeyAsync()
    {
        if (!HasCardTerminal || !HasCardKey) return;
        ErrorMessage = null;
        StatusMessage = null;
        if (CardEnabled && !IsCardSimulator)
        {
            ErrorMessage = "Turn card payments off and save first; they cannot work without the key.";
            return;
        }
        if (!await _dialogs.ConfirmAsync("Remove the Cardknox Key",
                "Remove the key saved for this Windows account?\nCard payments taken through this register can then no longer be refunded from here until a key is entered again.",
                "Remove Key", "Keep"))
            return;
        try
        {
            _cardKeys!.Clear();
            _logger.LogInformation("The Cardknox key was removed from register {Terminal}", TerminalName);
            StatusMessage = "The key was removed.";
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
        }
        RefreshCardKeyStatus();
    }

    /// <summary>Checks the key and shows a message on the terminal, using what is on screen (saved or not). Charges nothing.</summary>
    [RelayCommand]
    private async Task TestCardTerminalAsync()
    {
        if (!HasCardTerminal || IsTestingCard) return;
        ErrorMessage = null;
        StatusMessage = null;
        IsTestingCard = true;
        try
        {
            var answer = await _cards!.TestAsync(CardOnScreen(), CardKeyText);
            StatusMessage = $"Card terminal: {answer}";
        }
        catch (PosException ex)
        {
            ErrorMessage = $"Card terminal test failed: {ex.Message}";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Card terminal test failed unexpectedly");
            ErrorMessage = "The card terminal test failed. See the log for details.";
        }
        finally
        {
            IsTestingCard = false;
        }
    }

    /// <summary>Gives back a charge that paid for nothing (void if the batch is open, else a refund).</summary>
    [RelayCommand]
    private async Task ReverseCardAsync(CardAttentionItem? item)
    {
        if (!HasCardTerminal || item is not { CanReverse: true } || IsTestingCard) return;
        ErrorMessage = null;
        StatusMessage = null;
        if (!await _dialogs.ConfirmAsync("Take Back Card Payment",
                $"Give {item.Amount:C} back to {item.CardLabel}?\nCharged {item.Time:ddd d MMM, h:mm tt} on {item.Terminal} by {item.User}; no sale was saved for it.",
                "Take Back", "Cancel"))
            return;

        IsTestingCard = true;
        try
        {
            await _cards!.ReverseAsync(item.Id);
            StatusMessage = $"{item.Amount:C} was given back to {item.CardLabel}.";
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Taking back card transaction {Id} failed", item.Id);
            ErrorMessage = "The card payment could not be taken back. See the log for details.";
        }
        finally
        {
            IsTestingCard = false;
        }
        await RefreshCardAttentionAsync();
    }

    /// <summary>Takes an item off the list once it has been dealt with (for example in the Cardknox portal). It stays in the database.</summary>
    [RelayCommand]
    private async Task MarkCardCheckedAsync(CardAttentionItem? item)
    {
        // One that has to be settled (went back / did not), or is waiting for that, is never just dismissed.
        if (!HasCardTerminal || item is null or { CanDismiss: false }) return;
        ErrorMessage = null;
        StatusMessage = null;
        var unsavedRefund = item is { Kind: CardTransactionKind.Refund, Status: CardTransactionStatus.Approved };
        if (!await _dialogs.ConfirmAsync("Mark as Checked",
                $"{item.Problem}\n\n{item.Amount:C} · {item.CardLabel} · reference {item.RefNum ?? "none"}\n\n" +
                (unsavedRefund
                    ? "Mark this as checked only if the return was recorded some other way: the POS then no longer uses this refund for a return."
                    : "Mark this as checked? It leaves this list; nothing is charged or refunded."),
                "Mark as Checked", "Cancel"))
            return;
        try
        {
            await _cards!.MarkReviewedAsync(item.Id);
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Marking card transaction {Id} as checked failed", item.Id);
            ErrorMessage = "Unable to save. Please try again.";
        }
        await RefreshCardAttentionAsync();
    }

    /// <summary>A refund or take-back that got no answer did go through, as the Cardknox portal shows.</summary>
    [RelayCommand]
    private Task CardWentBackAsync(CardAttentionItem? item) => SettleCardAsync(item, wentThrough: true);

    /// <summary>A refund or take-back that got no answer did not go through, as the Cardknox portal shows.</summary>
    [RelayCommand]
    private Task CardDidNotGoBackAsync(CardAttentionItem? item) => SettleCardAsync(item, wentThrough: false);

    /// <summary>
    /// Records what Cardknox shows for a refund or take-back that got no answer. Until this is done the POS sends
    /// nothing more to that card; afterwards it counts the money as back with the customer, or lets it be sent again.
    /// </summary>
    private async Task SettleCardAsync(CardAttentionItem? item, bool wentThrough)
    {
        if (!HasCardTerminal || item is not { CanSettle: true } || IsTestingCard) return;
        ErrorMessage = null;
        StatusMessage = null;
        var refund = item.Kind == CardTransactionKind.Refund;
        var then = (wentThrough, refund) switch
        {
            (true, true) => "The POS then counts this money as refunded. Do the return again (Returns, by card, the same items) to save it: nothing more is sent to the card.",
            (true, false) => "The POS then counts this card payment as taken back.",
            (false, true) => "The POS then lets the refund be sent again.",
            (false, false) => "The POS then shows the card payment as still charged, so it can be taken back again.",
        };
        if (!await _dialogs.ConfirmAsync(wentThrough ? "The Money Went Back" : "The Money Did NOT Go Back",
                $"{item.Amount:C} · {item.CardLabel} · reference {item.RefNum ?? "none"} · {item.Time:ddd d MMM, h:mm tt}\n\n" +
                $"Answer only after looking this up in the Cardknox portal.\n{then}",
                wentThrough ? "Yes, It Went Back" : "Yes, It Did Not", "Cancel"))
            return;
        try
        {
            await _cards!.SettleAsync(item.Id, wentThrough);
            StatusMessage = wentThrough ? "Recorded: the money went back to the card." : "Recorded: the money did not go back to the card.";
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Settling card transaction {Id} failed", item.Id);
            ErrorMessage = "Unable to save. Please try again.";
        }
        await RefreshCardAttentionAsync();
    }
}
