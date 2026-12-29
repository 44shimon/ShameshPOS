using System.Globalization;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Services;

namespace ShmeshPOS.ViewModels.Admin;

/// <summary>
/// Store settings (shared by every register): the store's details (see the Store part of this class), customer
/// credit limit, receipt text and receipt picture.
/// Register settings (this machine only): receipt printer, automatic printing and the card terminal (see the
/// Card part of this class). Plus backups and software updates.
/// </summary>
public partial class SettingsAdminViewModel : ObservableObject, IAdminSection
{
    public const string DefaultPrinterLabel = "Windows default printer";

    private readonly ISettingsService _settings;
    private readonly IReceiptPrinter _receiptPrinter;
    private readonly IBackupService _backups;
    private readonly IDialogService _dialogs;
    private readonly IFileDialogService _files;
    private readonly IUpdateService _updates;
    private readonly IApplicationControl _app;
    private readonly ILogger<SettingsAdminViewModel> _logger;
    private string _saved = "";
    private string _logoHash = "";

    public SettingsAdminViewModel(ISettingsService settings, IReceiptPrinter printer, IBackupService backups,
        IDialogService dialogs, IFileDialogService files, IUpdateService updates, IApplicationControl app,
        IOptions<PosOptions> options, ILogger<SettingsAdminViewModel> logger,
        ICardTerminalService? cards = null, ICardKeyStore? cardKeys = null, IOptions<CardOptions>? cardOptions = null,
        IStoreRegistrationService? store = null)
    {
        _store = store;
        _cards = cards;
        _cardKeys = cardKeys;
        _allowCardSimulator = cardOptions?.Value.AllowSimulator ?? false;
        _updates = updates;
        _app = app;
        _settings = settings;
        _receiptPrinter = printer;
        _backups = backups;
        _dialogs = dialogs;
        _files = files;
        _logger = logger;
        TerminalName = options.Value.TerminalName;
    }

    public string TerminalName { get; }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private string _defaultCreditLimitText = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private string _receiptHeader = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private string _receiptFooter = "";

    /// <summary>Picture printed above the header (PNG bytes), or null for none.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty), nameof(HasReceiptLogo))] private byte[]? _receiptLogo;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private string _printer = DefaultPrinterLabel;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private bool _autoPrint;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDirty))] private bool _drawerConnected;

    [ObservableProperty] private IReadOnlyList<string> _printers = [DefaultPrinterLabel];

    [ObservableProperty] private string _lastBackupText = "";
    [ObservableProperty] private bool _isBackingUp;

    // ---- Software update (this register) ----

    public string InstalledVersionText => $"Installed version: {_updates.InstalledVersion}";

    /// <summary>Checking, downloading, backing up or installing.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheckForUpdates), nameof(CanUpdateNow))]
    private bool _isUpdating;

    [ObservableProperty] private string? _updateStatus;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUpdateNow), nameof(UpdateNowLabel))]
    private UpdateInfo? _availableUpdate;

    public bool CanCheckForUpdates => !IsUpdating;
    public bool CanUpdateNow => !IsUpdating && AvailableUpdate is not null;
    public string UpdateNowLabel => AvailableUpdate is { } update ? $"Update to {update.Version} Now" : "Update Now";

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _statusMessage;

    public string BackupFolder => _backups.Folder;

    public bool HasReceiptLogo => ReceiptLogo is not null;

    public bool IsDirty => Snapshot() != _saved;

    // Runs before the change notifications, so IsDirty already sees the new picture.
    partial void OnReceiptLogoChanged(byte[]? value) =>
        _logoHash = value is null ? "" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(value));

    ICommand IAdminSection.SaveCommand => SaveCommand;
    ImportViewModel? IAdminSection.Import => null;
    BulkEditViewModel? IAdminSection.Bulk => null;

    public async Task InitializeAsync()
    {
        IsBusy = true;
        try
        {
            Printers = [DefaultPrinterLabel, .. _receiptPrinter.InstalledPrinters()];
            var limit = await _settings.GetDefaultCreditLimitAsync();
            var receipt = await _settings.GetReceiptSettingsAsync();
            var print = await _settings.GetPrintSettingsAsync(TerminalName);

            DefaultCreditLimitText = limit.ToString("0.00", CultureInfo.CurrentCulture);
            ReceiptHeader = string.Join(Environment.NewLine, receipt.Header);
            ReceiptFooter = string.Join(Environment.NewLine, receipt.Footer);
            ReceiptLogo = receipt.Logo;
            if (print.PrinterName is { } name && !Printers.Contains(name))
                Printers = [.. Printers, name]; // configured printer that isn't installed right now
            Printer = print.PrinterName ?? DefaultPrinterLabel;
            AutoPrint = print.AutoPrint;
            DrawerConnected = print.DrawerConnected;
            await LoadCardAsync();
            await LoadStoreAsync();
            _saved = Snapshot();
            OnPropertyChanged(nameof(IsDirty));
            RefreshLastBackup();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load settings");
            ErrorMessage = "Unable to load settings. Please try again.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task<bool> ConfirmDiscardAsync() =>
        !IsDirty || await _dialogs.ConfirmAsync("Unsaved Changes", "Discard the changes you made?", "Discard", "Keep Editing");

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy) return;
        ErrorMessage = null;
        StatusMessage = null;

        var text = DefaultCreditLimitText.Trim().Replace(CultureInfo.CurrentCulture.NumberFormat.CurrencySymbol, "");
        if (!decimal.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out var limit))
        {
            ErrorMessage = "Enter the default credit limit as an amount, e.g. 50.00.";
            return;
        }

        if (DrawerConnected && PrinterName() is null)
        {
            ErrorMessage = "Choose the receipt printer the cash drawer is plugged into (not the Windows default printer).";
            return;
        }

        if (CardProblem() is { } cardProblem)
        {
            ErrorMessage = cardProblem;
            return;
        }

        if (StoreProblem() is { } storeProblem)
        {
            ErrorMessage = storeProblem;
            return;
        }

        IsBusy = true;
        try
        {
            await _settings.SaveDefaultCreditLimitAsync(limit);
            await _settings.SaveReceiptSettingsAsync(ReceiptText());
            await _settings.SavePrintSettingsAsync(TerminalName, new TerminalPrintSettings(PrinterName(), AutoPrint, DrawerConnected));
            await SaveCardAsync();
            // After the receipt: a heading that was never written by the store keeps following its details.
            if (await SaveStoreAsync())
            {
                ReceiptHeader = string.Join(Environment.NewLine, (await _settings.GetReceiptSettingsAsync()).Header);
                _ = SendStoreAsync();
            }
            DefaultCreditLimitText = limit.ToString("0.00", CultureInfo.CurrentCulture);
            _saved = Snapshot();
            OnPropertyChanged(nameof(IsDirty));
            StatusMessage = "Settings saved.";
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save settings");
            ErrorMessage = "Unable to save. Please try again.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Prints a sample receipt with the header/footer and printer currently on screen (saved or not).</summary>
    [RelayCommand]
    private void PrintTest()
    {
        ErrorMessage = null;
        StatusMessage = null;
        var sample = new ReceiptData("TEST", DateTime.Now, "Test", TerminalName, null, null, null,
            [new ReceiptLine("Test item", 2, 1.25m, 2.50m)], 2.50m, 0m, 2.50m,
            [new ReceiptPayment("Cash", 2.50m, 5.00m, 2.50m)]);
        try
        {
            _receiptPrinter.Print(ReceiptFormatter.Receipt(sample, ReceiptText()), PrinterName(), "Test receipt", ReceiptLogo);
            StatusMessage = $"Test receipt sent to {Printer}.";
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    /// <summary>Picks the picture printed at the top of receipts. It is kept on screen until Save.</summary>
    [RelayCommand]
    private void ChooseLogo()
    {
        ErrorMessage = null;
        StatusMessage = null;
        if (_files.PickImageFile("Choose the receipt picture") is not { } path) return;
        try
        {
            ReceiptLogo = Infrastructure.ReceiptLogo.FromFile(path);
            StatusMessage = "Picture added. Print a test receipt to check it, then Save.";
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void RemoveLogo()
    {
        ErrorMessage = null;
        StatusMessage = null;
        ReceiptLogo = null;
    }

    /// <summary>Kicks the drawer on the printer currently selected on screen, to check the cable.</summary>
    [RelayCommand]
    private void TestDrawer()
    {
        ErrorMessage = null;
        StatusMessage = null;
        if (PrinterName() is not { } printer)
        {
            ErrorMessage = "Choose the receipt printer the cash drawer is plugged into first.";
            return;
        }
        try
        {
            _receiptPrinter.OpenDrawer(printer);
            StatusMessage = $"Open-drawer signal sent to {printer}.";
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task BackupNowAsync()
    {
        if (IsBackingUp) return;
        IsBackingUp = true;
        ErrorMessage = null;
        StatusMessage = null;
        try
        {
            var result = await _backups.BackupNowAsync();
            StatusMessage = $"Backup saved: {System.IO.Path.GetFileName(result.Path)} ({result.SizeBytes / 1024.0:N0} KB).";
            RefreshLastBackup();
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Manual backup failed");
            ErrorMessage = "The backup failed. See the log for details.";
        }
        finally
        {
            IsBackingUp = false;
        }
    }

    [RelayCommand]
    private async Task CheckForUpdatesAsync()
    {
        if (IsUpdating) return;
        IsUpdating = true;
        ErrorMessage = null;
        StatusMessage = null;
        AvailableUpdate = null;
        UpdateStatus = "Checking for updates…";
        try
        {
            var check = await _updates.CheckAsync();
            if (check.IsNewer)
            {
                AvailableUpdate = check.Latest;
                UpdateStatus = $"Version {check.Latest!.Version} is available ({check.Latest.SizeBytes / 1024.0 / 1024.0:N0} MB).";
            }
            else
            {
                UpdateStatus = check.Latest is null
                    ? "No released version was found."
                    : $"This register is up to date (newest released version: {check.Latest.Version}).";
            }
        }
        catch (PosException ex)
        {
            UpdateStatus = null;
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Checking for updates failed");
            UpdateStatus = null;
            ErrorMessage = "Could not check for updates. Please try again.";
        }
        finally
        {
            IsUpdating = false;
        }
    }

    /// <summary>Download → check → backup → installer. The installer closes the POS and starts it again.</summary>
    [RelayCommand]
    private async Task UpdateNowAsync()
    {
        if (IsUpdating || AvailableUpdate is not { } update) return;
        ErrorMessage = null;
        StatusMessage = null;
        if (IsDirty)
        {
            ErrorMessage = "Save your settings changes first, then update.";
            return;
        }
        if (!await _dialogs.ConfirmAsync($"Update to version {update.Version}?",
                "The update is downloaded and the database is backed up first. If the backup fails, nothing is installed.\n\n" +
                "Then Windows asks for an administrator's permission, the POS closes, installs the update and starts again.\n\n" +
                "Update the main computer first, then each other register from its own Settings screen.",
                "Back Up and Update", "Cancel"))
            return;

        IsUpdating = true;
        try
        {
            UpdateStatus = "Downloading the update…";
            var progress = new Progress<double>(done => UpdateStatus = done < 1
                ? $"Downloading the update… {done:P0}"
                : "Checking the download and backing up the database…");
            var prepared = await _updates.PrepareAsync(update, progress);

            UpdateStatus = "Installing. Answer the Windows permission question; the POS will close and start again by itself.";
            _app.AllowClose(true);
            int exitCode;
            try
            {
                exitCode = await _updates.InstallAsync(prepared);
            }
            finally
            {
                // Still running: setup did not take over, so the kiosk guard goes back on.
                _app.AllowClose(false);
            }

            UpdateStatus = null;
            ErrorMessage = exitCode == 0
                ? "Setup finished, but the POS was not restarted. Close the POS and open it again to use the new version."
                : "The update was not installed: it was cancelled, or setup reported a problem. The backup made first is kept.";
        }
        catch (PosException ex)
        {
            UpdateStatus = null;
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Updating to {Version} failed", update.Version);
            UpdateStatus = null;
            ErrorMessage = "The update could not be installed. See the log for details.";
        }
        finally
        {
            IsUpdating = false;
            RefreshLastBackup();
        }
    }

    private void RefreshLastBackup()
    {
        var last = _backups.LastBackup();
        LastBackupText = last is null
            ? "No backups yet on this computer."
            : $"Last backup: {last.Time:ddd d MMM yyyy, h:mm tt} ({last.SizeBytes / 1024.0:N0} KB)";
    }

    private ReceiptSettings ReceiptText() => new(Lines(ReceiptHeader), Lines(ReceiptFooter), ReceiptLogo);

    private static IReadOnlyList<string> Lines(string text) =>
        text.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).ToList();

    private string? PrinterName() => Printer == DefaultPrinterLabel || string.IsNullOrWhiteSpace(Printer) ? null : Printer;

    private string Snapshot() => string.Join("|", DefaultCreditLimitText, ReceiptHeader, ReceiptFooter, _logoHash, Printer, AutoPrint, DrawerConnected, CardSnapshot(), StoreSnapshot());
}
