using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Services;
using ShmeshPOS.Services.Import;
using ShmeshPOS.ViewModels;
using ShmeshPOS.ViewModels.Admin;
using ShmeshPOS.Views.Admin;

namespace ShmeshPOS.Tests;

/// <summary>
/// Drives the Administration screens the way an administrator does (tick rows → change them together → export,
/// check for updates) against a real database, then loads the real XAML with those view models and fails on any
/// binding that points at a property that does not exist. Set SHMESHPOS_SCREENSHOTS to a folder to keep pictures.
/// </summary>
[Collection(PostgresTestBase.CollectionName)]
public class AdminScreenTests : PostgresTestBase
{
    private sealed class FakeDialogs : IDialogService
    {
        public List<string> Confirmations { get; } = [];
        public Task ShowMessageAsync(string title, string message, string okText = "OK") => Task.CompletedTask;
        public Task<bool> ShowMessageWithActionAsync(string title, string message, string okText, string actionText) => Task.FromResult(false);
        public Task<string?> PromptAsync(string title, string message, string confirmText, string cancelText = "Cancel", int maxLength = 60) =>
            Task.FromResult<string?>(null);

        public Task<bool> ConfirmAsync(string title, string message, string confirmText = "Yes", string cancelText = "No")
        {
            Confirmations.Add($"{title}\n{message}");
            return Task.FromResult(true);
        }
    }

    private sealed class FakeFiles : IFileDialogService
    {
        public string? SavePath { get; set; }
        public string? PickImportFile(string title) => null;
        public string? PickImageFile(string title) => null;
        public string? PickSaveFile(string title, string suggestedName, string filter) => SavePath;
    }

    private sealed class FakeApp : IApplicationControl
    {
        public List<bool> AllowCloseCalls { get; } = [];
        public void ExitApplication() { }
        public void AllowClose(bool allow) => AllowCloseCalls.Add(allow);
    }

    private sealed class FakeUpdates : IUpdateService
    {
        public List<string> Calls { get; } = [];
        public Version InstalledVersion => new(0, 3, 0);
        public UpdateInfo Latest { get; } = new(new Version(0, 4, 0), "ShmeshPOS-Setup-0.4.0.exe", new Uri("https://downloads.example/setup.exe"), 92_000_000, null);

        public Task<UpdateCheck> CheckAsync(CancellationToken cancellationToken = default)
        {
            Calls.Add("check");
            return Task.FromResult(new UpdateCheck(InstalledVersion, Latest));
        }

        public Task<PreparedUpdate> PrepareAsync(UpdateInfo update, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            Calls.Add("prepare");
            return Task.FromResult(new PreparedUpdate(update, @"C:\temp\setup.exe", null));
        }

        public Task<int> InstallAsync(PreparedUpdate prepared, CancellationToken cancellationToken = default)
        {
            Calls.Add("install");
            return Task.FromResult(1223); // as if the Windows permission question was cancelled
        }
    }

    internal sealed class NoPrinter : IReceiptPrinter
    {
        public IReadOnlyList<string> InstalledPrinters() => ["EPSON TM-T20III Receipt"];
        public void Print(IReadOnlyList<string> lines, string? printerName, string jobName, byte[]? logo = null) { }
        public void OpenDrawer(string printerName) { }
    }

    internal static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition(), "The screen did not finish updating in time.");
    }

    [PostgresFact]
    public async Task Administrator_ticks_rows_changes_them_together_exports_and_checks_for_updates()
    {
        var options = Options.Create(new PosOptions { TerminalName = "TEST-1" });
        var dialogs = new FakeDialogs();
        var files = new FakeFiles();
        var backups = new FakeBackups();
        var catalog = new CatalogAdminService(DbFactory, Session, TimeProvider.System, NullLogger<CatalogAdminService>.Instance);
        var stock = new StockService(DbFactory, Session, options, TimeProvider.System, NullLogger<StockService>.Instance);
        var importer = new ImportService(DbFactory, Session, options, TimeProvider.System, NullLogger<ImportService>.Instance);
        var bulk = new BulkUpdateService(DbFactory, backups, Session, TimeProvider.System, NullLogger<BulkUpdateService>.Instance);
        var settings = new SettingsService(DbFactory, Session, TimeProvider.System, NullLogger<SettingsService>.Instance);
        var customerService = new CustomerService(DbFactory, Session, options, TimeProvider.System, NullLogger<CustomerService>.Instance);

        // ---- Products: tick two rows, raise their prices 10% ----
        var products = new ProductsAdminViewModel(catalog, stock, Session, importer, bulk, files, dialogs, NullLogger<ProductsAdminViewModel>.Instance);
        await products.LoadAsync();
        Assert.True(products.Rows.Count >= 3);
        var first = products.Rows[0].Item;
        var second = products.Rows[1].Item;
        var third = products.Rows[2].Item;

        Assert.False(products.HasChecked);
        products.Rows[0].IsChecked = true;
        products.Rows[1].IsChecked = true;
        Assert.Equal(2, products.CheckedCount);

        // Ticks are remembered while the list is filtered.
        products.FilterText = "no product is called this";
        Assert.Empty(products.Rows);
        Assert.Equal(2, products.CheckedCount);
        products.FilterText = "";
        Assert.Equal(2, products.Rows.Count(r => r.IsChecked));

        await products.OpenBulkCommand.ExecuteAsync(null);
        var productBulk = Assert.IsType<ProductBulkEditViewModel>(products.Bulk);
        Assert.Equal("Change 2 products", productBulk.Title);

        // Nothing ticked in the overlay: a clear message, and nothing is asked or saved.
        await productBulk.ApplyCommand.ExecuteAsync(null);
        Assert.NotNull(productBulk.ErrorMessage);
        Assert.Empty(dialogs.Confirmations);

        productBulk.ChangePrice = true;
        productBulk.PriceMode = 1;
        productBulk.PriceText = "10";
        await productBulk.ApplyCommand.ExecuteAsync(null);
        await WaitForAsync(() => products.Bulk is null && products.StatusMessage is not null);

        Assert.Contains("Price: up 10%", Assert.Single(dialogs.Confirmations));
        Assert.Contains("backed up first", dialogs.Confirmations[0]);
        Assert.Equal(["the bulk product update"], backups.Reasons);
        Assert.StartsWith("Changed 2 of 2.", products.StatusMessage);
        Assert.False(products.HasChecked);
        await using (var db = DbFactory.CreateDbContext())
        {
            Assert.Equal(decimal.Round(first.Price * 1.10m, 2, MidpointRounding.AwayFromZero), (await db.Products.SingleAsync(p => p.Id == first.Id)).Price);
            Assert.Equal(decimal.Round(second.Price * 1.10m, 2, MidpointRounding.AwayFromZero), (await db.Products.SingleAsync(p => p.Id == second.Id)).Price);
            Assert.Equal(third.Price, (await db.Products.SingleAsync(p => p.Id == third.Id)).Price);
        }

        // ---- Export what the list shows ----
        var folder = Path.Combine(Path.GetTempPath(), $"shmesh-screens-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            files.SavePath = Path.Combine(folder, "products.csv");
            products.FilterText = first.Name;
            var shown = products.Rows.Count;
            products.ExportCommand.Execute(null);
            Assert.Equal(shown + 1, File.ReadAllLines(files.SavePath).Length); // heading + the rows shown
            Assert.StartsWith($"Exported {shown} to", products.StatusMessage);
            products.FilterText = "";
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        // ---- Customers: tick all shown, close them ----
        await customerService.SaveCustomerAsync(new CustomerInput(0, null, "Dana Levi", "555-0100", null, null, null, true, "12 Main Street"));
        await customerService.SaveCustomerAsync(new CustomerInput(0, null, "Sam Cohen", null, null, null, 75m, true));
        var customers = new CustomersAdminViewModel(customerService, settings, importer, bulk, files, dialogs, NullLogger<CustomersAdminViewModel>.Instance);
        await customers.LoadAsync();
        customers.CheckAllShownCommand.Execute(null);
        Assert.Equal(2, customers.CheckedCount);
        await customers.OpenBulkCommand.ExecuteAsync(null);
        var customerBulk = Assert.IsType<CustomerBulkEditViewModel>(customers.Bulk);
        customerBulk.ChangeLimit = true;
        customerBulk.LimitMode = 1;
        customerBulk.LimitText = "120";
        await customerBulk.ApplyCommand.ExecuteAsync(null);
        await WaitForAsync(() => customers.Bulk is null && customers.StatusMessage is not null);
        await using (var db = DbFactory.CreateDbContext())
            Assert.All(await db.Customers.ToListAsync(), c => Assert.Equal(120m, c.CreditLimit));
        Assert.Equal(2, backups.Reasons.Count);

        // ---- Settings: check for updates, then update (the fake installer "is cancelled") ----
        var app = new FakeApp();
        var updates = new FakeUpdates();

        // The card terminal section, with one charge that paid for nothing waiting for the administrator.
        var cardClock = new ShiftedClock();
        var cardKeys = new MemoryCardKeyStore();
        var cardOptions = Options.Create(new CardOptions());
        var cardBridge = new FakeCardBridge();
        var cards = new CardTerminalService(DbFactory, Session, settings, cardKeys, cardBridge, options, cardOptions, cardClock,
            NullLogger<CardTerminalService>.Instance);
        await settings.SaveCardTerminalSettingsAsync("TEST-1", new CardTerminalSettings(true, "Verifone_P400.4", CardConnection.Com, "COM9"));
        await cards.ChargeAsync(4.00m);
        // ... and one whose take-back got no answer: the administrator has to say whether the money went back.
        var lostCharge = await cards.ChargeAsync(3.00m);
        cardBridge.Respond = call => call.Op == "voidrefund"
            ? new CardBridgeResponse("E", "The connection was lost after the request was sent.", OutcomeUnknown: true)
            : cardBridge.Approve(call);
        await Assert.ThrowsAsync<CardOutcomeUnknownException>(() => cards.ReverseAsync(lostCharge.CardTransactionId));
        cardBridge.Respond = null;
        cardClock.Ahead = TimeSpan.FromMinutes(10);

        var settingsVm = new SettingsAdminViewModel(settings, new NoPrinter(), backups, dialogs, files, updates, app, options,
            NullLogger<SettingsAdminViewModel>.Instance, cards, cardKeys, cardOptions);
        await settingsVm.InitializeAsync();
        Assert.True(settingsVm.HasCardTerminal);
        Assert.Equal((true, "Verifone_P400.4", SettingsAdminViewModel.ConnectionCom, "COM9"),
            (settingsVm.CardEnabled, settingsVm.CardDevice, settingsVm.CardConnection, settingsVm.CardComPort));
        Assert.True(settingsVm.ShowCardCom);
        Assert.DoesNotContain("Simulator", settingsVm.CardDevices); // only offered when the register's settings file allows it
        Assert.Contains("ending in …cdef", settingsVm.CardKeyStatus);
        // Newest first: the take-back with no answer, the charge it belongs to (no Take Back until that is settled),
        // and the charge that simply paid for nothing.
        Assert.Equal([(3.00m, false, true), (3.00m, false, false), (4.00m, true, false)],
            settingsVm.CardAttention.Select(i => (i.Amount, i.CanReverse, i.CanSettle)));
        Assert.False(settingsVm.IsDirty);

        // A mistake in the card section stops Save before anything is written; a new key is saved and leaves the screen.
        settingsVm.CardConnection = SettingsAdminViewModel.ConnectionNetwork;
        settingsVm.CardKeyText = "newkey0123456789abcdefghijklmnop";
        Assert.True(settingsVm.IsDirty);
        await settingsVm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("IP address", settingsVm.ErrorMessage);
        Assert.Equal("test-key-0123456789abcdef", cardKeys.Load());

        settingsVm.CardIpAddress = "192.168.1.50";
        await settingsVm.SaveCommand.ExecuteAsync(null);
        Assert.Null(settingsVm.ErrorMessage);
        Assert.Equal("newkey0123456789abcdefghijklmnop", cardKeys.Load());
        Assert.Equal("", settingsVm.CardKeyText);
        Assert.Contains("ending in …mnop", settingsVm.CardKeyStatus);
        Assert.Equal(new CardTerminalSettings(true, "Verifone_P400.4", CardConnection.Network, IpAddress: "192.168.1.50"),
            await settings.GetCardTerminalSettingsAsync("TEST-1"));
        Assert.False(settingsVm.IsDirty);

        await settingsVm.TestCardTerminalCommand.ExecuteAsync(null);
        Assert.StartsWith("Card terminal:", settingsVm.StatusMessage);

        // Switching this register to Cardknox's payment screen: nothing about a terminal is asked for or kept.
        Assert.Equal(SettingsAdminViewModel.EntryTerminal, settingsVm.CardEntry);
        Assert.True(settingsVm.ShowCardTerminalFields);
        Assert.Equal("Test Terminal", settingsVm.CardTestLabel);
        settingsVm.CardEntry = SettingsAdminViewModel.EntryScreen;
        Assert.True(settingsVm.IsDirty);
        Assert.True(settingsVm.IsCardScreen);
        Assert.False(settingsVm.ShowCardTerminalFields);
        Assert.False(settingsVm.ShowCardNetwork);
        Assert.Equal("Test Key", settingsVm.CardTestLabel);
        await settingsVm.SaveCommand.ExecuteAsync(null);
        Assert.Null(settingsVm.ErrorMessage);
        Assert.Equal(new CardTerminalSettings(true, CardTerminalSettings.ScreenDevice), await settings.GetCardTerminalSettingsAsync("TEST-1"));
        Assert.True(await cards.UsesPaymentScreenAsync());
        await settingsVm.TestCardTerminalCommand.ExecuteAsync(null);
        Assert.True(cardBridge.Calls[^1] is { Op: "test", Terminal.IsScreen: true });
        Assert.StartsWith("Card terminal:", settingsVm.StatusMessage);

        // As the screen looks with that choice saved (rendered below), from a fresh load.
        var screenSettingsVm = new SettingsAdminViewModel(settings, new NoPrinter(), backups, dialogs, files, updates, app, options,
            NullLogger<SettingsAdminViewModel>.Instance, cards, cardKeys, cardOptions);
        await screenSettingsVm.InitializeAsync();
        Assert.Equal((true, SettingsAdminViewModel.EntryScreen, ""), (screenSettingsVm.CardEnabled, screenSettingsVm.CardEntry, screenSettingsVm.CardDevice));
        Assert.DoesNotContain(CardTerminalSettings.ScreenDevice, screenSettingsVm.CardDevices); // it is not a terminal model
        Assert.False(screenSettingsVm.IsDirty);

        // ... and back to the terminal, which the rest of this test uses.
        settingsVm.CardEntry = SettingsAdminViewModel.EntryTerminal;
        Assert.Equal("Verifone_P400.4", settingsVm.CardDevice);
        await settingsVm.SaveCommand.ExecuteAsync(null);
        Assert.Null(settingsVm.ErrorMessage);
        Assert.Equal(new CardTerminalSettings(true, "Verifone_P400.4", CardConnection.Network, IpAddress: "192.168.1.50"),
            await settings.GetCardTerminalSettingsAsync("TEST-1"));
        Assert.False(await cards.UsesPaymentScreenAsync());

        // ---- The cashier's screens that use the card terminal ----
        var paymentService = new PaymentService(DbFactory);
        var methods = await paymentService.GetPaymentMethodsAsync();
        var cardMethod = methods.Single(m => m.Code == "CREDIT");
        Models.Product sold;
        await using (var db = DbFactory.CreateDbContext())
            sold = await db.Products.OrderBy(p => p.Id).FirstAsync(p => p.IsActive);
        var soldLine = new SaleLineInput(sold.Id, sold.Name, sold.Price, sold.TaxRate, 2);
        var soldTotal = SaleCalculator.Calculate([soldLine], null).Total;

        var paymentVm = new PaymentViewModel([soldLine], soldTotal, methods, null, new FakeSales(), dialogs, NullLogger.Instance, null, new FakeCardTerminal());
        paymentVm.SelectMethodCommand.Execute(paymentVm.Methods.Single(m => m.Method.Id == cardMethod.Id));
        paymentVm.AmountText = "1.00";
        await paymentVm.CompleteCommand.ExecuteAsync(null);
        Assert.Single(paymentVm.Parts);

        // The same screen on a register that uses Cardknox's payment screen: before CHARGE, and while that screen is open.
        var paymentOnScreenVm = new PaymentViewModel([soldLine], soldTotal, methods, null, new FakeSales(), dialogs, NullLogger.Instance, null,
            new FakeCardTerminal(), cardOnScreen: true);
        paymentOnScreenVm.SelectMethodCommand.Execute(paymentOnScreenVm.Methods.Single(m => m.Method.Id == cardMethod.Id));
        var neverAnswers = new TaskCompletionSource<CardCharge>();
        var paymentWaitingVm = new PaymentViewModel([soldLine], soldTotal, methods, null, new FakeSales(), dialogs, NullLogger.Instance, null,
            new FakeCardTerminal { OnCharge = (_, _) => neverAnswers.Task }, cardOnScreen: true);
        paymentWaitingVm.SelectMethodCommand.Execute(paymentWaitingVm.Methods.Single(m => m.Method.Id == cardMethod.Id));
        _ = paymentWaitingVm.CompleteCommand.ExecuteAsync(null);
        Assert.True(paymentWaitingVm.IsWaitingForCard);

        var lookupVm = new CustomerLookupViewModel(customerService, paymentService, NullLogger.Instance, new FakeCardTerminal());
        await lookupVm.InitializeAsync();
        lookupVm.StartPaymentCommand.Execute(lookupVm.Results[0]);
        lookupVm.SelectPaymentMethodCommand.Execute(lookupVm.PaymentMethods.Single(m => m.Method.Id == cardMethod.Id));
        Assert.Equal("CHARGE CARD", lookupVm.ConfirmPaymentText);

        var saleService = new SaleService(DbFactory, Session, new ReceiptNumberGenerator(), options, TimeProvider.System, NullLogger<SaleService>.Instance);
        var refundService = new RefundService(DbFactory, Session, options, TimeProvider.System, NullLogger<RefundService>.Instance, cards);
        var cardCharge = await cards.ChargeAsync(soldTotal);
        var cardSale = await saleService.CompleteSaleAsync(new CompleteSaleRequest([soldLine],
            [new PaymentInput(cardMethod.Id, null, null, cardCharge.CardTransactionId)]));
        var returnsVm = new ReturnsViewModel(refundService, paymentService, NullLogger.Instance) { ReceiptText = cardSale.ReceiptNumber };
        await returnsVm.FindCommand.ExecuteAsync(null);
        returnsVm.SelectMethodCommand.Execute(returnsVm.Methods.Single(m => m.Method.Id == cardMethod.Id));
        returnsVm.ReturnAllCommand.Execute(null);
        Assert.Contains("goes back to Visa ••1111", returnsVm.CardNote);

        // Reports, Sales tab: a sale without a customer offers Add Customer; and the customer search open over it.
        ReportsViewModel Reports()
        {
            var reportService = new ReportService(DbFactory, Session, TimeProvider.System);
            return new ReportsViewModel(reportService,
                new ReceiptService(reportService, refundService, settings, new NoPrinter(), Session, options, TimeProvider.System, NullLogger<ReceiptService>.Instance),
                new ShiftService(DbFactory, Session, options, TimeProvider.System, NullLogger<ShiftService>.Instance),
                Session, saleService, customerService, options, NullLogger<ReportsViewModel>.Instance);
        }
        var reportsVm = Reports();
        await reportsVm.InitializeAsync();
        reportsVm.ShowTabCommand.Execute("Sales");
        await reportsVm.SelectSaleCommand.ExecuteAsync(reportsVm.Sales.Single(r => r.Sale.ReceiptNumber == cardSale.ReceiptNumber));
        Assert.True(reportsVm.CanSetCustomer);
        Assert.Equal("Add Customer", reportsVm.CustomerButtonText);
        var reportsPickingVm = Reports();
        await reportsPickingVm.InitializeAsync();
        reportsPickingVm.ShowTabCommand.Execute("Sales");
        await reportsPickingVm.ChooseCustomerCommand.ExecuteAsync(null);
        Assert.NotEmpty(reportsPickingVm.CustomerPicker!.Results);
        Assert.False(settingsVm.CanUpdateNow);
        await settingsVm.CheckForUpdatesCommand.ExecuteAsync(null);
        Assert.Equal("Version 0.4.0 is available (88 MB).", settingsVm.UpdateStatus);
        Assert.True(settingsVm.CanUpdateNow);
        Assert.Equal("Update to 0.4.0 Now", settingsVm.UpdateNowLabel);

        await settingsVm.UpdateNowCommand.ExecuteAsync(null);
        Assert.Equal(["check", "prepare", "install"], updates.Calls);
        Assert.Equal([true, false], app.AllowCloseCalls); // the kiosk guard is lifted for setup and put back when setup did not take over
        Assert.Contains("was not installed", settingsVm.ErrorMessage);
        Assert.Contains("backed up first", dialogs.Confirmations[^1]);

        // ---- The real XAML with these view models ----
        customers.Rows[0].IsChecked = true;
        products.Rows[0].IsChecked = true;
        var freshProductBulk = new ProductBulkEditViewModel([first, second], await catalog.GetCategoriesAsync(), bulk, dialogs, NullLogger.Instance)
        {
            ChangeCategory = true, ChangePrice = true, PriceMode = 1, PriceText = "5", ChangeTax = true, TaxPercentText = "8.875", ChangeStatus = true,
        };
        var freshCustomerBulk = new CustomerBulkEditViewModel([.. customers.Rows.Select(r => r.Item.Customer)], 50m, bulk, dialogs, NullLogger.Instance)
        {
            ChangeLimit = true, LimitMode = 1, LimitText = "75.00", ChangeStatus = true,
        };

        // Send Feedback (F3 menu): the form as it opens; filled in, with earlier feedback still waiting and a
        // problem shown; and while it is being sent. And the menu with ten items and with eleven.
        var feedbackEmptyVm = new FeedbackViewModel(new FakeFeedback(), NullLogger.Instance);
        var feedbackFilledVm = new FeedbackViewModel(
            new FakeFeedback
            {
                WaitingCount = 2,
                Failure = new PosException("Feedback from this register is not getting through: 100 are still waiting to be sent.\n" +
                                           "Check the internet connection and try again later."),
            }, NullLogger.Instance)
        {
            Kind = FeedbackKind.Idea,
            Message = "A button that prints the last receipt again would save us a lot of time.\n\nToday we look the sale up under Returns to do that.",
            Phone = "718-555-0100",
            Email = "leah@example.com",
        };
        await feedbackFilledVm.SendCommand.ExecuteAsync(null);
        Assert.NotNull(feedbackFilledVm.ErrorMessage);
        // The most the side of the form ever says at once: earlier feedback waiting, the longest list of what is
        // still needed (a phone number no telephone has, a half-typed e-mail address), and a problem from before.
        var feedbackEverythingVm = new FeedbackViewModel(
            new FakeFeedback
            {
                WaitingCount = 2,
                Failure = new PosException("Feedback from this register is not getting through: 100 are still waiting to be sent.\n" +
                                           "Check the internet connection and try again later."),
            }, NullLogger.Instance)
        {
            Message = "x", Phone = "718-555-0100", Email = "leah@example.com",
        };
        await feedbackEverythingVm.SendCommand.ExecuteAsync(null);
        feedbackEverythingVm.Message = "";
        feedbackEverythingVm.Phone = "1212121212";
        feedbackEverythingVm.Email = "leah@example";
        Assert.NotNull(feedbackEverythingVm.ErrorMessage);
        Assert.Equal("Still needed: your message; a real phone number (outside the US, start with + and the country code); " +
                     "an e-mail address like name@example.com.", feedbackEverythingVm.MissingText);
        var feedbackSendingVm = new FeedbackViewModel(new FakeFeedback { Gate = new TaskCompletionSource() }, NullLogger.Instance)
        {
            Message = "On its way.", Phone = "718-555-0100", Email = "leah@example.com",
        };
        _ = feedbackSendingVm.SendCommand.ExecuteAsync(null);
        Assert.True(feedbackSendingVm.IsBusy);

        static MenuViewModel MenuWith(int count)
        {
            (string Shortcut, string Label)[] all =
            [
                ("1", "New Sale"), ("2", "Hold Sale"), ("3", "Retrieve Sale"), ("4", "Open Shift"), ("5", "Open Drawer"), ("6", "Returns"),
                ("7", "Reports"), ("8", "Administration"), ("9", "Logout"), ("0", "Exit Shmesh POS"), ("F", "Send Feedback"),
            ];
            var menu = new MenuViewModel();
            menu.Open([.. all.Take(count).Select(item => new MenuItemViewModel(item.Shortcut, item.Label, () => Task.CompletedTask))]);
            return menu;
        }
        // Register the store: the screen as the store's server first shows it, filled in, and with a problem.
        // Then Settings with the store's details, where an administrator changes them later.
        var registerEmptyVm = new RegistrationViewModel(new FakeStoreRegistration(), new CountingApp(), NullLogger.Instance);
        var registerFilledVm = new RegistrationViewModel(new FakeStoreRegistration { SuggestedDetails = StoreInfo.Empty with { Name = "Corner Canteen" } }, new CountingApp(), NullLogger.Instance)
        {
            Address = "12 Main Street\r\nBrooklyn, NY 11211", Phone = "718-555-0100", Email = "office@example.com", Contact = "Leah K",
        };
        var registerProblemVm = new RegistrationViewModel(
            new FakeStoreRegistration { SaveFailure = new InvalidOperationException("the database is not answering") }, new CountingApp(), NullLogger.Instance)
        {
            Name = "Corner Canteen", Address = "12 Main Street\r\nBrooklyn, NY 11211", Phone = "718-555-0100", Email = "office@example.com", Contact = "Leah K",
        };
        await registerProblemVm.RegisterCommand.ExecuteAsync(null);
        Assert.NotNull(registerProblemVm.ErrorMessage);

        var storeWeb = new FakeWeb(_ => FakeWeb.Answer("""{"ok":true,"registered":true,"known":false}"""));
        var storePos = Options.Create(new PosOptions { TerminalName = "TEST-1" });
        var registration = new StoreRegistrationService(new System.Net.Http.HttpClient(storeWeb), DbFactory, Session, new FixedMachine(), storePos,
            Options.Create(new RegistrationOptions { Url = SampleStore.Address }), TimeProvider.System, NullLogger<StoreRegistrationService>.Instance, databaseIsHere: true);
        var storeSettingsVm = new SettingsAdminViewModel(settings, new NoPrinter(), backups, dialogs, files, updates, app, options,
            NullLogger<SettingsAdminViewModel>.Instance, cards, cardKeys, cardOptions, registration);
        await storeSettingsVm.InitializeAsync();
        Assert.False(settingsVm.HasStoreDetails); // a build without registration shows no such section
        Assert.True(storeSettingsVm.HasStoreDetails);
        Assert.Equal(FixedMachine.DefaultId, storeSettingsVm.MachineId);
        Assert.Equal("This store is not registered yet.", storeSettingsVm.RegistrationText);
        Assert.False(storeSettingsVm.IsDirty);

        // A store that has not registered can still save its other settings.
        await storeSettingsVm.SaveCommand.ExecuteAsync(null);
        Assert.Null(storeSettingsVm.ErrorMessage);
        Assert.Null(registration.Current);

        // Half-filled details are not saved, and neither is anything else on the screen.
        storeSettingsVm.StoreName = "Corner Canteen";
        Assert.True(storeSettingsVm.IsDirty);
        await storeSettingsVm.SaveCommand.ExecuteAsync(null);
        Assert.StartsWith("Store details — still needed: the store's address;", storeSettingsVm.ErrorMessage);
        Assert.Null(registration.Current);

        storeSettingsVm.StoreAddress = "12 Main Street\r\nBrooklyn, NY 11211";
        storeSettingsVm.StorePhone = "718-555-0100";
        storeSettingsVm.StoreEmail = "office@example.com";
        storeSettingsVm.StoreContact = "Leah K";
        await storeSettingsVm.SaveCommand.ExecuteAsync(null);
        Assert.Null(storeSettingsVm.ErrorMessage);
        Assert.Equal("Settings saved.", storeSettingsVm.StatusMessage);
        Assert.False(storeSettingsVm.IsDirty);
        Assert.Equal(SampleStore.Details, registration.Current);
        Assert.Equal("Corner Canteen", storePos.Value.StoreName);
        // This is the store's server, so the change is sent without holding the screen up.
        for (var wait = 0; wait < 100 && !storeSettingsVm.RegistrationText.StartsWith("Registered with Shmesh POS."); wait++) await Task.Delay(50);
        Assert.StartsWith("Registered with Shmesh POS. Last confirmed ", storeSettingsVm.RegistrationText);
        Assert.Single(storeWeb.Requests);

        // Saving again without a change sends nothing.
        await storeSettingsVm.SaveCommand.ExecuteAsync(null);
        await Task.Delay(200);
        Assert.Single(storeWeb.Requests);

        // The heights are read on the thread that draws the screens, each while the next screen is being made.
        static double CardHeight(System.Windows.Controls.UserControl view) =>
            ((FrameworkElement)((System.Windows.Controls.Panel)view.Content).Children[0]).ActualHeight;
        Views.MenuView? menuTen = null, menuEleven = null;
        Views.FeedbackView? feedbackFilled = null, feedbackEverything = null;
        Views.RegistrationView? registerEmpty = null, registerProblem = null;
        double menuTenHeight = 0, menuElevenHeight = 0, feedbackHeight = 0, feedbackEverythingHeight = 0, registerHeight = 0, registerProblemHeight = 0;

        var bindingErrors = RenderScreens(
            ("menu-ten", () => menuTen = new Views.MenuView { DataContext = MenuWith(10) }),
            ("menu-eleven", () =>
            {
                menuTenHeight = CardHeight(menuTen!);
                return menuEleven = new Views.MenuView { DataContext = MenuWith(11) };
            }),
            ("feedback", () =>
            {
                menuElevenHeight = CardHeight(menuEleven!);
                return new Views.FeedbackView { DataContext = feedbackEmptyVm };
            }),
            ("feedback-filled", () => feedbackFilled = new Views.FeedbackView { DataContext = feedbackFilledVm }),
            ("feedback-everything", () =>
            {
                feedbackHeight = CardHeight(feedbackFilled!);
                return feedbackEverything = new Views.FeedbackView { DataContext = feedbackEverythingVm };
            }),
            ("feedback-sending", () =>
            {
                feedbackEverythingHeight = CardHeight(feedbackEverything!);
                return new Views.FeedbackView { DataContext = feedbackSendingVm };
            }),
            ("registration", () => registerEmpty = new Views.RegistrationView { DataContext = registerEmptyVm }),
            ("registration-filled", () =>
            {
                registerHeight = CardHeight(registerEmpty!);
                return new Views.RegistrationView { DataContext = registerFilledVm };
            }),
            ("registration-problem", () => registerProblem = new Views.RegistrationView { DataContext = registerProblemVm }),
            ("settings-store", () =>
            {
                registerProblemHeight = CardHeight(registerProblem!);
                return new SettingsAdminView { DataContext = storeSettingsVm };
            }),
            ("products", () => new ProductsAdminView { DataContext = products }),
            ("products-bulk", () => new BulkEditView { DataContext = freshProductBulk }),
            ("customers", () => new CustomersAdminView { DataContext = customers }),
            ("customers-bulk", () => new BulkEditView { DataContext = freshCustomerBulk }),
            ("settings", () => new SettingsAdminView { DataContext = settingsVm }),
            ("settings-card-screen", () => new SettingsAdminView { DataContext = screenSettingsVm }),
            ("payment-card", () => new Views.PaymentView { DataContext = paymentVm }),
            ("payment-card-screen", () => new Views.PaymentView { DataContext = paymentOnScreenVm }),
            ("payment-card-screen-waiting", () => new Views.PaymentView { DataContext = paymentWaitingVm }),
            ("account-payment-card", () => new Views.CustomerLookupView { DataContext = lookupVm }),
            ("returns-card", () => new Views.ReturnsView { DataContext = returnsVm }),
            ("reports-sales", () => new Views.ReportsView { DataContext = reportsVm }),
            ("reports-choose-customer", () => new Views.ReportsView { DataContext = reportsPickingVm }));
        Assert.True(bindingErrors.Count == 0, string.Join("\n", bindingErrors));

        // The smallest window the POS allows is 700 high, which leaves about 660 for a screen. The menu with its
        // eleventh item (Send Feedback, for an administrator) is no taller than it always was with ten, and the
        // feedback form fits even when it shows everything it can show.
        Assert.InRange(menuTenHeight, 600, 680);
        Assert.InRange(menuElevenHeight, 600, menuTenHeight);
        Assert.InRange(feedbackHeight, 300, 650);
        Assert.InRange(feedbackEverythingHeight, 300, 650);
        // The registration screen too, with nothing filled in (the longest "still needed") and with a problem shown.
        Assert.InRange(registerHeight, 300, 650);
        Assert.InRange(registerProblemHeight, 300, 650);

        // From the Settings screen: a line that has to be settled cannot just be marked as checked; the
        // administrator says that the money went back, which closes that charge too.
        await settingsVm.MarkCardCheckedCommand.ExecuteAsync(settingsVm.CardAttention[0]);
        await settingsVm.MarkCardCheckedCommand.ExecuteAsync(settingsVm.CardAttention[1]); // nor the charge that waits for it
        Assert.Equal(3, settingsVm.CardAttention.Count);
        await settingsVm.CardWentBackCommand.ExecuteAsync(settingsVm.CardAttention[0]);
        Assert.Null(settingsVm.ErrorMessage);
        Assert.Contains("The Money Went Back", dialogs.Confirmations[^1]);
        Assert.Equal(4.00m, Assert.Single(settingsVm.CardAttention).Amount);

        // Taking back the charge that paid for nothing.
        await settingsVm.ReverseCardCommand.ExecuteAsync(settingsVm.CardAttention[0]);
        Assert.Null(settingsVm.ErrorMessage);
        Assert.Empty(settingsVm.CardAttention);
    }

    private sealed class BindingErrorListener(List<string> errors) : TraceListener
    {
        public override void Write(string? message) { }

        public override void WriteLine(string? message)
        {
            if (!string.IsNullOrWhiteSpace(message)) errors.Add(message);
        }
    }

    /// <summary>Runs what the screen queued for the dispatcher (bindings, deferred layout), for at most a few seconds.</summary>
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        var dispatcher = Dispatcher.CurrentDispatcher;
        dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => frame.Continue = false);
        var timer = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Send, (_, _) => frame.Continue = false, dispatcher);
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    /// <summary>Builds each screen on one STA thread with the application's styles, lays it out, and collects binding errors.</summary>
    private static List<string> RenderScreens(params (string Name, Func<FrameworkElement> Create)[] screens)
    {
        var errors = new List<string>();
        Exception? failure = null;
        var screenshots = Environment.GetEnvironmentVariable("SHMESHPOS_SCREENSHOTS");
        // A taller picture shows the lower part of a long screen (the settings page scrolls on a real register).
        var height = int.TryParse(Environment.GetEnvironmentVariable("SHMESHPOS_SCREENSHOT_HEIGHT"), out var tall) && tall is >= 768 and <= 6000 ? tall : 768;
        var thread = new Thread(() =>
        {
            try
            {
                PresentationTraceSources.Refresh();
                PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
                PresentationTraceSources.DataBindingSource.Listeners.Add(new BindingErrorListener(errors));

                // Application's constructor queues the real start-up (host, database, main window). These tests only
                // want the styles, so that queued start-up is cancelled before the dispatcher ever runs it.
                var dispatcher = Dispatcher.CurrentDispatcher;
                var queuedByConstructor = new List<DispatcherOperation>();
                DispatcherHookEventHandler capture = (_, e) => queuedByConstructor.Add(e.Operation);
                dispatcher.Hooks.OperationPosted += capture;
                var app = new App();
                dispatcher.Hooks.OperationPosted -= capture;
                Assert.NotEmpty(queuedByConstructor);
                Assert.All(queuedByConstructor, operation => Assert.True(operation.Abort()));
                app.InitializeComponent(); // styles, converters and view templates from App.xaml

                foreach (var (name, create) in screens)
                {
                    var view = create();
                    var host = new System.Windows.Controls.Border
                    {
                        Background = (Brush)app.FindResource("AppBackgroundBrush"),
                        Padding = new Thickness(20),
                        Child = view,
                        Width = 1366,
                        Height = height,
                    };
                    host.Measure(new Size(1366, height));
                    host.Arrange(new Rect(0, 0, 1366, height));
                    host.UpdateLayout();
                    // Let bindings that wait for the dispatcher (and the layout they cause) finish.
                    Pump();
                    host.UpdateLayout();

                    if (string.IsNullOrWhiteSpace(screenshots)) continue;
                    Directory.CreateDirectory(screenshots);
                    var bitmap = new RenderTargetBitmap(1366, height, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(host);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = File.Create(Path.Combine(screenshots, name + ".png"));
                    encoder.Save(file);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("A screen could not be loaded: " + failure, failure);
        return errors;
    }
}
