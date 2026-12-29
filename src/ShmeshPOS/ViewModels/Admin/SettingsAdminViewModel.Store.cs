using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Services;

namespace ShmeshPOS.ViewModels.Admin;

/// <summary>
/// Settings → Store details (every register): the name, address, phone number, e-mail address and contact
/// person the store registered with. A change is saved with the other settings and sent to the registration
/// sheet by the computer that registered the store.
/// </summary>
public partial class SettingsAdminViewModel
{
    private IStoreRegistrationService? _store;
    private bool _storeRegistered;

    /// <summary>False when this build has no registration wired in; the section is then hidden.</summary>
    public bool HasStoreDetails => _store is not null;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private string _storeName = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private string _storeAddress = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private string _storePhone = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private string _storeEmail = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private string _storeContact = "";

    /// <summary>Where the registration stands, in a sentence.</summary>
    [ObservableProperty] private string _registrationText = "";

    public string MachineId => _store?.MachineId ?? "";

    public int MaxStoreNameLength => StoreInfo.MaxNameLength;
    public int MaxStoreAddressLength => StoreInfo.MaxAddressLength;
    public int MaxStorePhoneLength => FeedbackService.MaxPhoneLength;
    public int MaxStoreEmailLength => FeedbackService.MaxEmailLength;
    public int MaxStoreContactLength => StoreInfo.MaxContactLength;

    private StoreInfo StoreOnScreen => new StoreInfo(StoreName, StoreAddress, StorePhone, StoreEmail, StoreContact).Tidy();

    private async Task LoadStoreAsync()
    {
        if (_store is null) return;
        var status = await _store.GetStatusAsync();
        Show(status.Store);
        RegistrationText = Describe(status);
    }

    private void Show(StoreInfo? store)
    {
        _storeRegistered = store is not null;
        StoreName = store?.Name ?? "";
        StoreAddress = (store?.Address ?? "").Replace("\n", Environment.NewLine);
        StorePhone = store?.Phone ?? "";
        StoreEmail = store?.Email ?? "";
        StoreContact = store?.Contact ?? "";
    }

    /// <summary>What stops the store's details from being saved, or null. A store that never registered may leave them all empty.</summary>
    private string? StoreProblem()
    {
        if (_store is null) return null;
        var store = StoreOnScreen;
        if (!_storeRegistered && store == StoreInfo.Empty) return null;
        return store.Missing() is { Count: > 0 } missing ? "Store details — still needed: " + string.Join("; ", missing) + "." : null;
    }

    /// <summary>Saves the details when they were changed. True when they were.</summary>
    private async Task<bool> SaveStoreAsync()
    {
        if (_store is null) return false;
        var store = StoreOnScreen;
        if (!_storeRegistered && store == StoreInfo.Empty) return false;
        var before = (await _store.GetStatusAsync()).Store;
        Show(await _store.SaveAsync(store));
        return before != store;
    }

    /// <summary>
    /// After a change: the computer that registered the store sends it to the registration sheet straight away,
    /// without holding the screen up. On another computer nothing is sent from here; that one notices the
    /// change and sends it.
    /// </summary>
    private async Task SendStoreAsync()
    {
        if (_store is null) return;
        try
        {
            await _store.SendAsync(onlyWhenChanged: true);
            RegistrationText = Describe(await _store.GetStatusAsync());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The changed store details could not be sent now; they are sent again later");
        }
    }

    private string Describe(RegistrationStatus status)
    {
        if (_store is not { IsAvailable: true }) return "Registration is turned off on this computer; the details are only used inside the POS.";
        if (status.Store is null) return "This store is not registered yet.";
        var when = status.ConfirmedUtc?.ToLocalTime().ToString("ddd d MMM yyyy, h:mm tt");
        if (!status.SentFromHere)
            return when is null
                ? "Saved. Another computer of this store registered it, and sends these details to Shmesh POS by itself when its internet connection allows."
                : $"Registered with Shmesh POS by another computer of this store (last confirmed {when}). That computer sends any change to these details.";
        if (when is null)
            return "Saved on this computer, but not received by Shmesh POS yet. It is sent again by itself when the internet connection allows.";
        return status.UpToDate
            ? $"Registered with Shmesh POS. Last confirmed {when}."
            : $"A change has not been received by Shmesh POS yet (last confirmed {when}). It is sent again by itself.";
    }

    private string StoreSnapshot() => string.Join("|", StoreName, StoreAddress, StorePhone, StoreEmail, StoreContact);
}
