using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Models;
using ShmeshPOS.Services;
using ShmeshPOS.Services.Import;

namespace ShmeshPOS.Tests;

/// <summary>Stands in for pg_dump: records each backup that was asked for, and can be made to fail.</summary>
internal sealed class FakeBackups : IBackupService
{
    public List<string> Reasons { get; } = [];
    public bool CanBackupHere { get; set; } = true;
    public bool Fail { get; set; }

    /// <summary>Thrown as it is, like a backup folder that cannot be written (not the backup's own PosException).</summary>
    public Exception? Error { get; set; }
    public DateTime? LastRecordedUtc { get; set; }

    /// <summary>Runs at the moment of the backup, to look at the database as the backup would see it.</summary>
    public Func<Task>? OnBackup { get; set; }

    public string Folder => Path.GetTempPath();
    public BackupInfo? LastBackup() => null;
    public Task<BackupInfo> BackupNowAsync(CancellationToken cancellationToken = default) => BackupBeforeAsync("manual", cancellationToken);
    public Task<DateTime?> LastRecordedBackupUtcAsync(CancellationToken cancellationToken = default) => Task.FromResult(LastRecordedUtc);
    public Task<BackupInfo> BackupBeforeMigrationAsync(CancellationToken cancellationToken = default) => BackupBeforeAsync("the database update", cancellationToken);

    public async Task<BackupInfo> BackupBeforeAsync(string what, CancellationToken cancellationToken = default)
    {
        if (!CanBackupHere) throw new PosException("This computer cannot make a backup.");
        if (Fail) throw new PosException("The backup failed. See the log for details.");
        if (Error is not null) throw Error;
        if (OnBackup is not null) await OnBackup();
        Reasons.Add(what);
        return new BackupInfo(Path.Combine(Folder, "shmesh_pos_test.backup"), DateTime.Now, 1234);
    }
}

public class ListExportTests
{
    [Fact]
    public void Cells_with_commas_quotes_and_formula_starts_are_written_safely()
    {
        var category = new Category { Id = 1, Name = "Bakery, fresh" };
        var csv = ListExport.ProductsCsv(
        [
            new Product { Name = "Bagel \"Deluxe\"", Category = category, Price = 3m, TaxRate = 0.08875m, Barcode = "049000000443", SortOrder = 2 },
            new Product { Name = "=SUM(A1)", Category = category, Price = 1.5m, IsActive = false },
        ]);

        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("Name,Category,Price,Tax Rate,Code,SKU,Barcode,Active,Button Order", lines[0]);
        // The barcode is written as ="049000000443", so Excel keeps it as text with its leading zero; the tax rate
        // likewise, because Excel would save a bare 8.875% as 8.88%.
        Assert.Equal("\"Bagel \"\"Deluxe\"\"\",\"Bakery, fresh\",3.00,\"=\"\"8.875%\"\"\",,,\"=\"\"049000000443\"\"\",yes,2", lines[1]);
        Assert.Equal("'=SUM(A1),\"Bakery, fresh\",1.50,\"=\"\"0%\"\"\",,,,no,0", lines[2]); // not run as a formula by Excel
    }

    [Fact]
    public void A_tax_rate_below_one_percent_is_exported_so_that_it_reads_back_as_the_same_rate()
    {
        var csv = ListExport.ProductsCsv([new Product { Name = "Low Tax", Price = 1m, TaxRate = 0.005m }]);
        Assert.Equal("\"=\"\"0.5%\"\"\"", csv.Split("\r\n")[1].Split(',')[3]);

        // As the import reads that cell, straight from the file or after Excel has saved it as plain 0.5%.
        var map = ColumnMap.Build(["Tax Rate"], new Dictionary<string, string[]> { ["Tax"] = ["Tax Rate"] });
        var cell = map.Get(new ImportRow(2, ["=\"0.5%\""]), "Tax");
        Assert.Equal("0.5%", cell);
        Assert.True(ImportValue.TryTaxRate(cell!, out var rate));
        Assert.Equal(0.005m, rate); // a bare "0.5" would have come back as 50%
    }

    [Theory]
    [InlineData("49000000443", "049000000443", true)]              // leading zero dropped
    [InlineData("4.00638E+12", "4006381333931", true)]              // 13 digits shown with 6
    [InlineData("1.2345678901234568E+18", "1234567890123456789", true)]
    [InlineData("4.00638E+12", "4006399999999", false)]             // a different barcode
    [InlineData("049000000443", "049000000443", false)]             // untouched
    [InlineData("124", "0123", false)]
    [InlineData("12345", "A-012345", false)]                        // Excel leaves text alone
    public void A_code_that_excel_turned_into_a_number_is_recognised(string inFile, string stored, bool damaged) =>
        Assert.Equal(damaged, ImportValue.IsExcelNumberOf(inFile, stored));

    [Fact]
    public void Text_cells_are_unwrapped_and_columns_marked_not_imported_are_never_read()
    {
        var map = ColumnMap.Build(["Name", "Barcode", "Phone", "Balance (not imported)"], new Dictionary<string, string[]>
        {
            ["Name"] = ["Name"],
            ["Barcode"] = ["Barcode"],
            ["Phone"] = ["Phone"],
            ["Balance"] = ["Balance", "Opening Balance"],
        });
        var row = new ImportRow(2, ["Coke", "=\"049000000443\"", "=\"'+1 555 0100\"", "250.00"]);

        Assert.Equal("049000000443", map.Get(row, "Barcode"));
        Assert.Equal("+1 555 0100", map.Get(row, "Phone"));
        Assert.False(map.Has("Balance"));
    }

    [Fact]
    public void Customer_export_has_the_import_headings_and_keeps_blank_limits_blank()
    {
        var csv = ListExport.CustomersCsv(
        [
            new Customer { AccountNumber = "1001", Name = "Dana Levi", Phone = "+1 555 0100", Address = "12 Main St, Apt 4", Balance = -2.5m },
            new Customer { AccountNumber = "A-7", Name = "Sam Cohen", CreditLimit = 75m, IsActive = false },
        ]);

        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("Account Number,Name,Phone,Address,Email,Credit Limit,Balance (not imported),Notes,Active", lines[0]);
        Assert.Equal("\"=\"\"1001\"\"\",Dana Levi,\"=\"\"'+1 555 0100\"\"\",\"12 Main St, Apt 4\",,,-2.50,,yes", lines[1]);
        Assert.Equal("\"=\"\"A-7\"\"\",Sam Cohen,,,,75.00,0.00,,no", lines[2]);
    }
}

public class BackupCleanupTests
{
    [Fact]
    public void An_old_backup_that_cannot_be_deleted_is_left_and_does_not_fail_the_backup()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"shmesh-backups-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var locked = Path.Combine(folder, "shmesh_pos_20200101_010101.backup");
        var old = Path.Combine(folder, "shmesh_pos_20200102_010101.backup");
        var recent = Path.Combine(folder, "shmesh_pos_recent.backup");
        try
        {
            foreach (var file in new[] { locked, old, recent }) File.WriteAllText(file, "backup");
            foreach (var file in new[] { locked, old }) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-90));
            File.SetAttributes(locked, FileAttributes.ReadOnly);   // deleting it throws UnauthorizedAccessException, not IOException

            var service = new BackupService(new ConfigurationBuilder().Build(), null!,
                Options.Create(new BackupOptions { Folder = folder, KeepDays = 30 }), new SessionService(), TimeProvider.System,
                NullLogger<BackupService>.Instance);
            service.DeleteOldBackups();

            Assert.True(File.Exists(locked));
            Assert.False(File.Exists(old));     // the one it could delete is still tidied away
            Assert.True(File.Exists(recent));
        }
        finally
        {
            File.SetAttributes(locked, FileAttributes.Normal);
            Directory.Delete(folder, recursive: true);
        }
    }
}

[Collection(PostgresTestBase.CollectionName)]
public class BulkUpdateTests : PostgresTestBase
{
    private readonly FakeBackups _backups = new();

    private BulkUpdateService Bulk() => new(DbFactory, _backups, Session, TimeProvider.System, NullLogger<BulkUpdateService>.Instance);

    private CatalogAdminService Catalog() => new(DbFactory, Session, TimeProvider.System, NullLogger<CatalogAdminService>.Instance);

    private CustomerService Customers() =>
        new(DbFactory, Session, Options.Create(new PosOptions()), TimeProvider.System, NullLogger<CustomerService>.Instance);

    private ImportService Importer() => new(DbFactory, Session, Options.Create(new PosOptions { TerminalName = "TEST-1" }),
        TimeProvider.System, NullLogger<ImportService>.Instance);

    private void SignInAsCashier() =>
        Session.SignIn(new User { Id = Session.CurrentUser!.Id, Username = "c", DisplayName = "C", PinHash = "x", Role = UserRole.Cashier });

    private async Task<(Product A, Product B, Product Untouched)> ThreeProductsAsync()
    {
        var category = (await Catalog().GetCategoriesAsync())[0];
        var a = await Catalog().SaveProductAsync(new ProductInput(0, "Bulk A", category.Id, null, null, null, 1.99m, 0m, 0, true));
        var b = await Catalog().SaveProductAsync(new ProductInput(0, "Bulk B", category.Id, null, null, null, 10.00m, 0m, 0, true));
        var c = await Catalog().SaveProductAsync(new ProductInput(0, "Bulk C", category.Id, null, null, null, 5.00m, 0m, 0, true));
        return (a, b, c);
    }

    [PostgresFact]
    public async Task Products_are_changed_together_after_a_backup()
    {
        var (a, b, untouched) = await ThreeProductsAsync();
        var other = (await Catalog().GetCategoriesAsync())[1];

        // The backup must see the old prices: it is made before anything is written.
        _backups.OnBackup = async () =>
        {
            await using var check = DbFactory.CreateDbContext();
            Assert.Equal(1.99m, (await check.Products.SingleAsync(p => p.Id == a.Id)).Price);
        };

        var result = await Bulk().UpdateProductsAsync([a.Id, b.Id],
            new ProductBulkChange(other.Id, new PriceChange(PriceChangeKind.Percent, 5m), 0.08875m, false));

        Assert.Equal(2, result.Changed);
        Assert.Equal(0, result.Unchanged);
        Assert.Equal(["the bulk product update"], _backups.Reasons);

        await using var db = DbFactory.CreateDbContext();
        var savedA = await db.Products.SingleAsync(p => p.Id == a.Id);
        var savedB = await db.Products.SingleAsync(p => p.Id == b.Id);
        Assert.Equal(2.09m, savedA.Price);   // 1.99 × 1.05 = 2.0895, rounded to the cent
        Assert.Equal(10.50m, savedB.Price);
        Assert.All([savedA, savedB], p =>
        {
            Assert.Equal(other.Id, p.CategoryId);
            Assert.Equal(0.08875m, p.TaxRate);
            Assert.False(p.IsActive);
        });

        var kept = await db.Products.SingleAsync(p => p.Id == untouched.Id);
        Assert.Equal(5.00m, kept.Price);
        Assert.True(kept.IsActive);
    }

    [PostgresFact]
    public async Task A_price_saved_on_another_register_during_the_backup_is_built_on_not_overwritten()
    {
        var (a, b, _) = await ThreeProductsAsync();

        // While the backup runs, someone else reprices A from 1.99 to 3.00.
        _backups.OnBackup = async () =>
        {
            await using var other = DbFactory.CreateDbContext();
            (await other.Products.SingleAsync(p => p.Id == a.Id)).Price = 3.00m;
            await other.SaveChangesAsync();
        };

        var result = await Bulk().UpdateProductsAsync([a.Id, b.Id], new ProductBulkChange(Price: new PriceChange(PriceChangeKind.Percent, 10m)));

        Assert.Equal(2, result.Changed);
        await using var db = DbFactory.CreateDbContext();
        Assert.Equal(3.30m, (await db.Products.SingleAsync(p => p.Id == a.Id)).Price);   // 10% on 3.00, not 2.19 from the old 1.99
        Assert.Equal(11.00m, (await db.Products.SingleAsync(p => p.Id == b.Id)).Price);
    }

    [PostgresFact]
    public async Task A_product_deleted_during_the_backup_stops_the_update_and_nothing_is_changed()
    {
        var (a, b, _) = await ThreeProductsAsync();
        _backups.OnBackup = async () =>
        {
            await using var other = DbFactory.CreateDbContext();
            other.Products.Remove(await other.Products.SingleAsync(p => p.Id == b.Id));
            await other.SaveChangesAsync();
        };

        var ex = await Assert.ThrowsAsync<PosException>(() =>
            Bulk().UpdateProductsAsync([a.Id, b.Id], new ProductBulkChange(Price: new PriceChange(PriceChangeKind.SetTo, 99m))));

        Assert.Contains("Nothing was changed", ex.Message);
        await using var db = DbFactory.CreateDbContext();
        Assert.Equal(1.99m, (await db.Products.SingleAsync(p => p.Id == a.Id)).Price);
    }

    [PostgresFact]
    public async Task Prices_can_be_set_or_lowered_and_records_already_right_are_counted_as_unchanged()
    {
        var (a, b, _) = await ThreeProductsAsync();

        var set = await Bulk().UpdateProductsAsync([a.Id, b.Id], new ProductBulkChange(Price: new PriceChange(PriceChangeKind.SetTo, 10.00m)));
        Assert.Equal(1, set.Changed);    // A: 1.99 → 10.00
        Assert.Equal(1, set.Unchanged);  // B was already 10.00

        await Bulk().UpdateProductsAsync([a.Id], new ProductBulkChange(Price: new PriceChange(PriceChangeKind.Percent, -25m)));
        await using var db = DbFactory.CreateDbContext();
        Assert.Equal(7.50m, (await db.Products.SingleAsync(p => p.Id == a.Id)).Price);
        Assert.Equal(2, _backups.Reasons.Count); // one backup per bulk update
    }

    [PostgresFact]
    public async Task Nothing_is_changed_when_the_backup_fails()
    {
        var (a, b, _) = await ThreeProductsAsync();
        var customer = await Customers().SaveCustomerAsync(new CustomerInput(0, null, "Keep Me", null, null, null, 20m, true));
        _backups.Fail = true;

        await Assert.ThrowsAsync<PosException>(() =>
            Bulk().UpdateProductsAsync([a.Id, b.Id], new ProductBulkChange(Price: new PriceChange(PriceChangeKind.SetTo, 99m))));
        await Assert.ThrowsAsync<PosException>(() =>
            Bulk().UpdateCustomersAsync([customer.Id], new CustomerBulkChange(ChangeCreditLimit: true, CreditLimit: 500m)));

        await using var db = DbFactory.CreateDbContext();
        Assert.Equal(1.99m, (await db.Products.SingleAsync(p => p.Id == a.Id)).Price);
        Assert.Equal(10.00m, (await db.Products.SingleAsync(p => p.Id == b.Id)).Price);
        Assert.Equal(20m, (await db.Customers.SingleAsync(c => c.Id == customer.Id)).CreditLimit);
    }

    [PostgresFact]
    public async Task Bad_requests_are_refused_before_any_backup_is_made()
    {
        var (a, b, _) = await ThreeProductsAsync();

        await Assert.ThrowsAsync<PosException>(() => Bulk().UpdateProductsAsync([], new ProductBulkChange(IsActive: false)));
        await Assert.ThrowsAsync<PosException>(() => Bulk().UpdateProductsAsync([a.Id], new ProductBulkChange()));
        await Assert.ThrowsAsync<PosException>(() => Bulk().UpdateProductsAsync([a.Id], new ProductBulkChange(CategoryId: 987654)));
        await Assert.ThrowsAsync<PosException>(() => Bulk().UpdateProductsAsync([a.Id, 987654], new ProductBulkChange(IsActive: false)));
        await Assert.ThrowsAsync<PosException>(() => Bulk().UpdateProductsAsync([a.Id], new ProductBulkChange(TaxRate: 1.5m)));
        await Assert.ThrowsAsync<PosException>(() =>
            Bulk().UpdateProductsAsync([a.Id], new ProductBulkChange(Price: new PriceChange(PriceChangeKind.SetTo, -1m))));
        await Assert.ThrowsAsync<PosException>(() =>
            Bulk().UpdateProductsAsync([a.Id], new ProductBulkChange(Price: new PriceChange(PriceChangeKind.Percent, -150m))));

        // One price that would go over the maximum stops the whole update, naming the product.
        var dear = await Catalog().SaveProductAsync(new ProductInput(0, "Very Dear", a.CategoryId, null, null, null, 90_000_000m, 0m, 0, true));
        var ex = await Assert.ThrowsAsync<PosException>(() =>
            Bulk().UpdateProductsAsync([b.Id, dear.Id], new ProductBulkChange(Price: new PriceChange(PriceChangeKind.Percent, 50m))));
        Assert.Contains("Very Dear", ex.Message);

        SignInAsCashier();
        await Assert.ThrowsAsync<PosException>(() => Bulk().UpdateProductsAsync([a.Id], new ProductBulkChange(IsActive: false)));
        await Assert.ThrowsAsync<PosException>(() => Bulk().UpdateCustomersAsync([1], new CustomerBulkChange(IsActive: false)));

        Assert.Empty(_backups.Reasons);
        await using var db = DbFactory.CreateDbContext();
        Assert.Equal(10.00m, (await db.Products.SingleAsync(p => p.Id == b.Id)).Price);
        Assert.True((await db.Products.SingleAsync(p => p.Id == a.Id)).IsActive);
    }

    [PostgresFact]
    public async Task Customers_get_a_limit_or_the_store_default_and_can_be_closed_together()
    {
        var one = await Customers().SaveCustomerAsync(new CustomerInput(0, null, "One", null, null, null, 20m, true));
        var two = await Customers().SaveCustomerAsync(new CustomerInput(0, null, "Two", null, null, null, null, true));
        var three = await Customers().SaveCustomerAsync(new CustomerInput(0, null, "Three", null, null, null, 30m, true));

        var result = await Bulk().UpdateCustomersAsync([one.Id, two.Id], new CustomerBulkChange(ChangeCreditLimit: true, CreditLimit: 150m, IsActive: false));
        Assert.Equal(2, result.Changed);
        Assert.Equal(["the bulk customer update"], _backups.Reasons);

        await using (var db = DbFactory.CreateDbContext())
        {
            Assert.All(await db.Customers.Where(c => c.Id == one.Id || c.Id == two.Id).ToListAsync(), c =>
            {
                Assert.Equal(150m, c.CreditLimit);
                Assert.False(c.IsActive);
            });
            var kept = await db.Customers.SingleAsync(c => c.Id == three.Id);
            Assert.Equal(30m, kept.CreditLimit);
            Assert.True(kept.IsActive);
        }

        // Back to the store default (no own limit), leaving open/closed alone.
        await Bulk().UpdateCustomersAsync([one.Id, three.Id], new CustomerBulkChange(ChangeCreditLimit: true, CreditLimit: null));
        await using var after = DbFactory.CreateDbContext();
        Assert.Null((await after.Customers.SingleAsync(c => c.Id == one.Id)).CreditLimit);
        Assert.False((await after.Customers.SingleAsync(c => c.Id == one.Id)).IsActive);
        Assert.Null((await after.Customers.SingleAsync(c => c.Id == three.Id)).CreditLimit);
        Assert.True((await after.Customers.SingleAsync(c => c.Id == three.Id)).IsActive);

        await Assert.ThrowsAsync<PosException>(() => Bulk().UpdateCustomersAsync([one.Id], new CustomerBulkChange(ChangeCreditLimit: true, CreditLimit: -5m)));
        await Assert.ThrowsAsync<PosException>(() => Bulk().UpdateCustomersAsync([one.Id], new CustomerBulkChange()));
    }

    [PostgresFact]
    public async Task An_exported_list_imports_back_with_nothing_to_change_until_it_is_edited()
    {
        var category = (await Catalog().GetCategoriesAsync())[0];
        await Catalog().SaveProductAsync(new ProductInput(0, "Bagel, \"Deluxe\"", category.Id, "B-1", null, "049000000443", 3.25m, 0.08875m, 7, true));
        await Catalog().SaveProductAsync(new ProductInput(0, "=Equals Bar", category.Id, null, "EQ-1", null, 1.00m, 0m, 0, false));
        await Customers().SaveCustomerAsync(new CustomerInput(0, null, "Dana Levi", "+1 555 0100", "dana@example.com", "Pays monthly, by cheque", 75m, true, "12 Main St, Apt 4"));
        await Customers().SaveCustomerAsync(new CustomerInput(0, "A-7", "Sam Cohen", null, null, null, null, false));

        var folder = Path.Combine(Path.GetTempPath(), $"shmesh-export-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var productsFile = Path.Combine(folder, "products.csv");
            var customersFile = Path.Combine(folder, "customers.csv");
            var bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            var products = await Catalog().GetProductsAsync();
            File.WriteAllText(productsFile, ListExport.ProductsCsv(products), bom);
            File.WriteAllText(customersFile, ListExport.CustomersCsv(await Customers().GetCustomersAsync()), bom);

            var productPlan = await Importer().PlanProductsAsync(ImportTable.Read(productsFile));
            Assert.Equal(products.Count, productPlan.Rows.Count);
            Assert.All(productPlan.Rows, r => Assert.Equal(ImportAction.Unchanged, r.Action));

            var customerPlan = await Importer().PlanCustomersAsync(ImportTable.Read(customersFile));
            Assert.Equal(2, customerPlan.Rows.Count);
            Assert.All(customerPlan.Rows, r => Assert.Equal(ImportAction.Unchanged, r.Action));

            // Edit one price in the file, as the administrator would in Excel: only that row is an update.
            File.WriteAllText(productsFile, File.ReadAllText(productsFile).Replace(",3.25,", ",3.75,"), bom);
            var edited = await Importer().PlanProductsAsync(ImportTable.Read(productsFile));
            var update = Assert.Single(edited.Rows, r => r.Action == ImportAction.Update);
            Assert.Equal("Bagel, \"Deluxe\"", update.Name);
            Assert.Equal(products.Count - 1, edited.UnchangedCount);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [PostgresFact]
    public async Task A_low_tax_rate_and_long_barcodes_survive_the_trip_through_a_file()
    {
        var category = (await Catalog().GetCategoriesAsync())[0];
        await Catalog().SaveProductAsync(new ProductInput(0, "Half Percent", category.Id, "007", null, "4006381333931", 2.00m, 0.005m, 0, true));
        var products = (await Catalog().GetProductsAsync()).Where(p => p.Name == "Half Percent").ToList();

        var path = Path.Combine(Path.GetTempPath(), $"shmesh-export-{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, ListExport.ProductsCsv(products), new UTF8Encoding(true));
        try
        {
            var plan = await Importer().PlanProductsAsync(ImportTable.Read(path));
            Assert.Equal(ImportAction.Unchanged, Assert.Single(plan.Rows).Action);   // 0.5% did not come back as 50%
        }
        finally
        {
            File.Delete(path);
        }
    }

    [PostgresFact]
    public async Task Codes_and_barcodes_that_excel_turned_into_numbers_are_not_taken_as_changes()
    {
        var category = (await Catalog().GetCategoriesAsync())[0];
        await Catalog().SaveProductAsync(new ProductInput(0, "Zero Cola", category.Id, "B-9", null, "049000000443", 2.00m, 0m, 0, true));
        await Catalog().SaveProductAsync(new ProductInput(0, "Long Bar", category.Id, null, null, "4006381333931", 1.00m, 0m, 0, true));
        await Catalog().SaveProductAsync(new ProductInput(0, "Only Barcode", category.Id, null, null, "012345678905", 4.00m, 0m, 0, true));

        // The file as Excel saves it when the columns were read as numbers, with one price edited on the way.
        var plan = await Importer().PlanProductsAsync(ImportTable.FromRows("products.csv",
        [
            ["Name", "Price", "Code", "Barcode"],
            ["Zero Cola", "2.50", "B-9", "49000000443"],
            ["Long Bar", "1.00", null, "4.00638E+12"],
            ["Only Barcode", "4.00", null, "12345678905"],
            ["Renamed Barcode", "4.00", null, "12345678905"],     // would otherwise become a second product
            ["Brand New", "3.00", null, "5.01234E+12"],           // nothing to compare it with: refused
        ]));

        Assert.Equal([ImportAction.Update, ImportAction.Unchanged, ImportAction.Unchanged, ImportAction.Error, ImportAction.Error],
            plan.Rows.Select(r => r.Action));
        Assert.Contains("price", plan.Rows[0].Detail);
        Assert.DoesNotContain("barcode →", plan.Rows[0].Detail);
        Assert.Contains("leading zeros", plan.Rows[3].Detail);
        Assert.Contains("turned into a number by Excel", plan.Rows[4].Detail);
        Assert.Contains(plan.Notes, n => n.Contains("Excel turned into a number"));

        await Importer().ApplyAsync(plan);
        await using var db = DbFactory.CreateDbContext();
        var cola = await db.Products.SingleAsync(p => p.Name == "Zero Cola");
        Assert.Equal(2.50m, cola.Price);
        Assert.Equal("049000000443", cola.Barcode);
        Assert.Equal("4006381333931", (await db.Products.SingleAsync(p => p.Name == "Long Bar")).Barcode);
        Assert.Equal("012345678905", (await db.Products.SingleAsync(p => p.Name == "Only Barcode")).Barcode);
    }

    [PostgresFact]
    public async Task An_exported_balance_never_becomes_an_opening_balance_and_lost_zeros_do_not_make_a_second_customer()
    {
        var owes = await Customers().SaveCustomerAsync(new CustomerInput(0, "A-7", "Sam Cohen", null, null, null, null, true));
        var zeros = await Customers().SaveCustomerAsync(new CustomerInput(0, "000123", "Zed Zero", null, null, null, null, true));
        await using (var setup = DbFactory.CreateDbContext())
        {
            (await setup.Customers.SingleAsync(c => c.Id == owes.Id)).Balance = 250m;
            await setup.SaveChangesAsync();
        }

        // Renumber Sam's account in the exported file: the row is a new customer, but owing nothing.
        var path = Path.Combine(Path.GetTempPath(), $"shmesh-export-{Guid.NewGuid():N}.csv");
        var exported = ListExport.CustomersCsv((await Customers().GetCustomersAsync()).Where(c => c.Id == owes.Id));
        Assert.Contains("250.00", exported);
        File.WriteAllText(path, exported.Replace("A-7", "A-07"), new UTF8Encoding(true));
        try
        {
            var renumbered = await Importer().PlanCustomersAsync(ImportTable.Read(path));
            var created = Assert.Single(renumbered.Rows);
            Assert.Equal(ImportAction.Create, created.Action);
            Assert.DoesNotContain("opening balance", created.Detail);
            await Importer().ApplyAsync(renumbered);
        }
        finally
        {
            File.Delete(path);
        }

        await using var db = DbFactory.CreateDbContext();
        Assert.Equal(0m, (await db.Customers.SingleAsync(c => c.AccountNumber == "A-07")).Balance);
        Assert.Equal(250m, (await db.Customers.SingleAsync(c => c.Id == owes.Id)).Balance);   // the debt is not counted twice

        // Account 000123 saved by Excel as 123: the same customer when the name agrees, refused when it does not.
        var plan = await Importer().PlanCustomersAsync(ImportTable.FromRows("customers.csv",
        [
            ["Account Number", "Name", "Phone"],
            ["123", "Zed Zero", "555-0111"],
            ["123", "Somebody Else", null],
        ]));
        Assert.Equal([ImportAction.Update, ImportAction.Error], plan.Rows.Select(r => r.Action));
        Assert.Contains("leading zeros", plan.Rows[1].Detail);
        await Importer().ApplyAsync(plan);

        await using var after = DbFactory.CreateDbContext();
        Assert.Equal("555-0111", (await after.Customers.SingleAsync(c => c.Id == zeros.Id)).Phone);
        Assert.False(await after.Customers.AnyAsync(c => c.AccountNumber == "123"));
    }
}

public class UpdateServiceTests : IDisposable
{
    private static readonly byte[] Installer = Encoding.ASCII.GetBytes(new string('x', 5000) + "installer");
    private static readonly string InstallerHash = Convert.ToHexString(SHA256.HashData(Installer)).ToLowerInvariant();

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"shmesh-update-{Guid.NewGuid():N}");
    private readonly FakeBackups _backups = new();
    private readonly FakeLauncher _launcher = new();
    private readonly RegisterState _register = new();
    private readonly SessionService _session = new();
    private readonly List<Uri> _requests = [];
    private byte[] _served = Installer;
    private string _release = Release("v9.1.0", Installer.Length, InstallerHash);

    public UpdateServiceTests() =>
        _session.SignIn(new User { Id = 1, Username = "admin", DisplayName = "Admin", PinHash = "x", Role = UserRole.Administrator });

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private sealed class FakeLauncher : IInstallerLauncher
    {
        public List<(string Path, IReadOnlyList<string> Arguments)> Runs { get; } = [];
        public int ExitCode { get; set; } = 5;

        public Task<int> RunAsync(string installerPath, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default)
        {
            Runs.Add((installerPath, arguments));
            return Task.FromResult(ExitCode);
        }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private static string Release(string tag, long size, string? sha256, string installerUrl = "https://downloads.example/ShmeshPOS-Setup-9.1.0.exe") =>
        JsonSerializer.Serialize(new
        {
            tag_name = tag,
            assets = new object[]
            {
                new { name = "notes.txt", size = 10, browser_download_url = "https://downloads.example/notes.txt", digest = (string?)null },
                new { name = "ShmeshPOS-Setup-9.1.0.exe", size, browser_download_url = installerUrl, digest = sha256 is null ? null : "sha256:" + sha256 },
            },
        });

    private UpdateService Service(Version? installed = null)
    {
        var http = new HttpClient(new FakeHandler(request =>
        {
            _requests.Add(request.RequestUri!);
            return request.RequestUri!.AbsolutePath.EndsWith(".exe")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_served) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_release) };
        }));
        return new UpdateService(http, _backups, _launcher, _register, _session,
            Options.Create(new UpdateOptions { ReleasesUrl = "https://releases.example/latest" }), TimeProvider.System,
            NullLogger<UpdateService>.Instance)
        {
            InstalledVersion = installed ?? new Version(9, 0, 0),
            DownloadFolder = _folder,
        };
    }

    [Fact]
    public async Task A_newer_release_is_offered_and_the_same_or_older_one_is_not()
    {
        var check = await Service().CheckAsync();
        Assert.True(check.IsNewer);
        Assert.Equal(new Version(9, 1, 0), check.Latest!.Version);
        Assert.Equal("ShmeshPOS-Setup-9.1.0.exe", check.Latest.InstallerName);
        Assert.Equal(InstallerHash, check.Latest.Sha256);
        Assert.Equal(new Uri("https://releases.example/latest"), Assert.Single(_requests));

        Assert.False((await Service(new Version(9, 1, 0)).CheckAsync()).IsNewer);
        Assert.False((await Service(new Version(10, 0, 0)).CheckAsync()).IsNewer);

        _release = "{\"tag_name\":\"v9.2.0\",\"assets\":[]}"; // a release without an installer is not an update
        Assert.Null((await Service().CheckAsync()).Latest);
    }

    [Fact]
    public async Task Installers_are_only_taken_over_https_and_by_their_expected_name()
    {
        _release = Release("v9.1.0", Installer.Length, InstallerHash, "http://downloads.example/ShmeshPOS-Setup-9.1.0.exe");
        Assert.Null((await Service().CheckAsync()).Latest);

        _release = "{\"tag_name\":\"v9.1.0\",\"assets\":[{\"name\":\"Other-Setup.exe\",\"size\":5,\"browser_download_url\":\"https://downloads.example/Other-Setup.exe\"}]}";
        Assert.Null((await Service().CheckAsync()).Latest);

        _release = "{\"tag_name\":\"not a version\",\"assets\":[]}";
        Assert.Null((await Service().CheckAsync()).Latest);
    }

    [Fact]
    public async Task The_update_is_downloaded_checked_and_backed_up_before_the_installer_runs()
    {
        var service = Service();
        var update = (await service.CheckAsync()).Latest!;
        var progress = new List<double>();

        var prepared = await service.PrepareAsync(update, new SynchronousProgress(progress.Add));

        Assert.Equal(Installer, File.ReadAllBytes(prepared.InstallerPath));
        Assert.Equal(["the software update"], _backups.Reasons);
        Assert.NotNull(prepared.Backup);
        Assert.Equal(1.0, progress[^1]);
        Assert.Empty(_launcher.Runs); // nothing is installed until the administrator's go-ahead reaches InstallAsync

        var exitCode = await service.InstallAsync(prepared);
        Assert.Equal(5, exitCode);
        var run = Assert.Single(_launcher.Runs);
        Assert.Equal(prepared.InstallerPath, run.Path);
        Assert.Contains("/SILENT", run.Arguments);
        Assert.Contains("/RESTARTPOS=1", run.Arguments);
    }

    [Fact]
    public async Task A_download_that_is_not_the_released_file_is_deleted_and_never_run()
    {
        var service = Service();
        var update = (await service.CheckAsync()).Latest!;

        _served = Installer.Select(b => b == (byte)'x' ? (byte)'y' : b).ToArray(); // same size, different content
        await Assert.ThrowsAsync<PosException>(() => service.PrepareAsync(update));
        _served = Installer[..^10]; // cut short
        await Assert.ThrowsAsync<PosException>(() => service.PrepareAsync(update));
        _served = [.. Installer, 1, 2, 3]; // longer than released
        await Assert.ThrowsAsync<PosException>(() => service.PrepareAsync(update));

        Assert.Empty(Directory.GetFiles(_folder));
        Assert.Empty(_backups.Reasons);
        Assert.Empty(_launcher.Runs);
    }

    [Fact]
    public async Task No_backup_means_no_update()
    {
        var service = Service();
        var update = (await service.CheckAsync()).Latest!;

        _backups.Fail = true;
        await Assert.ThrowsAsync<PosException>(() => service.PrepareAsync(update));

        // A register without the database tools may update only when another computer backed up recently.
        _backups.Fail = false;
        _backups.CanBackupHere = false;
        var ex = await Assert.ThrowsAsync<PosException>(() => service.PrepareAsync(update));
        Assert.Contains("main computer", ex.Message);
        _backups.LastRecordedUtc = DateTime.UtcNow.AddHours(-30);
        await Assert.ThrowsAsync<PosException>(() => service.PrepareAsync(update));

        _backups.LastRecordedUtc = DateTime.UtcNow.AddHours(-2);
        var prepared = await service.PrepareAsync(update);
        Assert.Null(prepared.Backup);
        Assert.True(File.Exists(prepared.InstallerPath));
        Assert.Empty(_launcher.Runs);
    }

    [Fact]
    public async Task Updates_are_refused_during_a_sale_and_for_cashiers()
    {
        var service = Service();
        var update = (await service.CheckAsync()).Latest!;
        var prepared = await service.PrepareAsync(update);

        var saleInProgress = true;
        _register.Track(() => saleInProgress);
        await Assert.ThrowsAsync<PosException>(() => service.PrepareAsync(update));
        await Assert.ThrowsAsync<PosException>(() => service.InstallAsync(prepared));
        saleInProgress = false;

        // Not newer than what is installed: never installed, even if asked.
        await Assert.ThrowsAsync<PosException>(() => Service(new Version(9, 1, 0)).PrepareAsync(update));

        _session.SignIn(new User { Id = 2, Username = "c", DisplayName = "C", PinHash = "x", Role = UserRole.Cashier });
        await Assert.ThrowsAsync<PosException>(() => service.CheckAsync());
        await Assert.ThrowsAsync<PosException>(() => service.PrepareAsync(update));
        await Assert.ThrowsAsync<PosException>(() => service.InstallAsync(prepared));
        Assert.Empty(_launcher.Runs);
    }

    /// <summary>Progress{T} posts to a thread pool; tests need the reports in order, straight away.</summary>
    private sealed class SynchronousProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
