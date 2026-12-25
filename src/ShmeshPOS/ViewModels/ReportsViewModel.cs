using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Security;
using ShmeshPOS.Services;

namespace ShmeshPOS.ViewModels;

public partial class SaleRowViewModel(SaleListItem sale) : ObservableObject
{
    public SaleListItem Sale { get; } = sale;

    [ObservableProperty]
    private bool _isSelected;
}

public partial class ShiftRowViewModel(ShiftListItem shift) : ObservableObject
{
    public ShiftListItem Shift { get; } = shift;

    public string ClosedText => Shift.ClosedAt is { } closed ? $"{closed:MMM d  h:mm tt}  ·  {Shift.ClosedBy}" : "Still open";
    public bool IsShort => Shift.Difference < 0;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// Reports (F3 → Reports): totals for a period (the end-of-day report when the period is one day),
/// the list of sales with receipt preview and reprint, and each register's shifts with their drawer counts.
/// A sale in the list can be given a customer afterwards (Add Customer).
/// </summary>
public partial class ReportsViewModel : ObservableObject, IKeyboardHandler
{
    private readonly IReportService _reports;
    private readonly IReceiptService _receipts;
    private readonly IShiftService _shiftService;
    private readonly ISessionService _session;
    private readonly ISaleService _saleService;
    private readonly ICustomerService _customers;
    private readonly ILogger<ReportsViewModel> _logger;

    public ReportsViewModel(IReportService reports, IReceiptService receipts, IShiftService shifts, ISessionService session,
        ISaleService sales, ICustomerService customers, IOptions<PosOptions> options, ILogger<ReportsViewModel> logger)
    {
        _reports = reports;
        _receipts = receipts;
        _shiftService = shifts;
        _session = session;
        _saleService = sales;
        _customers = customers;
        _logger = logger;
        StoreName = options.Value.StoreName;
        _fromDate = DateTime.Today;
        _toDate = DateTime.Today;
    }

    public string StoreName { get; }

    /// <summary>First day of the period (inclusive).</summary>
    [ObservableProperty] private DateTime _fromDate;

    /// <summary>Last day of the period (inclusive).</summary>
    [ObservableProperty] private DateTime _toDate;

    [ObservableProperty] private string _preset = "Today";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSummaryTab), nameof(IsSalesTab), nameof(IsShiftsTab))]
    private string _tab = "Summary";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PeriodText), nameof(ReportLines), nameof(HasSales))]
    private SalesSummary? _summary;

    [ObservableProperty] private IReadOnlyList<SaleRowViewModel> _sales = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedSale), nameof(CanSetCustomer), nameof(CustomerButtonText), nameof(CustomerNote))]
    private SaleRowViewModel? _selectedSale;

    public bool HasSelectedSale => SelectedSale is not null;

    // ---- The customer of a finished sale ----------------------------------------------------

    /// <summary>The customer search, open over the screen while a customer is being chosen for the selected sale.</summary>
    [ObservableProperty]
    private CustomerLookupViewModel? _customerPicker;

    /// <summary>
    /// The selected sale can be given a customer, or another one. Not when it was charged or refunded to an
    /// account: that account's history points at the sale.
    /// </summary>
    public bool CanSetCustomer =>
        SelectedSale is { Sale.OnAnAccount: false } && _session.HasPermission(Permission.UseCustomerAccounts);

    public string CustomerButtonText => SelectedSale?.Sale.Customer is null ? "Add Customer" : "Change Customer";

    /// <summary>Why the customer of the selected sale cannot be changed, or null when it can.</summary>
    public string? CustomerNote => SelectedSale is { Sale.OnAnAccount: true } row
        ? $"This sale was charged or refunded to {row.Sale.Customer ?? "a customer"}'s account, so its customer cannot be changed."
        : null;
    [ObservableProperty] private IReadOnlyList<string> _receiptLines = [];

    /// <summary>The store's receipt picture (PNG bytes), shown above the receipt preview as it prints.</summary>
    [ObservableProperty] private byte[]? _receiptLogo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasShifts))]
    private IReadOnlyList<ShiftRowViewModel> _shifts = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedShift))]
    private ShiftRowViewModel? _selectedShift;

    /// <summary>The selected shift's report, loaded fresh so an open shift shows its figures so far.</summary>
    private ShiftReport? _shiftReport;

    [ObservableProperty] private IReadOnlyList<string> _shiftLines = [];

    public bool HasShifts => Shifts.Count > 0;
    public bool HasSelectedShift => SelectedShift is not null;

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _statusMessage;

    public bool IsSummaryTab => Tab == "Summary";
    public bool IsSalesTab => Tab == "Sales";
    public bool IsShiftsTab => Tab == "Shifts";
    public bool HasSales => Summary is { SaleCount: > 0 };
    public string PeriodText => Summary is null ? "" : ReceiptFormatter.Period(Summary);

    /// <summary>The printable report, shown as a paper-style preview next to the figures.</summary>
    public IReadOnlyList<string> ReportLines => Summary is null ? [] :
        ReceiptFormatter.Summary(Summary, StoreName, _session.CurrentUser?.DisplayName ?? "", DateTime.Now);

    public event EventHandler? Closed;

    public Task InitializeAsync() => RefreshAsync();

    private bool _suppressDateRefresh;

    partial void OnFromDateChanged(DateTime value) => OnDatesEdited();
    partial void OnToDateChanged(DateTime value) => OnDatesEdited();

    private void OnDatesEdited()
    {
        if (_suppressDateRefresh) return;
        Preset = "Custom";
        _ = RefreshAsync();
    }

    [RelayCommand]
    private async Task SetPresetAsync(string preset)
    {
        var today = DateTime.Today;
        var (from, to) = preset switch
        {
            "Yesterday" => (today.AddDays(-1), today.AddDays(-1)),
            "Week" => (today.AddDays(-(((int)today.DayOfWeek + 6) % 7)), today),   // Monday to today
            "Month" => (new DateTime(today.Year, today.Month, 1), today),
            _ => (today, today),
        };
        _suppressDateRefresh = true;
        FromDate = from;
        ToDate = to;
        _suppressDateRefresh = false;
        Preset = preset;
        await RefreshAsync();
    }

    [RelayCommand]
    private void ShowTab(string tab) => Tab = tab;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (ToDate.Date < FromDate.Date)
        {
            ErrorMessage = "The end date is before the start date.";
            return;
        }

        IsBusy = true;
        ErrorMessage = null;
        StatusMessage = null;
        try
        {
            var from = FromDate.Date;
            var to = ToDate.Date.AddDays(1);
            Summary = await _reports.GetSummaryAsync(from, to);
            var list = await _reports.GetSalesAsync(from, to);
            Sales = list.Select(s => new SaleRowViewModel(s)).ToList();
            await SelectSaleAsync(Sales.FirstOrDefault());
            var shifts = await _shiftService.ListAsync(from, to);
            Shifts = shifts.Select(s => new ShiftRowViewModel(s)).ToList();
            await SelectShiftAsync(Shifts.FirstOrDefault());
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Loading reports failed");
            ErrorMessage = "Unable to load the report. Please try again.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SelectSaleAsync(SaleRowViewModel? row)
    {
        foreach (var r in Sales) r.IsSelected = r == row;
        SelectedSale = row;
        ReceiptLines = [];
        ReceiptLogo = null;
        if (row is null) return;
        try
        {
            var lines = await _receipts.FormatSaleAsync(row.Sale.Id);
            var logo = await _receipts.GetReceiptLogoAsync();
            if (SelectedSale != row) return; // another sale was picked while this one loaded
            ReceiptLines = lines;
            ReceiptLogo = logo;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Loading receipt {SaleId} failed", row.Sale.Id);
            ReceiptLines = ["Unable to load this receipt."];
        }
    }

    [RelayCommand]
    private async Task SelectShiftAsync(ShiftRowViewModel? row)
    {
        foreach (var r in Shifts) r.IsSelected = r == row;
        SelectedShift = row;
        _shiftReport = null;
        ShiftLines = [];
        if (row is null) return;
        try
        {
            _shiftReport = await _shiftService.GetReportAsync(row.Shift.Id);
            ShiftLines = _receipts.FormatShift(_shiftReport);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Loading shift report {ShiftId} failed", row.Shift.Id);
            ShiftLines = ["Unable to load this shift."];
        }
    }

    [RelayCommand]
    private async Task PrintShiftAsync()
    {
        if (_shiftReport is not { } report || IsBusy) return;
        await RunPrintAsync(() => _receipts.PrintShiftAsync(report), "Shift report sent to the printer.");
    }

    [RelayCommand]
    private async Task PrintReportAsync()
    {
        if (Summary is null || IsBusy) return;
        await RunPrintAsync(() => _receipts.PrintSummaryAsync(Summary), "Report sent to the printer.");
    }

    [RelayCommand]
    private async Task ReprintAsync()
    {
        if (SelectedSale is null || IsBusy) return;
        await RunPrintAsync(() => _receipts.PrintSaleAsync(SelectedSale.Sale.Id), $"Receipt {SelectedSale.Sale.ReceiptNumber} sent to the printer.");
    }

    /// <summary>Opens the customer search to choose who the selected sale was made to.</summary>
    [RelayCommand]
    private async Task ChooseCustomerAsync()
    {
        if (!CanSetCustomer || IsBusy || CustomerPicker is not null || SelectedSale is not { } row) return;
        ErrorMessage = null;
        StatusMessage = null;

        // No payment service: here a customer is only chosen, no account payment is taken.
        var picker = new CustomerLookupViewModel(_customers, null, _logger) { ChooseText = "Choose" };
        picker.Closed += (_, _) => CustomerPicker = null;
        picker.CustomerChosen += async (_, account) =>
        {
            CustomerPicker = null;
            await SetCustomerAsync(row, account);
        };
        CustomerPicker = picker;
        await picker.InitializeAsync();
    }

    private async Task SetCustomerAsync(SaleRowViewModel row, CustomerAccount account)
    {
        IsBusy = true;
        ErrorMessage = null;
        StatusMessage = null;
        try
        {
            var change = await _saleService.SetCustomerAsync(row.Sale.Id, account.Id);

            // The row now names the customer, and the receipt is read again: it prints the customer too.
            var updated = new SaleRowViewModel(row.Sale with { Customer = change.CustomerName });
            Sales = Sales.Select(r => r == row ? updated : r).ToList();
            if (SelectedSale == row) await SelectSaleAsync(updated);
            StatusMessage = change.PreviousCustomerName is { } before
                ? $"Receipt {change.ReceiptNumber}: customer changed from {before} to {change.CustomerName}."
                : $"Receipt {change.ReceiptNumber}: {change.CustomerName} added as the customer.";
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Setting the customer of sale {SaleId} failed", row.Sale.Id);
            ErrorMessage = "Unable to change the customer of this sale. Please try again.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunPrintAsync(Func<Task> print, string done)
    {
        IsBusy = true;
        ErrorMessage = null;
        StatusMessage = null;
        try
        {
            await print();
            StatusMessage = done;
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Printing failed");
            ErrorMessage = "Printing failed. Check the printer and try again.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Back() => Closed?.Invoke(this, EventArgs.Empty);

    public bool HandleKey(Key key, bool textInputFocused)
    {
        // While a customer is being chosen the keys are the search's: Esc closes it, not Reports.
        if (CustomerPicker is { } picker) return picker.HandleKey(key, textInputFocused);

        if (key == Key.Escape)
        {
            Back();
            return true;
        }
        return key is Key.F2 or Key.F3 or Key.F4 or Key.F8;
    }
}
