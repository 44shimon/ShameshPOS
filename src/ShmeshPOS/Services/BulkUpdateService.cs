using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ShmeshPOS.Data;
using ShmeshPOS.Models;
using ShmeshPOS.Security;

namespace ShmeshPOS.Services;

public enum PriceChangeKind
{
    /// <summary>Every selected product gets this price.</summary>
    SetTo,

    /// <summary>Each price goes up (positive) or down (negative) by this percentage, rounded to the cent.</summary>
    Percent,
}

public sealed record PriceChange(PriceChangeKind Kind, decimal Value)
{
    public decimal Apply(decimal price) => Kind == PriceChangeKind.SetTo
        ? Value
        : decimal.Round(price * (1m + Value / 100m), 2, MidpointRounding.AwayFromZero);
}

/// <summary>What to change on every selected product. A null field is left as it is.</summary>
/// <param name="TaxRate">As a fraction, e.g. 0.08875.</param>
public sealed record ProductBulkChange(int? CategoryId = null, PriceChange? Price = null, decimal? TaxRate = null, bool? IsActive = null)
{
    public bool IsEmpty => CategoryId is null && Price is null && TaxRate is null && IsActive is null;
}

/// <summary>What to change on every selected customer. A null/false field is left as it is.</summary>
/// <param name="ChangeCreditLimit">Set the limit to <paramref name="CreditLimit"/>; null there means "use the store default".</param>
public sealed record CustomerBulkChange(bool ChangeCreditLimit = false, decimal? CreditLimit = null, bool? IsActive = null)
{
    public bool IsEmpty => !ChangeCreditLimit && IsActive is null;
}

/// <param name="Changed">Records that were actually different afterwards.</param>
/// <param name="Unchanged">Selected records that already had the new values.</param>
/// <param name="Backup">The backup made before the change.</param>
public sealed record BulkUpdateResult(int Changed, int Unchanged, BackupInfo Backup);

public interface IBulkUpdateService
{
    Task<BulkUpdateResult> UpdateProductsAsync(IReadOnlyCollection<int> productIds, ProductBulkChange change,
        CancellationToken cancellationToken = default);

    Task<BulkUpdateResult> UpdateCustomersAsync(IReadOnlyCollection<int> customerIds, CustomerBulkChange change,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Changes many products or customers in one step. Everything is checked first, then a full database backup is
/// made, and only then are the records changed, all together or not at all. No backup, no change.
/// </summary>
public class BulkUpdateService(
    IDbContextFactory<PosDbContext> dbFactory,
    IBackupService backups,
    ISessionService session,
    TimeProvider clock,
    ILogger<BulkUpdateService> logger) : IBulkUpdateService
{
    public const decimal MaxPercent = 1000m;

    public async Task<BulkUpdateResult> UpdateProductsAsync(IReadOnlyCollection<int> productIds, ProductBulkChange change,
        CancellationToken cancellationToken = default)
    {
        var admin = Require(Permission.ManageProducts, "change products");
        var ids = productIds.Distinct().ToList();
        if (ids.Count == 0) throw new PosException("Tick the products to change first.");
        if (change.IsEmpty) throw new PosException("Choose at least one thing to change.");

        if (change.Price is { Kind: PriceChangeKind.SetTo, Value: var amount } &&
            (amount is < 0 or > CatalogAdminService.MaxPrice || decimal.Round(amount, 2) != amount))
            throw new PosException("Enter a price between $0.00 and $99,999,999.99, with at most 2 decimal places.");
        if (change.Price is { Kind: PriceChangeKind.Percent, Value: var percent } && (percent == 0 || percent < -100 || percent > MaxPercent))
            throw new PosException("Enter a percentage above 0, up to 100 to lower prices or 1000 to raise them.");
        if (change.TaxRate is { } rate && (rate is < 0 or >= 1 || decimal.Round(rate, 5) != rate))
            throw new PosException("Tax rate must be between 0% and 99.999%, with at most 3 decimal places.");

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        if (change.CategoryId is { } categoryId && !await db.Categories.AnyAsync(c => c.Id == categoryId, cancellationToken))
            throw new PosException("Choose a category.");

        var products = await db.Products.Where(p => ids.Contains(p.Id)).ToListAsync(cancellationToken);
        if (products.Count != ids.Count)
            throw new PosException("Some of the ticked products no longer exist. Reload the list and try again.");

        // Work out every new value before touching anything, so one bad price stops the whole update.
        var newPrices = new Dictionary<int, decimal>();
        if (change.Price is { } priceChange)
        {
            foreach (var p in products)
            {
                var price = priceChange.Apply(p.Price);
                if (price is < 0 or > CatalogAdminService.MaxPrice)
                    throw new PosException($"The new price of {p.Name} would be {price:C}, which is not allowed. Nothing was changed.");
                newPrices[p.Id] = price;
            }
        }

        var backup = await backups.BackupBeforeAsync("the bulk product update", cancellationToken);

        var now = clock.GetUtcNow().UtcDateTime;
        var changed = 0;
        foreach (var p in products)
        {
            var notes = new List<string>();
            if (change.CategoryId is { } category && category != p.CategoryId)
            {
                notes.Add($"category {p.CategoryId} → {category}");
                p.CategoryId = category;
            }
            if (newPrices.TryGetValue(p.Id, out var price) && price != p.Price)
            {
                notes.Add($"price {p.Price:0.00} → {price:0.00}");
                p.Price = price;
            }
            if (change.TaxRate is { } tax && tax != p.TaxRate)
            {
                notes.Add($"tax {p.TaxRate} → {tax}");
                p.TaxRate = tax;
            }
            if (change.IsActive is { } active && active != p.IsActive)
            {
                notes.Add(active ? "enabled" : "disabled");
                p.IsActive = active;
            }
            if (notes.Count == 0) continue;

            p.UpdatedAt = now;
            changed++;
            logger.LogInformation("Admin {AdminId} bulk-updated product {ProductId} ({Name}): {Changes}", admin.Id, p.Id, p.Name, string.Join("; ", notes));
        }

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Admin {AdminId} bulk-updated {Changed} of {Selected} products; backup {Backup}",
            admin.Id, changed, products.Count, backup.Path);
        return new BulkUpdateResult(changed, products.Count - changed, backup);
    }

    public async Task<BulkUpdateResult> UpdateCustomersAsync(IReadOnlyCollection<int> customerIds, CustomerBulkChange change,
        CancellationToken cancellationToken = default)
    {
        var admin = Require(Permission.ManageCustomers, "change customers");
        var ids = customerIds.Distinct().ToList();
        if (ids.Count == 0) throw new PosException("Tick the customers to change first.");
        if (change.IsEmpty) throw new PosException("Choose at least one thing to change.");
        if (change is { ChangeCreditLimit: true, CreditLimit: { } limit } &&
            (limit < 0 || limit > SettingsService.MaxCreditLimit || decimal.Round(limit, 2) != limit))
            throw new PosException("Enter a credit limit between $0.00 and $99,999,999.99.");

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var customers = await db.Customers.Where(c => ids.Contains(c.Id)).ToListAsync(cancellationToken);
        if (customers.Count != ids.Count)
            throw new PosException("Some of the ticked customers no longer exist. Reload the list and try again.");

        var backup = await backups.BackupBeforeAsync("the bulk customer update", cancellationToken);

        var now = clock.GetUtcNow().UtcDateTime;
        var changed = 0;
        foreach (var c in customers)
        {
            var notes = new List<string>();
            if (change.ChangeCreditLimit && change.CreditLimit != c.CreditLimit)
            {
                notes.Add($"limit {c.CreditLimit?.ToString("0.00") ?? "default"} → {change.CreditLimit?.ToString("0.00") ?? "default"}");
                c.CreditLimit = change.CreditLimit;
            }
            if (change.IsActive is { } active && active != c.IsActive)
            {
                notes.Add(active ? "reopened" : "closed");
                c.IsActive = active;
            }
            if (notes.Count == 0) continue;

            c.UpdatedAt = now;
            changed++;
            logger.LogInformation("Admin {AdminId} bulk-updated customer {CustomerId} ({Account}): {Changes}", admin.Id, c.Id, c.AccountNumber, string.Join("; ", notes));
        }

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation("Admin {AdminId} bulk-updated {Changed} of {Selected} customers; backup {Backup}",
            admin.Id, changed, customers.Count, backup.Path);
        return new BulkUpdateResult(changed, customers.Count - changed, backup);
    }

    private User Require(Permission permission, string action)
    {
        if (session.CurrentUser is not { } user || !session.HasPermission(permission))
            throw new PosException($"You are not allowed to {action}.");
        return user;
    }
}
