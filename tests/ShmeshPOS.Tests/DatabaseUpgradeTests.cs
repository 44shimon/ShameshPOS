using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShmeshPOS.Data;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Models;
using ShmeshPOS.Services;

namespace ShmeshPOS.Tests;

/// <summary>
/// Starting a new version on a database an older version made: the database is backed up before it is changed,
/// it is left alone when the backup cannot be made, and the data is still there afterwards.
/// </summary>
[Collection(PostgresTestBase.CollectionName)]
public class DatabaseUpgradeTests : PostgresTestBase
{
    /// <summary>The newest migration in version 0.2.0.</summary>
    private const string Version020 = "20261011034519_AddShiftsStockDiscounts";

    /// <summary>Added since then: unlimited setting values and customer address (0.3.0), card transactions (0.4.0).</summary>
    private const int MigrationsSince020 = 3;

    private DatabaseInitializer Initializer(FakeBackups backups, bool backupBeforeMigrate = true) => new(
        DbFactory,
        Options.Create(new DatabaseOptions { AutoMigrate = true, BackupBeforeMigrate = backupBeforeMigrate }),
        Options.Create(new SeedOptions { AdminPin = AdminPin }),
        backups,
        TimeProvider.System,
        NullLogger<DatabaseInitializer>.Instance);

    /// <summary>Adds a customer with a balance, then takes the database back to how version 0.2.0 left it.</summary>
    private async Task<int> DowngradeTo020Async()
    {
        await using var db = DbFactory.CreateDbContext();
        var now = DateTime.UtcNow;
        var customer = new Customer { AccountNumber = "1001", Name = "Dana Levi", Phone = "555-0100", Balance = 12.50m, CreatedAt = now, UpdatedAt = now };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();

        await db.GetService<IMigrator>().MigrateAsync(Version020);
        Assert.Equal(MigrationsSince020, (await db.Database.GetPendingMigrationsAsync()).Count());
        Assert.False(await HasAddressColumnAsync());
        return customer.Id;
    }

    private async Task<bool> HasAddressColumnAsync()
    {
        await using var db = DbFactory.CreateDbContext();
        return await db.Database
            .SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM information_schema.columns WHERE table_name = 'customers' AND column_name = 'address'")
            .SingleAsync() == 1;
    }

    [PostgresFact]
    public async Task A_new_database_is_created_without_a_backup()
    {
        Assert.Empty(StartupBackups.Reasons);
        Assert.True(await HasAddressColumnAsync());
    }

    [PostgresFact]
    public async Task Upgrading_from_0_2_0_backs_up_the_untouched_database_first_and_keeps_its_data()
    {
        int products, users, sampleCustomerId = await DowngradeTo020Async();
        string creditLimit;
        await using (var before = DbFactory.CreateDbContext())
        {
            products = await before.Products.CountAsync();
            users = await before.Users.CountAsync();
            creditLimit = await before.StoreSettings.Where(s => s.Key == SettingsService.DefaultCreditLimitKey).Select(s => s.Value).SingleAsync();
        }

        var backups = new FakeBackups();
        var changedAtBackup = true;
        backups.OnBackup = async () => changedAtBackup = await HasAddressColumnAsync();

        await Initializer(backups).InitializeAsync();

        Assert.Single(backups.Reasons);
        Assert.False(changedAtBackup); // the backup saw the database as version 0.2.0 left it

        await using var db = DbFactory.CreateDbContext();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        var customer = await db.Customers.SingleAsync(c => c.Id == sampleCustomerId);
        Assert.Equal("Dana Levi", customer.Name);
        Assert.Equal("555-0100", customer.Phone);
        Assert.Equal(12.50m, customer.Balance);
        Assert.Null(customer.Address);
        Assert.Equal(products, await db.Products.CountAsync());
        Assert.Equal(users, await db.Users.CountAsync());
        Assert.Equal(creditLimit, await db.StoreSettings.Where(s => s.Key == SettingsService.DefaultCreditLimitKey).Select(s => s.Value).SingleAsync());

        // Starting again changes nothing and needs no backup.
        await Initializer(backups).InitializeAsync();
        Assert.Single(backups.Reasons);
    }

    [PostgresFact]
    public async Task When_the_backup_fails_the_database_is_not_changed()
    {
        var customerId = await DowngradeTo020Async();
        var backups = new FakeBackups { Fail = true };

        var ex = await Assert.ThrowsAsync<PosException>(() => Initializer(backups).InitializeAsync());

        Assert.Contains("Nothing was changed", ex.Message);
        Assert.False(await HasAddressColumnAsync());
        await using var db = DbFactory.CreateDbContext();
        Assert.Equal(MigrationsSince020, (await db.Database.GetPendingMigrationsAsync()).Count());
        Assert.Equal(1, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM customers WHERE id = {customerId}").SingleAsync());

        // Once the backup works again, Retry finishes the upgrade.
        backups.Fail = false;
        await Initializer(backups).InitializeAsync();
        Assert.True(await HasAddressColumnAsync());
    }

    [PostgresFact]
    public async Task A_backup_folder_that_cannot_be_written_is_reported_as_a_failed_backup_not_a_lost_connection()
    {
        await DowngradeTo020Async();
        var backups = new FakeBackups { Error = new UnauthorizedAccessException("Access to the path 'D:\\backups' is denied.") };

        // Anything but a PosException reaches the start-up screen as "Unable to connect to the database".
        var ex = await Assert.ThrowsAsync<PosException>(() => Initializer(backups).InitializeAsync());

        Assert.Contains("the backup that is made first failed", ex.Message);
        Assert.Contains("Nothing was changed", ex.Message);
        Assert.Contains("is denied", ex.Message);
        Assert.False(await HasAddressColumnAsync());
    }

    [PostgresFact]
    public async Task A_register_that_cannot_back_up_leaves_the_upgrade_to_the_main_computer()
    {
        await DowngradeTo020Async();
        var backups = new FakeBackups { CanBackupHere = false };

        var ex = await Assert.ThrowsAsync<PosException>(() => Initializer(backups).InitializeAsync());

        Assert.Contains("main computer", ex.Message);
        Assert.Empty(backups.Reasons);
        Assert.False(await HasAddressColumnAsync());

        // After the main computer upgraded the database, this register starts normally without a backup.
        await Initializer(new FakeBackups()).InitializeAsync();
        await Initializer(backups).InitializeAsync();
        Assert.Empty(backups.Reasons);
    }

    [PostgresFact]
    public async Task The_backup_can_be_turned_off_in_the_settings_file()
    {
        await DowngradeTo020Async();
        var backups = new FakeBackups { CanBackupHere = false };

        await Initializer(backups, backupBeforeMigrate: false).InitializeAsync();

        Assert.Empty(backups.Reasons);
        Assert.True(await HasAddressColumnAsync());
    }
}
