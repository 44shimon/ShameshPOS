using System.Globalization;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Models;
using ShmeshPOS.Services;

namespace ShmeshPOS.ViewModels.Admin;

/// <summary>
/// Overlay for changing every ticked record in one step: choose what to change → confirm → the database is
/// backed up → the records are changed together. Nothing is written until the confirmation.
/// </summary>
public abstract partial class BulkEditViewModel(int count, string singular, string plural, IDialogService dialogs, ILogger logger)
    : ObservableObject, IKeyboardHandler
{
    public int Count { get; } = count;

    /// <summary>e.g. "12 products".</summary>
    public string CountText { get; } = $"{count} {(count == 1 ? singular : plural)}";

    public string Title => $"Change {CountText}";
    public string ApplyLabel => $"Change {CountText}";

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _statusMessage;

    /// <summary>Raised after the records were changed, so the list behind the overlay can reload.</summary>
    public event EventHandler<BulkUpdateResult>? Applied;
    public event EventHandler? Closed;

    /// <summary>Checks the form and returns one line per change for the confirmation, e.g. "Price: up 5%".</summary>
    protected abstract IReadOnlyList<string> Describe();

    /// <summary>Sends the change to the service, which backs up first.</summary>
    protected abstract Task<BulkUpdateResult> SaveAsync();

    [RelayCommand]
    private async Task ApplyAsync()
    {
        if (IsBusy) return;
        ErrorMessage = null;

        IReadOnlyList<string> changes;
        try
        {
            changes = Describe();
            if (changes.Count == 0) throw new PosException("Tick at least one thing to change.");
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
            return;
        }

        if (!await dialogs.ConfirmAsync($"Change {CountText}?",
                string.Join("\n", changes) + "\n\nThe database is backed up first. If the backup fails, nothing is changed.",
                "Back Up and Change", "Cancel"))
            return;

        IsBusy = true;
        StatusMessage = "Backing up the database, then saving the changes…";
        try
        {
            var result = await SaveAsync();
            Applied?.Invoke(this, result);
            Closed?.Invoke(this, EventArgs.Empty);
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Bulk update of {Count} failed", CountText);
            ErrorMessage = "The changes could not be saved and nothing was changed. Please try again.";
        }
        finally
        {
            IsBusy = false;
            StatusMessage = null;
        }
    }

    [RelayCommand]
    private void Close()
    {
        if (!IsBusy) Closed?.Invoke(this, EventArgs.Empty);
    }

    public bool HandleKey(Key key, bool textInputFocused)
    {
        if (key == Key.Escape) Close();
        // Modal: nothing behind the overlay reacts. Enter deliberately doesn't apply.
        return true;
    }

    protected static decimal ParseAmount(string text, string error)
    {
        var cleaned = text.Trim().Replace(CultureInfo.CurrentCulture.NumberFormat.CurrencySymbol, "").Replace("%", "").Trim();
        return decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.CurrentCulture, out var value)
            ? value
            : throw new PosException(error);
    }
}

public partial class ProductBulkEditViewModel(
    IReadOnlyList<Product> products,
    IReadOnlyList<Category> categories,
    IBulkUpdateService bulk,
    IDialogService dialogs,
    ILogger logger) : BulkEditViewModel(products.Count, "product", "products", dialogs, logger)
{
    public IReadOnlyList<Category> Categories { get; } = categories.Where(c => c.IsActive).ToList();

    public IReadOnlyList<string> PriceModes { get; } = ["Set every price to ($)", "Raise prices by (%)", "Lower prices by (%)"];
    public IReadOnlyList<string> StatusChoices { get; } = ["Enabled (for sale)", "Disabled (hidden from the register)"];

    [ObservableProperty] private bool _changeCategory;
    [ObservableProperty] private Category? _category;

    [ObservableProperty] private bool _changePrice;
    [ObservableProperty] private int _priceMode;
    [ObservableProperty] private string _priceText = "";

    [ObservableProperty] private bool _changeTax;
    [ObservableProperty] private string _taxPercentText = "";

    [ObservableProperty] private bool _changeStatus;
    [ObservableProperty] private int _statusChoice;

    private ProductBulkChange? _change;

    protected override IReadOnlyList<string> Describe()
    {
        var lines = new List<string>();
        int? categoryId = null;
        PriceChange? price = null;
        decimal? taxRate = null;
        bool? active = null;

        if (ChangeCategory)
        {
            var category = Category ?? throw new PosException("Choose the category to move the products to.");
            categoryId = category.Id;
            lines.Add($"Category: {category.Name}");
        }
        if (ChangePrice)
        {
            if (string.IsNullOrWhiteSpace(PriceText)) throw new PosException("Enter the price or percentage.");
            var value = ParseAmount(PriceText, PriceMode == 0 ? "Enter the price as a number, e.g. 2.50." : "Enter the percentage as a number, e.g. 5.");
            if (PriceMode == 0)
            {
                price = new PriceChange(PriceChangeKind.SetTo, value);
                lines.Add($"Price: {value:C} for every one");
            }
            else
            {
                if (value <= 0) throw new PosException("Enter a percentage above 0.");
                price = new PriceChange(PriceChangeKind.Percent, PriceMode == 1 ? value : -value);
                lines.Add($"Price: {(PriceMode == 1 ? "up" : "down")} {value:0.###}%, rounded to the cent");
            }
        }
        if (ChangeTax)
        {
            if (string.IsNullOrWhiteSpace(TaxPercentText)) throw new PosException("Enter the tax rate, e.g. 8.875 (or 0 for no tax).");
            var percent = ParseAmount(TaxPercentText, "Enter the tax rate as a percentage, e.g. 8.875.");
            taxRate = percent / 100m;
            lines.Add($"Tax rate: {percent:0.###}%");
        }
        if (ChangeStatus)
        {
            active = StatusChoice == 0;
            lines.Add(active.Value ? "Status: enabled" : "Status: disabled");
        }

        _change = new ProductBulkChange(categoryId, price, taxRate, active);
        return lines;
    }

    protected override Task<BulkUpdateResult> SaveAsync() =>
        bulk.UpdateProductsAsync(products.Select(p => p.Id).ToList(), _change!);
}

public partial class CustomerBulkEditViewModel(
    IReadOnlyList<Customer> customers,
    decimal defaultLimit,
    IBulkUpdateService bulk,
    IDialogService dialogs,
    ILogger logger) : BulkEditViewModel(customers.Count, "customer", "customers", dialogs, logger)
{
    public IReadOnlyList<string> LimitModes { get; } = [$"Use the store default ({defaultLimit:C})", "Set every limit to ($)"];
    public IReadOnlyList<string> StatusChoices { get; } = ["Open", "Closed (cannot be charged)"];

    [ObservableProperty] private bool _changeLimit;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LimitIsOwn))]
    private int _limitMode;

    [ObservableProperty] private string _limitText = "";

    [ObservableProperty] private bool _changeStatus;
    [ObservableProperty] private int _statusChoice;

    public bool LimitIsOwn => LimitMode == 1;

    private CustomerBulkChange? _change;

    protected override IReadOnlyList<string> Describe()
    {
        var lines = new List<string>();
        decimal? limit = null;
        bool? active = null;

        if (ChangeLimit)
        {
            if (LimitIsOwn)
            {
                if (string.IsNullOrWhiteSpace(LimitText)) throw new PosException("Enter the credit limit, e.g. 75.00.");
                limit = ParseAmount(LimitText, "Enter the credit limit as an amount, e.g. 75.00.");
                lines.Add($"Credit limit: {limit:C}");
            }
            else
            {
                lines.Add($"Credit limit: the store default ({defaultLimit:C})");
            }
        }
        if (ChangeStatus)
        {
            active = StatusChoice == 0;
            lines.Add(active.Value ? "Account: open" : "Account: closed");
        }

        _change = new CustomerBulkChange(ChangeLimit, limit, active);
        return lines;
    }

    protected override Task<BulkUpdateResult> SaveAsync() =>
        bulk.UpdateCustomersAsync(customers.Select(c => c.Id).ToList(), _change!);
}
