using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Services;

namespace ShmeshPOS.ViewModels;

/// <summary>
/// Register the store: shown before anyone logs in, the first time the POS starts in a store whose database has no details yet.
/// The store's name, address, phone number, e-mail address and a person to contact are all needed. They are
/// saved for every register to use and sent, with this computer's machine ID, to the registration sheet.
/// When the sheet cannot be reached the POS opens all the same and the registration is sent later by itself.
/// </summary>
public partial class RegistrationViewModel : ObservableObject, IKeyboardHandler
{
    public const string RegisteredText = "Thank you. The store is registered.";
    public const string AlreadyRegisteredText = "Thank you. This computer was registered before; its details are now up to date.";
    public const string KeptText =
        "The store's details are saved.\nThey could not be sent just now, and will be sent by itself when the internet connection is back.";

    private readonly IStoreRegistrationService _registration;
    private readonly IApplicationControl _app;
    private readonly ILogger _logger;

    /// <summary>The details are saved: nothing on this screen can be done a second time.</summary>
    private bool _done;

    public RegistrationViewModel(IStoreRegistrationService registration, IApplicationControl app, ILogger logger)
    {
        _registration = registration;
        _app = app;
        _logger = logger;
        _name = registration.Suggested().Name;
        MachineId = registration.MachineId;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRegister), nameof(MissingText))]
    private string _name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRegister), nameof(MissingText))]
    private string _address = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRegister), nameof(MissingText))]
    private string _phone = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRegister), nameof(MissingText))]
    private string _email = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRegister), nameof(MissingText))]
    private string _contact = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRegister))]
    private bool _isBusy;

    [ObservableProperty]
    private string? _errorMessage;

    public string MachineId { get; }

    public int MaxNameLength => StoreInfo.MaxNameLength;
    public int MaxAddressLength => StoreInfo.MaxAddressLength;
    public int MaxPhoneLength => FeedbackService.MaxPhoneLength;
    public int MaxEmailLength => FeedbackService.MaxEmailLength;
    public int MaxContactLength => StoreInfo.MaxContactLength;

    private StoreInfo Details => new(Name, Address, Phone, Email, Contact);

    public bool CanRegister => !IsBusy && !_done && Details.Missing().Count == 0;

    /// <summary>What still has to be filled in, or null when nothing is missing.</summary>
    public string? MissingText => Details.Missing() is { Count: > 0 } missing ? "Still needed: " + string.Join("; ", missing) + "." : null;

    public string SentText =>
        "Sent to Shmesh POS: these details, this computer's name and machine ID, its Windows version and the POS version, " +
        "now and each time the POS starts on this computer. Nothing about sales, customers, users or cards is sent.";

    /// <summary>Raised when the store's details are saved: with what to tell whoever registered.</summary>
    public event EventHandler<string>? Completed;

    [RelayCommand]
    private async Task RegisterAsync()
    {
        if (!CanRegister) return;
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            await _registration.SaveAsync(Details);
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
            IsBusy = false;
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Saving the store's details failed");
            ErrorMessage = "The store's details could not be saved. Check the connection to the database and try again.";
            IsBusy = false;
            return;
        }

        // Saved: from here on the POS opens whatever becomes of sending.
        _done = true;
        var outcome = RegistrationSend.Waiting;
        try
        {
            outcome = await _registration.SendAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Sending the registration failed; it is tried again later");
        }
        IsBusy = false;
        Completed?.Invoke(this, outcome switch
        {
            RegistrationSend.Registered => RegisteredText,
            RegistrationSend.AlreadyRegistered => AlreadyRegisteredText,
            _ => KeptText,
        });
    }

    /// <summary>
    /// For whoever set the computer up without the store's details at hand: the POS closes, and asks again the
    /// next time it starts. There is no way past this screen into the POS without registering.
    /// </summary>
    [RelayCommand]
    private void Exit()
    {
        if (!IsBusy && !_done) _app.ExitApplication();
    }

    public bool HandleKey(Key key, bool textInputFocused)
    {
        if (IsBusy) return true;
        // Nothing here is done by a function key or Esc. Everything else (typing, Tab, Enter on the button) is the
        // form's own: this screen fills the window, so there is no register underneath for a key to reach.
        return key is Key.Escape or (>= Key.F1 and <= Key.F24);
    }
}
