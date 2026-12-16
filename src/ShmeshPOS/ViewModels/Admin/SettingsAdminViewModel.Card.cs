using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Services;

namespace ShmeshPOS.ViewModels.Admin;

/// <summary>
/// Settings → Card terminal (this register only): the terminal model and how it is connected, the Cardknox
/// key, a test, and the card transactions an administrator has to look at.
/// </summary>
public partial class SettingsAdminViewModel
{
    public const string ConnectionAuto = "USB (found automatically)";
    public const string ConnectionCom = "COM port";
    public const string ConnectionNetwork = "Network (IP address)";

    private ICardTerminalService? _cards;
    private ICardKeyStore? _cardKeys;
    private bool _allowCardSimulator;

    /// <summary>False when this build has no card terminal support wired in; the section is then hidden.</summary>
    public bool HasCardTerminal => _cards is not null && _cardKeys is not null;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private bool _cardEnabled;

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

    public bool IsCardSimulator => string.Equals(CardDevice.Trim(), CardTerminalSettings.SimulatorDevice, StringComparison.OrdinalIgnoreCase);
    public bool ShowCardCom => !IsCardSimulator && CardConnection == ConnectionCom;
    public bool ShowCardNetwork => !IsCardSimulator && CardConnection == ConnectionNetwork;
    public bool HasCardAttention => CardAttention.Count > 0;

    private string CardSnapshot() => string.Join("|", CardEnabled, CardDevice, CardConnection, CardComPort, CardBaud, CardIpAddress, CardPort,
        CardShowWindow, CardKeyText.Length > 0);

    private async Task LoadCardAsync()
    {
        if (!HasCardTerminal) return;
        var card = await _settings.GetCardTerminalSettingsAsync(TerminalName);

        var devices = CardTerminalSettings.KnownDevices.ToList();
        if (_allowCardSimulator) devices.Add(CardTerminalSettings.SimulatorDevice);
        if (card.Device.Length > 0 && !devices.Contains(card.Device, StringComparer.OrdinalIgnoreCase)) devices.Add(card.Device);
        CardDevices = devices;

        CardEnabled = card.Enabled;
        CardDevice = card.Device;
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
        CardKeyStatus = !HasCardKey ? "No key is saved on this computer."
            : _cardKeys.Hint is { } hint ? $"A key ending in …{hint} is saved on this computer."
            : "The saved key cannot be read on this computer (it may have been copied from another one). Enter it again.";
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
        CardEnabled, CardDevice,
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
            return "Card terminal: enter the Cardknox key before turning the terminal on.";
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
            ErrorMessage = "Turn the card terminal off and save first; it cannot work without the key.";
            return;
        }
        if (!await _dialogs.ConfirmAsync("Remove the Cardknox Key",
                "Remove the saved key from this computer?\nCard payments taken through this register can then no longer be refunded from here until a key is entered again.",
                "Remove Key", "Keep"))
            return;
        try
        {
            _cardKeys!.Clear();
            _logger.LogInformation("The Cardknox key was removed from register {Terminal}", TerminalName);
            StatusMessage = "The key was removed from this computer.";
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
        if (!HasCardTerminal || item is null) return;
        ErrorMessage = null;
        StatusMessage = null;
        if (!await _dialogs.ConfirmAsync("Mark as Checked",
                $"{item.Problem}\n\n{item.Amount:C} · {item.CardLabel} · reference {item.RefNum ?? "none"}\n\n" +
                "Mark this as checked? It leaves this list; nothing is charged or refunded.",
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
}
