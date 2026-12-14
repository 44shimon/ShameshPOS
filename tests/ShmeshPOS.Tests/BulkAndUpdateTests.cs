using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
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
        Assert.Equal("\"Bagel \"\"Deluxe\"\"\",\"Bakery, fresh\",3.00,8.875,,,049000000443,yes,2", lines[1]);
        Assert.Equal("'=SUM(A1),\"Bakery, fresh\",1.50,0,,,,no,0", lines[2]); // not run as a formula by Excel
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
        Assert.Equal("Account Number,Name,Phone,Address,Email,Credit Limit,Balance,Notes,Active", lines[0]);
        Assert.Equal("1001,Dana Levi,'+1 555 0100,\"12 Main St, Apt 4\",,,-2.50,,yes", lines[1]);
        Assert.Equal("A-7,Sam Cohen,,,,75.00,0.00,,no", lines[2]);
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
