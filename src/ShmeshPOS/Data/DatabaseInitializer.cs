using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Models;
using ShmeshPOS.Security;
using ShmeshPOS.Services;

namespace ShmeshPOS.Data;

public interface IDatabaseInitializer
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
}

/// <summary>Applies migrations and inserts first-run data. Every seed step is skipped when its table already has rows.</summary>
public class DatabaseInitializer(
    IDbContextFactory<PosDbContext> dbFactory,
    IOptions<DatabaseOptions> databaseOptions,
    IOptions<SeedOptions> seedOptions,
    IBackupService backups,
    TimeProvider clock,
    ILogger<DatabaseInitializer> logger) : IDatabaseInitializer
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);

        if (databaseOptions.Value.AutoMigrate)
        {
            var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
            if (pending.Count > 0)
            {
                // A database an older version already used holds the store's data: back it up before changing it.
                // A brand-new database has no applied migrations and nothing to lose.
                var applied = (await db.Database.GetAppliedMigrationsAsync(cancellationToken)).ToList();
                if (applied.Count > 0)
                    await BackUpBeforeMigratingAsync(applied[^1], cancellationToken);

                logger.LogInformation("Applying {Count} database migration(s): {Migrations}", pending.Count, pending);
                await db.Database.MigrateAsync(cancellationToken);
            }
        }

        await SeedPaymentMethodsAsync(db, cancellationToken);
        await SeedSettingsAsync(db, cancellationToken);
        await SeedAdministratorAsync(db, cancellationToken);
        if (seedOptions.Value.SampleData)
            await SeedSampleCatalogAsync(db, cancellationToken);
    }

    /// <summary>
    /// The database was made by an older version. Nothing in it is changed unless a backup exists first; the
    /// start-up screen shows the reason and offers Retry.
    /// </summary>
    private async Task BackUpBeforeMigratingAsync(string databaseVersion, CancellationToken ct)
    {
        if (!databaseOptions.Value.BackupBeforeMigrate)
        {
            logger.LogWarning("Updating the database from {DatabaseVersion} without a backup: Database:BackupBeforeMigrate is off", databaseVersion);
            return;
        }

        if (!backups.CanBackupHere)
        {
            logger.LogError("The database ({DatabaseVersion}) must be updated for this version, but this computer cannot back it up first", databaseVersion);
            throw new PosException(
                "The database has to be updated for this version of Shmesh POS, and it is backed up first.\n" +
                "This computer cannot make the backup.\n\n" +
                "Update and start Shmesh POS on the main computer (the database server) first, then press Retry here.");
        }

        try
        {
            var backup = await backups.BackupBeforeMigrationAsync(ct);
            logger.LogInformation("Database ({DatabaseVersion}) backed up to {File} before updating it", databaseVersion, backup.Path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not only the backup's own PosException: a backup folder that cannot be written or a pg_dump that will
            // not start throws something else, and must not be reported as "unable to connect to the database".
            logger.LogError(ex, "The backup before updating the database ({DatabaseVersion}) failed; the database was not changed", databaseVersion);
            var reason = ex is PosException
                ? ex.Message
                : $"The backup could not be made: {ex.Message}\nBackup folder: {backups.Folder}";
            throw new PosException(
                "The database has to be updated for this version of Shmesh POS, but the backup that is made first failed.\n" +
                "Nothing was changed.\n\n" + reason + "\n\nPress Retry, or see the log in " +
                System.IO.Path.Combine(App.DataDirectory, "logs") + ".", ex);
        }
    }

    /// <summary>Adds any built-in payment method missing by code, so upgraded databases get new ones too.</summary>
    private async Task SeedPaymentMethodsAsync(PosDbContext db, CancellationToken ct)
    {
        PaymentMethod[] defaults =
        [
            new() { Code = "CASH", Name = "Cash", Kind = PaymentKind.Cash, SortOrder = 1 },
            new() { Code = "CREDIT", Name = "Credit Card", Kind = PaymentKind.Card, SortOrder = 2 },
            new() { Code = "DEBIT", Name = "Debit Card", Kind = PaymentKind.Card, SortOrder = 3 },
            new() { Code = "OTHER", Name = "Other", Kind = PaymentKind.Other, SortOrder = 4 },
            new() { Code = "ACCOUNT", Name = "Charge to Account", Kind = PaymentKind.Account, SortOrder = 5 },
        ];

        var existing = await db.PaymentMethods.Select(m => m.Code).ToListAsync(ct);
        var missing = defaults.Where(d => !existing.Contains(d.Code)).ToList();
        if (missing.Count == 0)
            return;

        db.PaymentMethods.AddRange(missing);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Added payment methods: {Codes}", missing.Select(m => m.Code));
    }

    private async Task SeedSettingsAsync(PosDbContext db, CancellationToken ct)
    {
        if (await db.StoreSettings.AnyAsync(s => s.Key == SettingsService.DefaultCreditLimitKey, ct))
            return;

        db.StoreSettings.Add(new StoreSetting
        {
            Key = SettingsService.DefaultCreditLimitKey,
            Value = SettingsService.FallbackDefaultCreditLimit.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
            UpdatedAt = clock.GetUtcNow().UtcDateTime,
        });
        await db.SaveChangesAsync(ct);
    }

    private async Task SeedAdministratorAsync(PosDbContext db, CancellationToken ct)
    {
        if (await db.Users.AnyAsync(ct))
            return;

        var seed = seedOptions.Value;
        if (!PinHasher.IsValidPinFormat(seed.AdminPin))
        {
            throw new PosException(
                $"No users exist yet. Set Seed:AdminPin ({PinHasher.MinPinLength}-{PinHasher.MaxPinLength} digits) in the configuration and restart.");
        }

        db.Users.Add(new User
        {
            Username = seed.AdminUsername,
            DisplayName = seed.AdminDisplayName,
            PinHash = PinHasher.Hash(seed.AdminPin),
            Role = UserRole.Administrator,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        });
        await db.SaveChangesAsync(ct);
        logger.LogWarning("Created initial administrator {Username} from Seed:AdminPin. Change this PIN before going live.", seed.AdminUsername);
    }

    private async Task SeedSampleCatalogAsync(PosDbContext db, CancellationToken ct)
    {
        if (await db.Categories.AnyAsync(ct))
            return;

        var now = clock.GetUtcNow().UtcDateTime;
        var code = 100;

        Category Cat(string name, int sort, string color, params (string Name, decimal Price)[] items)
        {
            var category = new Category { Name = name, SortOrder = sort, Color = color };
            var i = 0;
            foreach (var (itemName, price) in items)
            {
                code++;
                category.Products.Add(new Product
                {
                    Name = itemName,
                    Code = code.ToString(),
                    Sku = $"{name[..3].ToUpperInvariant()}-{code}",
                    Price = price,
                    TaxRate = 0m,
                    SortOrder = ++i,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }
            return category;
        }

        db.Categories.AddRange(
            Cat("Drinks", 1, "#2563EB",
                ("Coke", 2.00m), ("Diet Coke", 2.00m), ("Pepsi", 2.00m), ("Sprite", 2.00m),
                ("Water", 1.50m), ("Orange Juice", 2.50m), ("Iced Tea", 2.00m), ("Coffee", 1.75m), ("Hot Tea", 1.50m)),
            Cat("Food", 2, "#DC2626",
                ("Hot Dog", 3.50m), ("Pizza Slice", 3.00m), ("Bagel", 2.25m), ("Sandwich", 5.00m),
                ("Soup", 3.50m), ("French Fries", 2.75m)),
            Cat("Snacks", 3, "#D97706",
                ("Chips", 1.50m), ("Pretzels", 1.50m), ("Popcorn", 2.00m), ("Cookie", 1.25m), ("Granola Bar", 1.25m)),
            Cat("Candy", 4, "#DB2777",
                ("Chocolate Bar", 1.50m), ("Gummies", 1.00m), ("Lollipop", 0.50m), ("Gum", 1.00m)),
            Cat("Other", 5, "#059669",
                ("Ice Cream", 2.50m), ("Fruit Cup", 2.00m), ("Pickle", 1.00m)));

        await db.SaveChangesAsync(ct);

        // Start the register's main screen with the first ten sample items.
        var firstTen = await db.Products.OrderBy(p => p.Category!.SortOrder).ThenBy(p => p.SortOrder).Take(CatalogAdminService.MaxMainScreenItems).ToListAsync(ct);
        foreach (var p in firstTen) p.ShowOnMainScreen = true;
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Seeded sample canteen catalog");
    }
}
