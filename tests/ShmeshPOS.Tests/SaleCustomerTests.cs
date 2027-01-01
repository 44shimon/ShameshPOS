using System.Windows.Input;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Models;
using ShmeshPOS.Services;
using ShmeshPOS.ViewModels;

namespace ShmeshPOS.Tests;

/// <summary>
/// The customer of a finished sale (Reports → Sales → Add Customer): who the sale was made to can be set
/// afterwards, and nothing else about the sale or any account changes.
/// </summary>
[Collection(PostgresTestBase.CollectionName)]
public class SaleCustomerTests : PostgresTestBase
{
    private readonly IOptions<PosOptions> _pos = Options.Create(new PosOptions { TerminalName = "TEST-1" });

    private SaleService Sales() => new(DbFactory, Session, new ReceiptNumberGenerator(), _pos, TimeProvider.System, NullLogger<SaleService>.Instance);
    private CustomerService Customers() => new(DbFactory, Session, _pos, TimeProvider.System, NullLogger<CustomerService>.Instance);
    private RefundService Refunds() => new(DbFactory, Session, _pos, TimeProvider.System, NullLogger<RefundService>.Instance);
    private ReportService Reports() => new(DbFactory, Session, TimeProvider.System);
    private SettingsService Settings() => new(DbFactory, Session, TimeProvider.System, NullLogger<SettingsService>.Instance);

    private async Task<(Product Coke, PaymentMethod Cash, PaymentMethod Account)> FixturesAsync()
    {
        await using var db = DbFactory.CreateDbContext();
        return (await db.Products.SingleAsync(p => p.Name == "Coke"),
            await db.PaymentMethods.SingleAsync(m => m.Code == "CASH"),
            await db.PaymentMethods.SingleAsync(m => m.Code == "ACCOUNT"));
    }

    private static SaleLineInput L(Product p, int qty) => new(p.Id, p.Name, p.Price, p.TaxRate, qty);

    private Task<Customer> NewCustomerAsync(string name, bool active = true) =>
        Customers().SaveCustomerAsync(new CustomerInput(0, null, name, null, null, null, 100m, active));

    private async Task<(int? CustomerId, decimal Total, int Payments)> SaleAsync(long saleId)
    {
        await using var db = DbFactory.CreateDbContext();
        var sale = await db.Sales.Include(s => s.Payments).SingleAsync(s => s.Id == saleId);
        return (sale.CustomerId, sale.Total, sale.Payments.Count);
    }

    private async Task<decimal> BalanceAsync(int customerId)
    {
        await using var db = DbFactory.CreateDbContext();
        return (await db.Customers.SingleAsync(c => c.Id == customerId)).Balance;
    }

    [PostgresFact]
    public async Task A_customer_is_added_to_a_finished_sale_and_no_money_moves()
    {
        var (coke, cash, account) = await FixturesAsync();
        var noa = await NewCustomerAsync("Noa");
        await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 1)], account.Id, null, noa.Id)); // Noa owes 2.00
        var sale = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 3)], cash.Id, 10m));  // paid in cash, nobody's
        var before = await SaleAsync(sale.SaleId);
        Assert.Null(before.CustomerId);

        var change = await Sales().SetCustomerAsync(sale.SaleId, noa.Id);

        Assert.Equal((sale.SaleId, sale.ReceiptNumber, noa.Id, "Noa", (string?)null),
            (change.SaleId, change.ReceiptNumber, change.CustomerId, change.CustomerName, change.PreviousCustomerName));
        // The sale is Noa's now; its amounts and payments are what they were.
        Assert.Equal((noa.Id, before.Total, before.Payments), await SaleAsync(sale.SaleId));
        // Nothing was charged: she owes what she owed, and her history has only the sale she did charge.
        Assert.Equal(2.00m, await BalanceAsync(noa.Id));
        await using (var db = DbFactory.CreateDbContext())
            Assert.Equal(CustomerTransactionType.Charge, (await db.CustomerTransactions.SingleAsync()).Type);

        // The receipt names her (reprinted from Reports), without an account balance: this sale was not charged.
        var receipt = await Reports().GetReceiptAsync(sale.SaleId);
        Assert.Equal(("Noa", noa.AccountNumber, (decimal?)null), (receipt.CustomerName, receipt.CustomerAccount, receipt.CustomerBalanceAfter));
        var printed = string.Join("\n", ReceiptFormatter.Receipt(receipt, await Settings().GetReceiptSettingsAsync()));
        Assert.Contains($"Customer: Noa #{noa.AccountNumber}", printed);
        Assert.DoesNotContain("Account balance", printed);

        // The list of sales shows her, and says which sale's customer can still be changed.
        var list = await Reports().GetSalesAsync(DateTime.Today, DateTime.Today.AddDays(1));
        Assert.Equal([("Noa", false), ("Noa", true)], list.Select(s => (s.Customer!, s.OnAnAccount)));
    }

    [PostgresFact]
    public async Task The_customer_of_a_sale_that_was_not_charged_can_be_changed()
    {
        var (coke, cash, _) = await FixturesAsync();
        var dana = await NewCustomerAsync("Dana");
        var noa = await NewCustomerAsync("Noa");
        var sale = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 1)], cash.Id, 5m, dana.Id)); // Dana, picked by mistake

        var change = await Sales().SetCustomerAsync(sale.SaleId, noa.Id);
        Assert.Equal(("Noa", "Dana"), (change.CustomerName, change.PreviousCustomerName));
        Assert.Equal(noa.Id, (await SaleAsync(sale.SaleId)).CustomerId);

        var again = await Assert.ThrowsAsync<PosException>(() => Sales().SetCustomerAsync(sale.SaleId, noa.Id));
        Assert.Contains("already the customer", again.Message);
        Assert.Equal((0m, 0m), (await BalanceAsync(dana.Id), await BalanceAsync(noa.Id)));
    }

    [PostgresFact]
    public async Task A_sale_charged_to_an_account_keeps_its_customer()
    {
        var (coke, _, account) = await FixturesAsync();
        var noa = await NewCustomerAsync("Noa");
        var dana = await NewCustomerAsync("Dana");
        var sale = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 2)], account.Id, null, noa.Id)); // Noa owes 4.00

        var refused = await Assert.ThrowsAsync<PosException>(() => Sales().SetCustomerAsync(sale.SaleId, dana.Id));

        Assert.Contains("Noa's account", refused.Message);
        Assert.Contains("cannot be changed", refused.Message);
        Assert.Equal(noa.Id, (await SaleAsync(sale.SaleId)).CustomerId);
        Assert.Equal((4.00m, 0m), (await BalanceAsync(noa.Id), await BalanceAsync(dana.Id)));
    }

    [PostgresFact]
    public async Task A_sale_refunded_to_an_account_keeps_its_customer()
    {
        var (coke, cash, account) = await FixturesAsync();
        var noa = await NewCustomerAsync("Noa");
        var dana = await NewCustomerAsync("Dana");
        var sale = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 2)], cash.Id, 10m)); // cash, nobody's

        // Once the sale has a customer, a return can be credited to that account, as for a customer added at the register.
        await Sales().SetCustomerAsync(sale.SaleId, noa.Id);
        var found = await Refunds().FindSaleAsync(sale.ReceiptNumber);
        await Refunds().RefundAsync(new RefundRequest(found.SaleId, [new(found.Lines[0].SaleItemId, 1)], account.Id, null, CustomerId: found.CustomerId));
        Assert.Equal(-2.00m, await BalanceAsync(noa.Id));

        // From then on her account's history points at this sale, so the sale stays hers.
        var refused = await Assert.ThrowsAsync<PosException>(() => Sales().SetCustomerAsync(sale.SaleId, dana.Id));
        Assert.Contains("cannot be changed", refused.Message);
        Assert.Equal(noa.Id, (await SaleAsync(sale.SaleId)).CustomerId);
        Assert.True((await Reports().GetSalesAsync(DateTime.Today, DateTime.Today.AddDays(1))).Single().OnAnAccount);
    }

    [PostgresFact]
    public async Task Closed_accounts_unknown_sales_and_cashiers_are_refused_and_nothing_changes()
    {
        var (coke, cash, _) = await FixturesAsync();
        var noa = await NewCustomerAsync("Noa");
        var closed = await NewCustomerAsync("Closed Account", active: false);
        var sale = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 1)], cash.Id, 5m));

        Assert.Contains("account is closed", (await Assert.ThrowsAsync<PosException>(() => Sales().SetCustomerAsync(sale.SaleId, closed.Id))).Message);
        Assert.Contains("no longer exists", (await Assert.ThrowsAsync<PosException>(() => Sales().SetCustomerAsync(sale.SaleId, 987_654))).Message);
        Assert.Contains("could not be found", (await Assert.ThrowsAsync<PosException>(() => Sales().SetCustomerAsync(987_654, noa.Id))).Message);

        // A cashier sells and attaches customers at the register, but does not change finished sales.
        var admin = Session.CurrentUser!;
        Session.SignIn(new User { Id = admin.Id, Username = "c", DisplayName = "C", PinHash = "x", Role = UserRole.Cashier });
        Assert.Contains("not allowed", (await Assert.ThrowsAsync<PosException>(() => Sales().SetCustomerAsync(sale.SaleId, noa.Id))).Message);
        Session.SignOut();
        await Assert.ThrowsAsync<PosException>(() => Sales().SetCustomerAsync(sale.SaleId, noa.Id));

        Assert.Null((await SaleAsync(sale.SaleId)).CustomerId);
    }

    // ---- The Reports screen ------------------------------------------------------------------------

    private ReportsViewModel Screen()
    {
        var reports = Reports();
        return new ReportsViewModel(reports,
            new ReceiptService(reports, Refunds(), Settings(), new AdminScreenTests.NoPrinter(), Session, _pos, TimeProvider.System, NullLogger<ReceiptService>.Instance),
            new ShiftService(DbFactory, Session, _pos, TimeProvider.System, NullLogger<ShiftService>.Instance),
            Session, Sales(), Customers(), _pos, NullLogger<ReportsViewModel>.Instance);
    }

    [PostgresFact]
    public async Task Reports_adds_a_customer_to_the_selected_sale_through_the_customer_search()
    {
        var (coke, cash, account) = await FixturesAsync();
        var noa = await NewCustomerAsync("Noa");
        await NewCustomerAsync("Dana");
        var charged = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 1)], account.Id, null, noa.Id));
        var sale = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 3)], cash.Id, 10m));

        var screen = Screen();
        var left = 0;
        screen.Closed += (_, _) => left++;
        await screen.InitializeAsync();
        screen.ShowTabCommand.Execute("Sales");

        // The newest sale is selected: paid in cash, nobody's.
        Assert.Equal(sale.ReceiptNumber, screen.SelectedSale!.Sale.ReceiptNumber);
        Assert.True(screen.CanSetCustomer);
        Assert.Equal("Add Customer", screen.CustomerButtonText);
        Assert.Null(screen.CustomerNote);
        Assert.DoesNotContain(screen.ReceiptLines, l => l.Contains("Customer:"));

        // The search opens over Reports. It only chooses: no account payment is taken from here.
        await screen.ChooseCustomerCommand.ExecuteAsync(null);
        var search = screen.CustomerPicker!;
        Assert.False(search.CanTakePayment);
        Assert.Equal("Choose", search.ChooseText);
        Assert.Equal(["Dana", "Noa"], search.Results.Select(r => r.Account.Name).Order());
        search.StartPaymentCommand.Execute(search.Results[0]);
        Assert.False(search.IsPaymentMode);

        // Esc closes the search, not Reports.
        Assert.True(screen.HandleKey(Key.Escape, true));
        Assert.Null(screen.CustomerPicker);
        Assert.Equal(0, left);
        Assert.Null((await SaleAsync(sale.SaleId)).CustomerId);

        // Opened again, and Noa chosen.
        await screen.ChooseCustomerCommand.ExecuteAsync(null);
        search = screen.CustomerPicker!;
        search.ChooseCommand.Execute(search.Results.Single(r => r.Account.Name == "Noa"));
        await AdminScreenTests.WaitForAsync(() => screen.StatusMessage is not null || screen.ErrorMessage is not null);

        Assert.Null(screen.ErrorMessage);
        Assert.Equal($"Receipt {sale.ReceiptNumber}: Noa added as the customer.", screen.StatusMessage);
        Assert.Null(screen.CustomerPicker);
        Assert.Equal(noa.Id, (await SaleAsync(sale.SaleId)).CustomerId);
        // The row and the receipt beside it show her at once, and the button now offers a change.
        Assert.Equal((sale.ReceiptNumber, "Noa"), (screen.SelectedSale!.Sale.ReceiptNumber, screen.SelectedSale.Sale.Customer));
        Assert.True(screen.SelectedSale.IsSelected);
        Assert.Contains(screen.ReceiptLines, l => l.Contains($"Customer: Noa #{noa.AccountNumber}"));
        Assert.Equal("Change Customer", screen.CustomerButtonText);
        Assert.True(screen.CanSetCustomer);
        Assert.False(screen.IsBusy);

        // The sale that was charged to her account: its customer stays, and the screen says why.
        await screen.SelectSaleCommand.ExecuteAsync(screen.Sales.Single(r => r.Sale.ReceiptNumber == charged.ReceiptNumber));
        Assert.False(screen.CanSetCustomer);
        Assert.Contains("Noa's account", screen.CustomerNote);
        await screen.ChooseCustomerCommand.ExecuteAsync(null);
        Assert.Null(screen.CustomerPicker);

        Assert.Equal(2.00m, await BalanceAsync(noa.Id)); // only what she charged herself
    }

    [PostgresFact]
    public async Task Reports_says_why_when_the_customer_cannot_be_changed()
    {
        var (coke, cash, account) = await FixturesAsync();
        var noa = await NewCustomerAsync("Noa");
        var dana = await NewCustomerAsync("Dana");
        var sale = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 2)], cash.Id, 10m, noa.Id));

        var screen = Screen();
        await screen.InitializeAsync();
        Assert.Equal("Change Customer", screen.CustomerButtonText);
        await screen.ChooseCustomerCommand.ExecuteAsync(null);

        // Meanwhile, on another register, one item is returned and credited to Noa's account.
        var found = await Refunds().FindSaleAsync(sale.ReceiptNumber);
        await Refunds().RefundAsync(new RefundRequest(found.SaleId, [new(found.Lines[0].SaleItemId, 1)], account.Id, null, CustomerId: found.CustomerId));

        var search = screen.CustomerPicker!;
        search.ChooseCommand.Execute(search.Results.Single(r => r.Account.Name == "Dana"));
        await AdminScreenTests.WaitForAsync(() => screen.StatusMessage is not null || screen.ErrorMessage is not null);

        Assert.Contains("cannot be changed", screen.ErrorMessage);
        Assert.Null(screen.StatusMessage);
        Assert.Equal("Noa", screen.SelectedSale!.Sale.Customer);
        Assert.Equal(noa.Id, (await SaleAsync(sale.SaleId)).CustomerId);
        Assert.Equal(0m, await BalanceAsync(dana.Id));
        Assert.False(screen.IsBusy);
    }

    [PostgresFact]
    public async Task A_refund_to_an_account_goes_to_the_customer_the_cashier_was_shown_or_nowhere()
    {
        var (coke, cash, account) = await FixturesAsync();
        var noa = await NewCustomerAsync("Noa");
        var dana = await NewCustomerAsync("Dana");
        var sale = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 2)], cash.Id, 10m, noa.Id));

        // Returns looks the receipt up and shows Noa. Before the refund is confirmed, Reports moves the sale to Dana.
        var shown = await Refunds().FindSaleAsync(sale.ReceiptNumber);
        Assert.Equal(noa.Id, shown.CustomerId);
        await Sales().SetCustomerAsync(sale.SaleId, dana.Id);

        var refused = await Assert.ThrowsAsync<PosException>(() => Refunds().RefundAsync(
            new RefundRequest(shown.SaleId, [new(shown.Lines[0].SaleItemId, 1)], account.Id, null, CustomerId: shown.CustomerId)));
        Assert.Contains("was changed after it was looked up", refused.Message);
        Assert.Contains(sale.ReceiptNumber, refused.Message);
        // A request that names nobody is not a way around it.
        await Assert.ThrowsAsync<PosException>(() => Refunds().RefundAsync(
            new RefundRequest(shown.SaleId, [new(shown.Lines[0].SaleItemId, 1)], account.Id, null)));

        Assert.Equal(0m, await BalanceAsync(noa.Id));
        Assert.Equal(0m, await BalanceAsync(dana.Id));
        await using (var db = DbFactory.CreateDbContext())
        {
            Assert.Equal(0, await db.Refunds.CountAsync());
            Assert.Equal(0, await db.CustomerTransactions.CountAsync());
        }

        // Looked up again, the receipt shows Dana, and the refund is hers.
        var again = await Refunds().FindSaleAsync(sale.ReceiptNumber);
        Assert.Equal("Dana", again.CustomerName);
        var refund = await Refunds().RefundAsync(
            new RefundRequest(again.SaleId, [new(again.Lines[0].SaleItemId, 1)], account.Id, null, CustomerId: again.CustomerId));
        Assert.Equal("Dana", refund.CustomerName);
        Assert.Equal(-2.00m, await BalanceAsync(dana.Id));
        Assert.Equal(0m, await BalanceAsync(noa.Id));
    }

    [PostgresFact]
    public async Task A_cash_refund_does_not_depend_on_who_the_customer_is()
    {
        var (coke, cash, _) = await FixturesAsync();
        var noa = await NewCustomerAsync("Noa");
        var dana = await NewCustomerAsync("Dana");
        var sale = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 2)], cash.Id, 10m, noa.Id));

        var shown = await Refunds().FindSaleAsync(sale.ReceiptNumber);
        await Sales().SetCustomerAsync(sale.SaleId, dana.Id);

        // No account is touched, so the customer having changed since the look-up does not matter.
        var refund = await Refunds().RefundAsync(
            new RefundRequest(shown.SaleId, [new(shown.Lines[0].SaleItemId, 1)], cash.Id, null, CustomerId: shown.CustomerId));
        Assert.Equal(2.00m, refund.Total);
        Assert.Equal(0m, await BalanceAsync(noa.Id));
        Assert.Equal(0m, await BalanceAsync(dana.Id));
    }

    [PostgresFact]
    public async Task The_returns_screen_refunds_to_the_account_it_showed_and_says_so_when_the_customer_was_changed()
    {
        var (coke, cash, _) = await FixturesAsync();
        var noa = await NewCustomerAsync("Noa");
        var dana = await NewCustomerAsync("Dana");
        var sale = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 2)], cash.Id, 10m, noa.Id));

        var screen = new ReturnsViewModel(Refunds(), new PaymentService(DbFactory), NullLogger.Instance) { ReceiptText = sale.ReceiptNumber };
        CompletedRefund? done = null;
        screen.Completed += (_, refund) => done = refund;

        async Task OneCokeToTheAccountAsync()
        {
            await screen.FindCommand.ExecuteAsync(null);
            screen.SelectMethodCommand.Execute(screen.Methods.Single(m => m.Method.Kind == PaymentKind.Account));
            screen.Lines[0].Quantity = 1;
        }

        await OneCokeToTheAccountAsync();
        Assert.Equal("Noa", screen.Sale!.CustomerName);

        // The cashier is looking at "customer Noa" when Reports, on another register, moves the sale to Dana.
        await Sales().SetCustomerAsync(sale.SaleId, dana.Id);
        await screen.CompleteCommand.ExecuteAsync(null);

        Assert.Null(done);
        Assert.Contains("look the receipt up again", screen.ErrorMessage);
        Assert.False(screen.IsBusy);
        Assert.Equal(0m, await BalanceAsync(noa.Id));
        Assert.Equal(0m, await BalanceAsync(dana.Id));

        // Back, and the same receipt again: now the screen shows Dana and the refund goes to her.
        screen.BackCommand.Execute(null);
        await OneCokeToTheAccountAsync();
        Assert.Equal("Dana", screen.Sale!.CustomerName);
        await screen.CompleteCommand.ExecuteAsync(null);

        Assert.Equal("Dana", done!.CustomerName);
        Assert.Equal(-2.00m, await BalanceAsync(dana.Id));
        Assert.Equal(0m, await BalanceAsync(noa.Id));
    }

    [PostgresFact]
    public async Task The_sales_list_marks_only_the_sales_that_are_on_an_account()
    {
        var (coke, cash, account) = await FixturesAsync();
        var noa = await NewCustomerAsync("Noa");
        var dana = await NewCustomerAsync("Dana");

        var nobodys = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 1)], cash.Id, 10m));
        var named = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 1)], cash.Id, 10m, noa.Id));
        var charged = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 1)], account.Id, null, noa.Id));
        var credited = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 2)], cash.Id, 10m, dana.Id));
        var cashBack = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 2)], cash.Id, 10m, dana.Id));

        async Task ReturnOneAsync(string receipt, PaymentMethod method)
        {
            var found = await Refunds().FindSaleAsync(receipt);
            await Refunds().RefundAsync(new RefundRequest(found.SaleId, [new(found.Lines[0].SaleItemId, 1)], method.Id, null, CustomerId: found.CustomerId));
        }
        await ReturnOneAsync(credited.ReceiptNumber, account);
        await ReturnOneAsync(cashBack.ReceiptNumber, cash);

        var list = (await Reports().GetSalesAsync(DateTime.Today, DateTime.Today.AddDays(1))).ToDictionary(s => s.ReceiptNumber, s => s.OnAnAccount);

        Assert.Equal(5, list.Count);
        Assert.False(list[nobodys.ReceiptNumber]);
        Assert.False(list[named.ReceiptNumber]);
        Assert.True(list[charged.ReceiptNumber]);   // charged to Noa's account
        Assert.True(list[credited.ReceiptNumber]);  // a return of it was credited to Dana's account
        Assert.False(list[cashBack.ReceiptNumber]); // returned for cash: no account knows of it

        // The service goes by the same rule as the list.
        foreach (var (sale, locked) in new[] { (named, false), (charged, true), (credited, true), (cashBack, false) })
        {
            var other = sale == named || sale == charged ? dana : noa;
            if (locked)
                await Assert.ThrowsAsync<PosException>(() => Sales().SetCustomerAsync(sale.SaleId, other.Id));
            else
                await Sales().SetCustomerAsync(sale.SaleId, other.Id);
        }
    }
}
