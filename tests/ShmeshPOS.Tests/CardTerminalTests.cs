using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Windows.Input;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Models;
using ShmeshPOS.Services;
using ShmeshPOS.ViewModels;

namespace ShmeshPOS.Tests;

// ---- Stand-ins shared by the card tests --------------------------------------------------------

/// <summary>Answers like the card helper program would, and remembers what it was asked.</summary>
internal sealed class FakeCardBridge : ICardBridge
{
    private long _nextRefNum = 5000000001;

    public List<CardBridgeCall> Calls { get; } = [];

    /// <summary>Replace to decline, fail or throw. Null means "approve".</summary>
    public Func<CardBridgeCall, CardBridgeResponse>? Respond { get; set; }

    /// <summary>As <see cref="Respond"/>, for a test that does something else while the request is "at the gateway".</summary>
    public Func<CardBridgeCall, Task<CardBridgeResponse>>? RespondAsync { get; set; }

    public CardBridgeResponse Approve(CardBridgeCall call) => new(
        "A", RefNum: (_nextRefNum++).ToString(CultureInfo.InvariantCulture), AuthCode: "OK1234",
        AuthAmount: call.Amount?.ToString("0.00", CultureInfo.InvariantCulture),
        MaskedCard: call.Op == "sale" ? "4xxxxxxxxxxx1111" : null, CardType: call.Op == "sale" ? "Visa" : null,
        EntryMethod: call.Op == "sale" ? "Contactless" : null, Batch: "7");

    public Task<CardBridgeResponse> RunAsync(CardBridgeCall call, IProgress<string>? status = null, CancellationToken cancelOnTerminal = default)
    {
        Calls.Add(call);
        status?.Report("Present card");
        return RespondAsync?.Invoke(call) ?? Task.FromResult(Respond?.Invoke(call) ?? Approve(call));
    }
}

internal sealed class MemoryCardKeyStore(string? key = "test-key-0123456789abcdef") : ICardKeyStore
{
    private string? _key = key;
    public bool HasKey => _key is not null;
    public string? Hint => _key?[^4..];
    public string? Load() => _key;
    public void Save(string key) => _key = DpapiCardKeyStore.Validate(key);
    public void Clear() => _key = null;
}

/// <summary>The real clock, moved forward on demand.</summary>
internal sealed class ShiftedClock : TimeProvider
{
    public TimeSpan Ahead { get; set; }
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Ahead;
}

internal sealed class ScriptedDialogs : IDialogService
{
    public List<string> Confirmations { get; } = [];

    /// <summary>Everything shown, question or message: "title\nmessage".</summary>
    public List<string> Shown { get; } = [];

    /// <summary>Answer for a confirmation, by title. Unlisted titles are confirmed.</summary>
    public Dictionary<string, bool> Answers { get; } = [];

    public Task ShowMessageAsync(string title, string message, string okText = "OK")
    {
        Shown.Add($"{title}\n{message}");
        return Task.CompletedTask;
    }
    public Task<bool> ShowMessageWithActionAsync(string title, string message, string okText, string actionText) => Task.FromResult(false);
    public Task<string?> PromptAsync(string title, string message, string confirmText, string cancelText = "Cancel", int maxLength = 60) =>
        Task.FromResult<string?>(null);

    public Task<bool> ConfirmAsync(string title, string message, string confirmText = "Yes", string cancelText = "No")
    {
        Confirmations.Add(title);
        Shown.Add($"{title}\n{message}");
        return Task.FromResult(Answers.GetValueOrDefault(title, true));
    }
}

/// <summary>A card terminal for the screens: approves, declines or waits, as each test sets it up.</summary>
internal sealed class FakeCardTerminal : ICardTerminalService
{
    private long _nextId = 100;

    public List<decimal> Charged { get; } = [];
    public List<long> Reversed { get; } = [];
    public Func<decimal, CancellationToken, Task<CardCharge>>? OnCharge { get; set; }
    public Exception? ReverseFailure { get; set; }

    /// <summary>What the service reports about how the card is read (a terminal unless a test says otherwise).</summary>
    public bool OnScreen { get; set; }

    public Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<bool> UsesPaymentScreenAsync(CancellationToken cancellationToken = default) => Task.FromResult(OnScreen);
    public Task<bool> RefundsByHandAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    public Task SettleAsync(long cardTransactionId, bool wentThrough, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<CardCharge> ChargeAsync(decimal amount, IProgress<string>? status = null, CancellationToken cancelOnTerminal = default)
    {
        Charged.Add(amount);
        return OnCharge?.Invoke(amount, cancelOnTerminal)
            ?? Task.FromResult(new CardCharge(_nextId++, amount, "Visa ••1111", "OK1234", "5000000001"));
    }

    public Task ReverseAsync(long cardTransactionId, CancellationToken cancellationToken = default)
    {
        if (ReverseFailure is not null) throw ReverseFailure;
        Reversed.Add(cardTransactionId);
        return Task.CompletedTask;
    }

    public Task<decimal> GetRefundableAsync(long cardTransactionId, CancellationToken cancellationToken = default) => Task.FromResult(0m);
    public Task<CardCharge> RefundAsync(long originalCardTransactionId, decimal amount, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
    public Task<IReadOnlyList<CardAttentionItem>> GetNeedingAttentionAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CardAttentionItem>>([]);
    public Task MarkReviewedAsync(long cardTransactionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<string> TestAsync(CardTerminalSettings settings, string? newKey, CancellationToken cancellationToken = default) => Task.FromResult("ok");
}

internal sealed class FakeSales : ISaleService
{
    public List<CompleteSaleRequest> Requests { get; } = [];
    public bool Fail { get; set; }

    public Task<CompletedSale> CompleteSaleAsync(CompleteSaleRequest request, CancellationToken cancellationToken = default)
    {
        if (Fail) throw new PosException("Unable to complete the sale.\nPlease try again.");
        Requests.Add(request);
        return Task.FromResult(new CompletedSale(1, "R-1", 5.50m, "Credit Card", null));
    }

    public List<(long SaleId, int CustomerId)> CustomersSet { get; } = [];
    public PosException? SetCustomerFailure { get; set; }

    public Task<SaleCustomerChange> SetCustomerAsync(long saleId, int customerId, CancellationToken cancellationToken = default)
    {
        if (SetCustomerFailure is not null) throw SetCustomerFailure;
        CustomersSet.Add((saleId, customerId));
        return Task.FromResult(new SaleCustomerChange(saleId, "R-" + saleId, customerId, "Customer " + customerId, null));
    }
}

// ---- Settings, key and receipt (no database, no terminal) ----------------------------------------

public class CardSettingsTests
{
    [Fact]
    public void Terminal_settings_are_checked_before_they_are_used()
    {
        Assert.Null(CardTerminalSettings.Off.Problem(false));
        Assert.Contains("model", new CardTerminalSettings(true).Problem(false));
        Assert.Null(new CardTerminalSettings(true, " Verifone_P400.4 ").Problem(false));
        Assert.Contains("letters", new CardTerminalSettings(true, "Verifone P400; rm").Problem(false));

        Assert.Contains("COM port", new CardTerminalSettings(true, "Verifone_P400.4", CardConnection.Com, "9").Problem(false));
        Assert.Null(new CardTerminalSettings(true, "Verifone_P400.4", CardConnection.Com, "com9").Problem(false));
        Assert.Contains("baud", new CardTerminalSettings(true, "Verifone_P400.4", CardConnection.Com, "COM9", "fast").Problem(false));
        Assert.Contains("IP address", new CardTerminalSettings(true, "Verifone_P400.4", CardConnection.Network).Problem(false));
        Assert.Contains("port", new CardTerminalSettings(true, "Verifone_P400.4", CardConnection.Network, IpAddress: "192.168.1.50", Port: "99999").Problem(false));
        Assert.Null(new CardTerminalSettings(true, "Verifone_P400.4", CardConnection.Network, IpAddress: "192.168.1.50").Problem(false));

        // The simulator charges nothing, so it must be allowed on purpose.
        Assert.Contains("testing only", new CardTerminalSettings(true, "Simulator").Problem(allowSimulator: false));
        Assert.Null(new CardTerminalSettings(true, "simulator").Problem(allowSimulator: true));
    }

    [Fact]
    public void Cardknoxs_payment_screen_needs_no_terminal_model_or_connection()
    {
        var screen = new CardTerminalSettings(true, CardTerminalSettings.ScreenDevice);
        Assert.True(screen.IsScreen);
        Assert.False(screen.IsSimulator);
        Assert.Null(screen.Problem(allowSimulator: false));
        Assert.Null(new CardTerminalSettings(true, "paymentscreen", CardConnection.Network).Problem(false)); // no IP address to ask for
        Assert.False(new CardTerminalSettings(true, "Verifone_P400.4").IsScreen);

        // The connection and the troubleshooting window belong to a terminal: nothing of them is kept.
        var tidy = new CardTerminalSettings(true, " paymentscreen ", CardConnection.Com, "COM9", "9600", "10.0.0.1", "9001", ShowVendorWindow: true).Normalized();
        Assert.Equal(screen, tidy);

        // Typing a card takes longer than a tap, but the screen always closes before the POS gives up on the
        // helper program: an idle screen must end as "not charged", never as an unknown outcome.
        var terminal = new CardTerminalSettings(true, "Verifone_P400.4");
        Assert.Equal(120, CardBridgeProcess.TimeoutSeconds(terminal, new CardOptions()));
        Assert.Equal(240, CardBridgeProcess.TimeoutSeconds(screen, new CardOptions()));
        Assert.Equal(400, CardBridgeProcess.TimeoutSeconds(screen, new CardOptions { TerminalTimeoutSeconds = 400, BridgeTimeoutSeconds = 600 }));
        Assert.Equal(90, CardBridgeProcess.TimeoutSeconds(screen, new CardOptions { BridgeTimeoutSeconds = 120 }));
    }

    [Fact]
    public void Connection_details_that_do_not_apply_are_dropped()
    {
        var tidy = new CardTerminalSettings(true, " Verifone_P400.4 ", CardConnection.Com, " com9 ", " 115200 ", "10.0.0.1", "9001").Normalized();
        Assert.Equal(new CardTerminalSettings(true, "Verifone_P400.4", CardConnection.Com, "COM9", "115200"), tidy);
        Assert.Equal(new CardTerminalSettings(true, "Verifone_P400.4"),
            new CardTerminalSettings(true, "Verifone_P400.4", CardConnection.Auto, "COM9", "115200", "10.0.0.1", "9001").Normalized());
    }

    [Fact]
    public void The_key_is_kept_encrypted_and_is_useless_when_the_file_is_damaged()
    {
        var folder = Path.Combine(Path.GetTempPath(), "shmeshpos-card-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DpapiCardKeyStore(folder);
            Assert.False(store.HasKey);
            Assert.Null(store.Load());
            Assert.Null(store.Hint);

            const string key = "exampledev0123456789abcdefghijklmnopqrstuv";
            store.Save($"  {key}\r\n");
            Assert.True(store.HasKey);
            Assert.Equal(key, new DpapiCardKeyStore(folder).Load());
            Assert.Equal("stuv", store.Hint);
            Assert.DoesNotContain(key, File.ReadAllText(Path.Combine(folder, DpapiCardKeyStore.FileName)));

            Assert.Throws<PosException>(() => store.Save("too short"));
            Assert.Throws<PosException>(() => store.Save("a key with spaces in the middle of it"));
            Assert.Equal(key, store.Load()); // a rejected key does not replace the saved one

            // Encrypted for this Windows account only: not something any account on the computer can open.
            var blob = Convert.FromBase64String(File.ReadAllText(Path.Combine(folder, DpapiCardKeyStore.FileName)));
            var forAnyAccount = ProtectedData.Protect([1, 2, 3], null, DataProtectionScope.LocalMachine);
            Assert.NotEqual(0, BitConverter.ToInt32(forAnyAccount, 40) & 0x4); // where Windows marks "any account on this computer"
            Assert.Equal(0, BitConverter.ToInt32(blob, 40) & 0x4);

            File.WriteAllText(Path.Combine(folder, DpapiCardKeyStore.FileName), "not a protected key");
            Assert.Null(store.Load());

            store.Clear();
            Assert.False(store.HasKey);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Receipt_shows_the_card_under_the_payment()
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        var card = new CardTransaction
        {
            Kind = CardTransactionKind.Sale, Status = CardTransactionStatus.Approved, Amount = 5.50m, ApprovedAmount = 5.50m, Invoice = "i",
            TerminalName = "T", CardType = "Visa", MaskedCard = "4xxxxxxxxxxx1111", EntryMethod = "Contactless", AuthCode = "OK1234", RefNum = "5000000001",
        };
        Assert.Equal("Visa ••1111", card.CardLabel);

        var data = new ReceiptData("R-1", DateTime.Now, "Test", "T", null, null, null, [new ReceiptLine("Coke", 2, 2.00m, 4.00m)], 4.00m, 0m, 4.00m,
            [new ReceiptPayment("Credit Card", 4.00m, null, null, ReceiptPayment.CardLines(card))]);
        var text = string.Join("\n", ReceiptFormatter.Receipt(data, new ReceiptSettings([], [])));

        Assert.Matches(@"Credit Card\s+\$4\.00", text);
        Assert.Contains("Visa ****1111  Contactless", text);
        Assert.Contains("Approval OK1234", text);
        Assert.Contains("Ref 5000000001", text);
        Assert.DoesNotContain("TEST", text);

        // A refund's answer names no card: the slip shows the card of the charge that was refunded.
        var refund = new CardTransaction
        {
            Kind = CardTransactionKind.Refund, Status = CardTransactionStatus.Approved, Amount = 2m, ApprovedAmount = 2m, Invoice = "j",
            TerminalName = "T", RefNum = "5000000002", IsSimulated = true,
        };
        Assert.Equal(["Visa ****1111", "Ref 5000000002", "TEST - NO CARD WAS CHARGED"], ReceiptPayment.CardLines(refund, card));
        Assert.Null(ReceiptPayment.CardLines(null));
    }
}

// ---- The application's own wiring -----------------------------------------------------------------

public class CardWiringTests
{
    /// <summary>Builds the services exactly as the POS does at start-up (nothing connects to the database or a terminal).</summary>
    [Fact]
    public void The_application_can_create_the_card_services_and_everything_that_uses_them()
    {
        const string variable = "SHMESHPOS_ConnectionStrings__ShmeshPos";
        var before = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, "Host=localhost;Database=not_used;Username=not_used");
        try
        {
            using var host = App.BuildHost([]);
            var services = host.Services;

            Assert.IsType<DpapiCardKeyStore>(services.GetRequiredService<ICardKeyStore>());
            var bridge = Assert.IsType<CardBridgeProcess>(services.GetRequiredService<ICardBridge>());
            Assert.EndsWith(Path.Combine("CardBridge", "ShmeshPOS.CardBridge.exe"), bridge.BridgePath);
            Assert.IsType<CardTerminalService>(services.GetRequiredService<ICardTerminalService>());
            Assert.IsType<RefundService>(services.GetRequiredService<IRefundService>());
            Assert.IsType<SettingsService>(services.GetRequiredService<ISettingsService>());
            Assert.True(services.GetRequiredService<ViewModels.Admin.SettingsAdminViewModel>().HasCardTerminal);
            Assert.False(services.GetRequiredService<IOptions<CardOptions>>().Value.AllowSimulator);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, before);
        }
    }
}

// ---- The real helper program, with its built-in simulator ----------------------------------------

/// <summary>
/// Starts the real ShmeshPOS.CardBridge.exe (32-bit .NET Framework) the way the POS does. Only the simulator
/// inside it is used: no key, no terminal, no network.
/// </summary>
public class CardBridgeProcessTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "shmeshpos-bridge-" + Guid.NewGuid().ToString("N"));
    private static readonly CardTerminalSettings Simulator = new(true, CardTerminalSettings.SimulatorDevice);

    public void Dispose()
    {
        if (Directory.Exists(_work)) Directory.Delete(_work, recursive: true);
    }

    internal static string BridgeExe()
    {
        // tests\ShmeshPOS.Tests\bin\<configuration>\net9.0-windows\ → the helper is built next to the POS.
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var configuration = output.Parent!.Name;
        var root = output;
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ShmeshPOS.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var exe = Path.Combine(root.FullName, "src", "ShmeshPOS.CardBridge", "bin", configuration, "net48", "ShmeshPOS.CardBridge.exe");
        Assert.True(File.Exists(exe), $"The card helper was not built: {exe}");
        return exe;
    }

    private CardBridgeProcess Bridge(string? path = null, int timeoutSeconds = 60) => new(
        Options.Create(new CardOptions { BridgePath = path ?? BridgeExe(), BridgeTimeoutSeconds = timeoutSeconds }),
        NullLogger<CardBridgeProcess>.Instance, _work);

    [Fact]
    public async Task Sale_is_approved_with_status_messages_on_the_way()
    {
        var seen = new List<string>();
        var answer = await Bridge().RunAsync(new CardBridgeCall("sale", Simulator, null, 12.50m, "INV1"), new SyncProgress(seen.Add));

        Assert.True(answer.IsApproved);
        Assert.Equal("12.50", answer.AuthAmount);
        Assert.Equal(("Visa", "4xxxxxxxxxxx1111", "Simulated"), (answer.CardType, answer.MaskedCard, answer.EntryMethod));
        Assert.True(long.Parse(answer.RefNum!) > 0);
        Assert.StartsWith("SIM", answer.AuthCode);
        Assert.Contains(seen, s => s.Contains("present card", StringComparison.OrdinalIgnoreCase));
        Assert.True(Directory.Exists(_work)); // the helper runs in the folder it may write in
    }

    [Fact]
    public async Task Declines_and_errors_come_back_as_answers()
    {
        var declined = await Bridge().RunAsync(new CardBridgeCall("sale", Simulator, null, 3.01m, "INV2"));
        Assert.True(declined.IsDeclined);
        Assert.Equal("Declined (simulated)", declined.Error);

        var failed = await Bridge().RunAsync(new CardBridgeCall("sale", Simulator, null, 3.02m, "INV3"));
        Assert.Equal("E", failed.Result);
        Assert.False(failed.IsApproved);

        var refund = await Bridge().RunAsync(new CardBridgeCall("voidrefund", Simulator, null, 3.00m, "INV4", "9000000001"));
        Assert.True(refund.IsApproved);
    }

    [Fact]
    public async Task Cardknoxs_payment_screen_is_not_opened_and_nothing_is_sent_without_a_key()
    {
        var screen = new CardTerminalSettings(true, CardTerminalSettings.ScreenDevice);
        var answer = await Bridge().RunAsync(new CardBridgeCall("sale", screen, null, 4.00m, "INV9"));

        Assert.Equal("E", answer.Result);
        Assert.True(answer.FailedToConnect); // nothing went to Cardknox, so nothing can have been charged
        Assert.False(answer.IsUnknown);
    }

    [Fact]
    public async Task Cancel_at_the_register_stops_the_wait_for_a_card()
    {
        using var cancel = new CancellationTokenSource();
        var running = Bridge().RunAsync(new CardBridgeCall("sale", Simulator, null, 3.03m, "INV5"), null, cancel.Token); // .03 waits 20 s
        await Task.Delay(1500);
        Assert.False(running.IsCompleted);
        cancel.Cancel();

        var answer = await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(("E", "CANCEL"), (answer.Result, answer.ErrorCode));
        Assert.False(answer.FailedToConnect);
    }

    [Fact]
    public async Task No_answer_means_the_outcome_is_unknown_but_a_helper_that_never_started_charged_nothing()
    {
        // .04 makes the simulator die without answering, as a crash in the middle of a charge would.
        var died = await Assert.ThrowsAsync<CardBridgeException>(() => Bridge().RunAsync(new CardBridgeCall("sale", Simulator, null, 3.04m, "INV6")));
        Assert.True(died.OutcomeUnknown);

        var missing = await Assert.ThrowsAsync<CardBridgeException>(() =>
            Bridge(Path.Combine(_work, "nothing-here.exe")).RunAsync(new CardBridgeCall("sale", Simulator, null, 3.00m, "INV7")));
        Assert.False(missing.OutcomeUnknown);
    }

    [Fact]
    public async Task A_request_that_went_out_and_got_no_answer_is_reported_as_unknown_not_as_an_error()
    {
        // .05: the simulator answers as the real processor does when the SDK fails after the request was sent.
        var lost = await Bridge().RunAsync(new CardBridgeCall("sale", Simulator, null, 3.05m, "INV8"));
        Assert.True(lost.IsUnknown);
        Assert.False(lost.IsApproved || lost.IsDeclined);

        var refund = await Bridge().RunAsync(new CardBridgeCall("refund", Simulator, null, 3.05m, "INV9", "9000000001"));
        Assert.True(refund.IsUnknown);

        // An ordinary error is an answer: nothing was charged.
        Assert.False((await Bridge().RunAsync(new CardBridgeCall("sale", Simulator, null, 3.02m, "INV10"))).IsUnknown);
    }

    /// <summary>Reports on the calling thread, so a test sees every message before the call returns.</summary>
    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value)
        {
            lock (this) report(value);
        }
    }
}

// ---- Payment screen ------------------------------------------------------------------------------

public class CardPaymentScreenTests
{
    private static readonly PaymentMethod Cash = new() { Id = 1, Code = "CASH", Name = "Cash", Kind = PaymentKind.Cash };
    private static readonly PaymentMethod Card = new() { Id = 2, Code = "CREDIT", Name = "Credit Card", Kind = PaymentKind.Card };
    private static readonly PaymentMethod Gift = new() { Id = 3, Code = "GIFT", Name = "Gift Card", Kind = PaymentKind.Other };
    private readonly FakeCardTerminal _terminal = new();
    private readonly FakeSales _sales = new();
    private readonly ScriptedDialogs _dialogs = new();

    public CardPaymentScreenTests() => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");

    private PaymentViewModel Screen(bool withTerminal = true, bool onScreen = false)
    {
        var vm = new PaymentViewModel([new SaleLineInput(1, "Coke", 5.50m, 0m, 1)], 5.50m, [Cash, Card, Gift], null, _sales, _dialogs,
            NullLogger.Instance, null, withTerminal ? _terminal : null, onScreen);
        vm.SelectMethodCommand.Execute(vm.Methods.Single(m => m.Method.Kind == PaymentKind.Card));
        return vm;
    }

    [Fact]
    public async Task Card_is_charged_and_the_sale_is_saved_with_that_charge()
    {
        var vm = Screen();
        Assert.True(vm.UsesCardTerminal);
        Assert.Equal("CHARGE $5.50", vm.ActionText);
        CompletedSale? done = null;
        vm.Completed += (_, sale) => done = sale;

        await vm.CompleteCommand.ExecuteAsync(null);

        Assert.NotNull(done);
        Assert.Equal([5.50m], _terminal.Charged);
        var payment = Assert.Single(Assert.Single(_sales.Requests).Payments);
        Assert.Equal((Card.Id, 5.50m, 100L), (payment.PaymentMethodId, payment.Amount!.Value, payment.CardTransactionId!.Value));
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Without_a_terminal_the_card_is_only_recorded_as_before()
    {
        var vm = Screen(withTerminal: false);
        Assert.False(vm.UsesCardTerminal);
        Assert.Equal("COMPLETE", vm.ActionText);

        await vm.CompleteCommand.ExecuteAsync(null);

        Assert.Empty(_terminal.Charged);
        Assert.Null(Assert.Single(Assert.Single(_sales.Requests).Payments).CardTransactionId);
    }

    [Fact]
    public async Task A_declined_card_saves_nothing_and_says_why()
    {
        _terminal.OnCharge = (_, _) => throw new CardDeclinedException("Card declined: Insufficient funds\nThe card was not charged.");
        var vm = Screen();

        await vm.CompleteCommand.ExecuteAsync(null);

        Assert.Contains("Insufficient funds", vm.ErrorMessage);
        Assert.Empty(_sales.Requests);
        Assert.Empty(vm.Parts);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task Part_on_the_card_then_the_rest_in_cash()
    {
        var vm = Screen();
        vm.AmountText = "2.00";
        Assert.Equal("CHARGE $2.00", vm.ActionText);
        await vm.CompleteCommand.ExecuteAsync(null);

        Assert.Empty(_sales.Requests);
        var part = Assert.Single(vm.Parts);
        Assert.Equal("Credit Card (Visa ••1111)", part.Name);
        Assert.Equal(3.50m, vm.Remaining);

        vm.SelectMethodCommand.Execute(vm.Methods.Single(m => m.Method.Kind == PaymentKind.Cash));
        vm.AmountText = "5.00";
        await vm.CompleteCommand.ExecuteAsync(null);

        var payments = Assert.Single(_sales.Requests).Payments;
        Assert.Equal([(Card.Id, (decimal?)2.00m, (long?)100L), (Cash.Id, 3.50m, null)],
            payments.Select(p => (p.PaymentMethodId, p.Amount, p.CardTransactionId)));
        Assert.Equal([2.00m], _terminal.Charged);
    }

    [Fact]
    public async Task When_the_sale_cannot_be_saved_the_charge_is_kept_and_never_made_twice()
    {
        _sales.Fail = true;
        var vm = Screen();
        await vm.CompleteCommand.ExecuteAsync(null);

        Assert.Contains("card payment is kept", vm.ErrorMessage);
        Assert.Single(vm.Parts);
        Assert.Equal(0m, vm.Remaining);
        Assert.True(vm.CanComplete);
        Assert.Equal("COMPLETE", vm.ActionText);

        _sales.Fail = false;
        CompletedSale? done = null;
        vm.Completed += (_, sale) => done = sale;
        await vm.CompleteCommand.ExecuteAsync(null);

        Assert.NotNull(done);
        Assert.Equal([5.50m], _terminal.Charged); // charged once
        Assert.Equal(100L, Assert.Single(Assert.Single(_sales.Requests).Payments).CardTransactionId);
    }

    [Fact]
    public async Task Cancelling_after_a_charge_takes_the_money_back_first()
    {
        _sales.Fail = true;
        var vm = Screen();
        await vm.CompleteCommand.ExecuteAsync(null);
        var cancelled = false;
        vm.Cancelled += (_, _) => cancelled = true;

        // The terminal cannot be reached and the cashier chooses to stay: nothing is lost track of.
        _terminal.ReverseFailure = new CardDeclinedException("The card terminal did not answer.");
        _dialogs.Answers["Card Payment NOT Taken Back"] = false;
        await vm.CancelCommand.ExecuteAsync(null);
        Assert.False(cancelled);
        Assert.Single(vm.Parts);
        Assert.Equal(["Cancel Payment", "Card Payment NOT Taken Back"], _dialogs.Confirmations);

        _terminal.ReverseFailure = null;
        await vm.CancelCommand.ExecuteAsync(null);
        Assert.True(cancelled);
        Assert.Equal([100L], _terminal.Reversed);
        Assert.Empty(vm.Parts);
    }

    [Fact]
    public async Task Removing_a_card_part_takes_the_money_back()
    {
        var vm = Screen();
        vm.AmountText = "2.00";
        await vm.CompleteCommand.ExecuteAsync(null);

        await vm.RemovePartCommand.ExecuteAsync(vm.Parts[0]);

        Assert.Equal([100L], _terminal.Reversed);
        Assert.Empty(vm.Parts);
        Assert.Equal(5.50m, vm.Remaining);
    }

    [Fact]
    public async Task A_take_back_with_no_answer_takes_the_part_off_the_sale_and_says_it_is_not_known()
    {
        var vm = Screen();
        vm.AmountText = "2.00";
        await vm.CompleteCommand.ExecuteAsync(null);
        _terminal.ReverseFailure = new CardOutcomeUnknownException("The card terminal did not answer in time.\nThe $2.00 MAY have gone back to the card.");

        await vm.RemovePartCommand.ExecuteAsync(vm.Parts[0]);

        // The POS would refuse that charge for the sale now, so it is not left on screen as if it still paid.
        Assert.Empty(vm.Parts);
        Assert.Equal(5.50m, vm.Remaining);
        Assert.Contains("not known whether $2.00 on Visa ••1111", vm.ErrorMessage);
        Assert.Contains("can no longer pay for this sale", vm.ErrorMessage);
        Assert.DoesNotContain("NOT taken back", vm.ErrorMessage);

        // The same when the whole payment is cancelled: the cashier is told, and the payment screen closes.
        vm.AmountText = "2.00";
        await vm.CompleteCommand.ExecuteAsync(null);
        var cancelled = false;
        vm.Cancelled += (_, _) => cancelled = true;
        await vm.CancelCommand.ExecuteAsync(null);
        Assert.True(cancelled);
        Assert.Empty(vm.Parts);
        Assert.Contains(_dialogs.Shown, s => s.StartsWith("Card Payment May Not Be Taken Back") && s.Contains("Tell a manager"));
        Assert.DoesNotContain("Card Payment NOT Taken Back", _dialogs.Confirmations);
    }

    [Fact]
    public async Task Nothing_is_charged_for_a_part_the_sale_could_not_be_saved_with()
    {
        // Nine parts are on the sale: the tenth is the last one a sale can have.
        var vm = Screen();
        for (var i = 0; i < SaleService.MaxPayments - 1; i++) vm.Parts.Add(new PartPayment(Cash, 0.10m));
        Assert.Equal(4.60m, vm.Remaining);

        vm.AmountText = "1.00";
        Assert.Contains("last of the 10 parts", vm.Problem);
        Assert.False(vm.CanComplete);
        await vm.CompleteCommand.ExecuteAsync(null);
        Assert.Empty(_terminal.Charged);

        // With ten parts and money still due, no further part is taken at all.
        vm.Parts.Add(new PartPayment(Cash, 0.10m));
        vm.AmountText = "";
        Assert.Contains("at most 10 parts", vm.Problem);
        await vm.CompleteCommand.ExecuteAsync(null);
        Assert.Empty(_terminal.Charged);

        // The tenth part may be the card, when it pays all that is left.
        vm.Parts.RemoveAt(vm.Parts.Count - 1);
        Assert.Null(vm.Problem);
        Assert.Equal("CHARGE $4.60", vm.ActionText);
        await vm.CompleteCommand.ExecuteAsync(null);
        Assert.Equal([4.60m], _terminal.Charged);
        Assert.Equal(SaleService.MaxPayments, Assert.Single(_sales.Requests).Payments.Count);
    }

    [Fact]
    public async Task Cancelling_still_reminds_the_cashier_of_a_part_that_was_taken_on_another_device()
    {
        var vm = Screen();
        vm.SelectMethodCommand.Execute(vm.Methods.Single(m => m.Method.Kind == PaymentKind.Other));
        vm.AmountText = "1.00";
        await vm.CompleteCommand.ExecuteAsync(null);
        vm.SelectMethodCommand.Execute(vm.Methods.Single(m => m.Method.Kind == PaymentKind.Card));
        vm.AmountText = "2.00";
        await vm.CompleteCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.Parts.Count);
        var cancelled = false;
        vm.Cancelled += (_, _) => cancelled = true;

        await vm.CancelCommand.ExecuteAsync(null);

        Assert.True(cancelled);
        Assert.Equal([100L], _terminal.Reversed);
        var question = Assert.Single(_dialogs.Shown);
        Assert.Contains("$2.00 was already charged to the card", question);
        Assert.Contains("Gift Card $1.00 was taken separately and is NOT taken back from here", question);
    }

    [Fact]
    public async Task Escape_while_waiting_for_the_card_cancels_on_the_terminal_and_keeps_the_payment_screen()
    {
        var waiting = new TaskCompletionSource<CardCharge>(TaskCreationOptions.RunContinuationsAsynchronously);
        _terminal.OnCharge = (_, cancel) =>
        {
            cancel.Register(() => waiting.TrySetException(new CardDeclinedException("Transaction cancelled\nThe card was not charged.")));
            return waiting.Task;
        };
        var vm = Screen();
        var cancelled = false;
        vm.Cancelled += (_, _) => cancelled = true;

        var charging = vm.CompleteCommand.ExecuteAsync(null);
        Assert.True(vm.IsWaitingForCard);
        Assert.False(vm.CanComplete);
        Assert.Contains("$5.50", vm.BusyText);

        Assert.True(vm.HandleKey(Key.Escape, false));
        await charging.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(cancelled); // Esc stopped the card, not the payment
        Assert.False(vm.IsWaitingForCard);
        Assert.Contains("cancelled", vm.ErrorMessage);
        Assert.Empty(_sales.Requests);
    }

    [Fact]
    public async Task With_Cardknoxs_payment_screen_the_cashier_is_told_to_type_or_swipe_there()
    {
        Assert.Contains("on the terminal", Screen().CardInstruction);
        Assert.Contains("on the card terminal, then press COMPLETE", Screen(withTerminal: false, onScreen: true).CardInstruction); // off is off

        var waiting = new TaskCompletionSource<CardCharge>();
        _terminal.OnCharge = (_, _) => waiting.Task;
        var vm = Screen(onScreen: true);
        Assert.Contains("Cardknox's payment screen opens", vm.CardInstruction);
        Assert.Contains("swipe", vm.CardInstruction);
        Assert.Equal("CHARGE $5.50", vm.ActionText);

        var charging = vm.CompleteCommand.ExecuteAsync(null);
        Assert.True(vm.IsWaitingForCard);
        Assert.Contains("$5.50", vm.BusyText);
        Assert.Contains("Cardknox's screen", vm.BusyText);
        Assert.Contains("close that screen", vm.BusyText);

        waiting.SetResult(new CardCharge(7, 5.50m, "Visa ••1111", "OK1234", "5000000001"));
        await charging.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(7, Assert.Single(Assert.Single(_sales.Requests).Payments).CardTransactionId);
    }

    [Fact]
    public async Task Nothing_typed_or_swiped_reaches_the_payment_screen_while_a_card_is_being_charged()
    {
        var waiting = new TaskCompletionSource<CardCharge>();
        _terminal.OnCharge = (_, cancel) =>
        {
            cancel.Register(() => waiting.TrySetException(new CardDeclinedException("Transaction cancelled\nThe card was not charged.")));
            return waiting.Task;
        };
        var vm = Screen(onScreen: true);
        var amountBefore = vm.AmountText;

        var charging = vm.CompleteCommand.ExecuteAsync(null);
        Assert.True(vm.IsWaitingForCard);

        // A USB swiper types the card like a keyboard and ends with Enter. If the POS has the keyboard and not
        // Cardknox's screen, every key is swallowed: with the amount box focused or not.
        foreach (var key in new[] { Key.D4, Key.D1, Key.NumPad1, Key.B, Key.OemQuestion, Key.Enter, Key.F8, Key.Back })
        {
            Assert.True(vm.HandleKey(key, textInputFocused: true));
            Assert.True(vm.HandleKey(key, textInputFocused: false));
        }
        Assert.Equal(amountBefore, vm.AmountText);
        Assert.True(vm.IsWaitingForCard);
        Assert.Single(_terminal.Charged); // Enter did not start a second charge

        Assert.True(vm.HandleKey(Key.Escape, true)); // Esc still cancels
        await charging.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(vm.IsWaitingForCard);
        Assert.Empty(_sales.Requests);
    }
}

// ---- Card terminal service against a real database ------------------------------------------------

[Collection(PostgresTestBase.CollectionName)]
public class CardTerminalIntegrationTests : PostgresTestBase
{
    private const string Register = "TEST-1";
    private readonly IOptions<PosOptions> _pos = Options.Create(new PosOptions { TerminalName = Register });
    private readonly FakeCardBridge _bridge = new();
    private readonly MemoryCardKeyStore _keys = new();
    private readonly ShiftedClock _clock = new();

    public CardTerminalIntegrationTests() => CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");

    private SettingsService Settings(bool allowSimulator = false) =>
        new(DbFactory, Session, TimeProvider.System, NullLogger<SettingsService>.Instance, Options.Create(new CardOptions { AllowSimulator = allowSimulator }));
    private CardTerminalService Cards(ICardBridge? bridge = null, bool allowSimulator = false) =>
        new(DbFactory, Session, Settings(allowSimulator), _keys, bridge ?? _bridge, _pos, Options.Create(new CardOptions { AllowSimulator = allowSimulator }),
            _clock, NullLogger<CardTerminalService>.Instance);
    private SaleService Sales() =>
        new(DbFactory, Session, new ReceiptNumberGenerator(), _pos, TimeProvider.System, NullLogger<SaleService>.Instance);
    private RefundService Refunds() => new(DbFactory, Session, _pos, TimeProvider.System, NullLogger<RefundService>.Instance, Cards());
    private ReportService Reports() => new(DbFactory, Session, TimeProvider.System);
    private CustomerService Customers() => new(DbFactory, Session, _pos, TimeProvider.System, NullLogger<CustomerService>.Instance);

    private Task EnableAsync(string device = "Verifone_P400.4", bool allowSimulator = false) =>
        Settings(allowSimulator).SaveCardTerminalSettingsAsync(Register, new CardTerminalSettings(true, device));

    private async Task<(Product Coke, Product Chips, PaymentMethod Cash, PaymentMethod Card)> FixturesAsync()
    {
        await using var db = DbFactory.CreateDbContext();
        return (await db.Products.SingleAsync(p => p.Name == "Coke"), await db.Products.SingleAsync(p => p.Name == "Chips"),
            await db.PaymentMethods.SingleAsync(m => m.Code == "CASH"), await db.PaymentMethods.SingleAsync(m => m.Code == "CREDIT"));
    }

    private static SaleLineInput L(Product p, int qty) => new(p.Id, p.Name, p.Price, p.TaxRate, qty);

    /// <summary>Coke × 2 and chips × 1 (5.50), paid on the card terminal.</summary>
    private async Task<(CompletedSale Sale, CardCharge Charge)> CardSaleAsync()
    {
        var (coke, chips, _, card) = await FixturesAsync();
        var charge = await Cards().ChargeAsync(5.50m);
        var sale = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 2), L(chips, 1)],
            [new PaymentInput(card.Id, null, null, charge.CardTransactionId)]));
        return (sale, charge);
    }

    [PostgresFact]
    public async Task Settings_are_kept_per_register_and_only_an_administrator_changes_them()
    {
        Assert.Equal(CardTerminalSettings.Off, await Settings().GetCardTerminalSettingsAsync(Register));
        Assert.False(await Cards().IsEnabledAsync());

        var saved = new CardTerminalSettings(true, "Verifone_P400.4", CardConnection.Network, IpAddress: "192.168.1.50", Port: "9001", ShowVendorWindow: true);
        await Settings().SaveCardTerminalSettingsAsync(Register, saved);

        Assert.Equal(saved, await Settings().GetCardTerminalSettingsAsync("test-1")); // register names are not case sensitive
        Assert.Equal(CardTerminalSettings.Off, await Settings().GetCardTerminalSettingsAsync("TEST-2"));
        Assert.True(await Cards().IsEnabledAsync());

        await Assert.ThrowsAsync<PosException>(() => Settings().SaveCardTerminalSettingsAsync(Register, new CardTerminalSettings(true, "Simulator")));
        await Assert.ThrowsAsync<PosException>(() => Settings().SaveCardTerminalSettingsAsync(Register, new CardTerminalSettings(true)));

        Session.SignIn(new User { Id = Session.CurrentUser!.Id, Username = "c", DisplayName = "Cashier", PinHash = "x", Role = UserRole.Cashier });
        await Assert.ThrowsAsync<PosException>(() => Settings().SaveCardTerminalSettingsAsync(Register, CardTerminalSettings.Off));

        // The key is never in the database.
        await using var db = DbFactory.CreateDbContext();
        Assert.DoesNotContain(await db.StoreSettings.ToListAsync(), s => s.Value.Contains(_keys.Load()!));
    }

    [PostgresFact]
    public async Task Cardknoxs_payment_screen_charges_and_refunds_without_a_terminal()
    {
        Assert.False(await Cards().UsesPaymentScreenAsync()); // off
        await EnableAsync();
        Assert.False(await Cards().UsesPaymentScreenAsync()); // a terminal

        await EnableAsync(CardTerminalSettings.ScreenDevice);
        Assert.Equal(new CardTerminalSettings(true, CardTerminalSettings.ScreenDevice), await Settings().GetCardTerminalSettingsAsync(Register));
        Assert.True(await Cards().IsEnabledAsync());
        Assert.True(await Cards().UsesPaymentScreenAsync());

        // The key test needs no model or connection.
        _bridge.Respond = call => call.Op == "test" ? new CardBridgeResponse("A", "Cardknox accepted the key.") : _bridge.Approve(call);
        Assert.Contains("accepted the key", await Cards().TestAsync(new CardTerminalSettings(false, CardTerminalSettings.ScreenDevice), null));

        var (_, _, _, card) = await FixturesAsync();
        var (sale, charge) = await CardSaleAsync();
        var sent = _bridge.Calls.Single(c => c.Op == "sale");
        Assert.True(sent.Terminal.IsScreen);
        Assert.Equal(_keys.Load(), sent.Key);
        Assert.Equal(charge.Amount, sent.Amount);

        // The money goes back by the reference number, exactly as for a charge made on a terminal.
        var coke = (await Refunds().FindSaleAsync(sale.ReceiptNumber)).Lines.Single(l => l.Name == "Coke");
        await Refunds().RefundAsync(new RefundRequest(sale.SaleId, [new RefundLineRequest(coke.SaleItemId, 1)], card.Id, null));
        var refund = _bridge.Calls.Single(c => c.Op == "refund");
        Assert.Equal(charge.RefNum, refund.RefNum);

        // Without a key the screen is never opened.
        _keys.Clear();
        var noKey = await Assert.ThrowsAsync<CardDeclinedException>(() => Cards().ChargeAsync(5.50m));
        Assert.Contains("No Cardknox key", noKey.Message);
        Assert.Single(_bridge.Calls, c => c.Op == "sale");
    }

    [PostgresFact]
    public async Task A_key_that_Cardknox_does_not_know_is_explained_to_the_cashier()
    {
        await EnableAsync(CardTerminalSettings.ScreenDevice);
        // Word for word what Cardknox answered to a made-up key when the payment screen was opened.
        _bridge.Respond = _ => new CardBridgeResponse("E", "Device Error: Specified Key Not Found (11255343144)");

        var refused = await Assert.ThrowsAsync<CardDeclinedException>(() => Cards().ChargeAsync(5.50m));

        Assert.Contains("Specified Key Not Found", refused.Message);
        Assert.Contains("does not accept the key saved on this register", refused.Message);
        Assert.Contains("The card was not charged.", refused.Message);
        await using var db = DbFactory.CreateDbContext();
        Assert.Equal(CardTransactionStatus.Failed, (await db.CardTransactions.SingleAsync()).Status);
    }

    [PostgresFact]
    public async Task Nothing_is_sent_to_the_terminal_when_it_is_off_or_has_no_key()
    {
        var off = await Assert.ThrowsAsync<CardDeclinedException>(() => Cards().ChargeAsync(5.50m));
        Assert.Contains("turned off", off.Message);

        await EnableAsync();
        _keys.Clear();
        var noKey = await Assert.ThrowsAsync<CardDeclinedException>(() => Cards().ChargeAsync(5.50m));
        Assert.Contains("No Cardknox key", noKey.Message);
        await Assert.ThrowsAsync<CardDeclinedException>(() => Cards().ChargeAsync(0m));

        Assert.Empty(_bridge.Calls);
        await using var db = DbFactory.CreateDbContext();
        Assert.Equal(0, await db.CardTransactions.CountAsync());
    }

    [PostgresFact]
    public async Task An_approved_charge_pays_for_exactly_one_sale_and_prints_on_its_receipt()
    {
        await EnableAsync();
        var (coke, chips, _, card) = await FixturesAsync();
        var (sale, charge) = await CardSaleAsync();

        var call = Assert.Single(_bridge.Calls);
        Assert.Equal(("sale", 5.50m, "Verifone_P400.4", _keys.Load()), (call.Op, call.Amount!.Value, call.Terminal.Device, call.Key));
        Assert.Equal((5.50m, "Visa ••1111", "OK1234"), (charge.Amount, charge.CardLabel, charge.AuthCode));

        await using (var db = DbFactory.CreateDbContext())
        {
            var row = await db.CardTransactions.SingleAsync();
            Assert.Equal((CardTransactionKind.Sale, CardTransactionStatus.Approved, 5.50m, Register, call.Invoice),
                (row.Kind, row.Status, row.ApprovedAmount!.Value, row.TerminalName, row.Invoice));
            Assert.NotNull(row.CompletedAt);
            Assert.Equal(row.Id, (await db.Payments.SingleAsync(p => p.SaleId == sale.SaleId)).CardTransactionId);
        }

        var receipt = string.Join("\n", ReceiptFormatter.Receipt(await Reports().GetReceiptAsync(sale.SaleId), new ReceiptSettings([], [])));
        Assert.Matches(@"Credit Card\s+\$5\.50", receipt);
        Assert.Contains("Visa ****1111  Contactless", receipt);
        Assert.Contains("Approval OK1234", receipt);

        // The same charge cannot pay for a second sale, and a charge cannot pay a different amount or a cash payment.
        var again = await Assert.ThrowsAsync<PosException>(() => Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 2), L(chips, 1)],
            [new PaymentInput(card.Id, null, null, charge.CardTransactionId)])));
        Assert.Contains("already used", again.Message);

        var other = await Cards().ChargeAsync(2.00m);
        var wrongAmount = await Assert.ThrowsAsync<PosException>(() => Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 2), L(chips, 1)],
            [new PaymentInput(card.Id, null, null, other.CardTransactionId)])));
        Assert.Contains("charged $2.00", wrongAmount.Message);
        var (_, _, cash, _) = await FixturesAsync();
        await Assert.ThrowsAsync<PosException>(() => Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 1)],
            [new PaymentInput(cash.Id, null, 2.00m, other.CardTransactionId)])));

        await using var check = DbFactory.CreateDbContext();
        Assert.Equal(1, await check.Sales.CountAsync());
    }

    [PostgresFact]
    public async Task Declines_and_missing_answers_are_recorded_and_the_cashier_is_told_which_it_was()
    {
        await EnableAsync();

        _bridge.Respond = _ => new CardBridgeResponse("D", "Insufficient funds", "00051", RefNum: "5000000099");
        var declined = await Assert.ThrowsAsync<CardDeclinedException>(() => Cards().ChargeAsync(5.50m));
        Assert.Contains("Insufficient funds", declined.Message);
        Assert.Contains("not charged", declined.Message);

        _bridge.Respond = _ => throw new CardBridgeException("The card terminal did not answer in time.", outcomeUnknown: true);
        var unknown = await Assert.ThrowsAsync<CardOutcomeUnknownException>(() => Cards().ChargeAsync(7.25m));
        Assert.Contains("MAY have been charged $7.25", unknown.Message);

        _bridge.Respond = _ => throw new CardBridgeException("The card terminal program is not installed on this register.", outcomeUnknown: false);
        await Assert.ThrowsAsync<CardDeclinedException>(() => Cards().ChargeAsync(1.00m));

        await using (var db = DbFactory.CreateDbContext())
        {
            Assert.Equal([(5.50m, CardTransactionStatus.Declined), (7.25m, CardTransactionStatus.Unknown), (1.00m, CardTransactionStatus.Failed)],
                (await db.CardTransactions.OrderBy(c => c.Id).ToListAsync()).Select(c => (c.Amount, c.Status)));
        }

        // Only the one that may have charged a card is put in front of an administrator, and stays until checked.
        _clock.Ahead = TimeSpan.FromMinutes(10);
        var item = Assert.Single(await Cards().GetNeedingAttentionAsync());
        Assert.Equal((7.25m, CardTransactionStatus.Unknown, false), (item.Amount, item.Status, item.CanReverse));
        Assert.Contains("may have been charged", item.Problem);

        await Cards().MarkReviewedAsync(item.Id);
        Assert.Empty(await Cards().GetNeedingAttentionAsync());
    }

    [PostgresFact]
    public async Task A_charge_that_paid_for_nothing_is_shown_to_an_administrator_and_can_be_taken_back()
    {
        await EnableAsync();
        var (coke, _, _, card) = await FixturesAsync();
        var (sale, used) = await CardSaleAsync();
        var orphan = await Cards().ChargeAsync(4.00m);

        // Too young to be a problem: it may be a part of a payment that is still on a screen.
        Assert.Empty(await Cards().GetNeedingAttentionAsync());
        _clock.Ahead = TimeSpan.FromMinutes(10);
        var item = Assert.Single(await Cards().GetNeedingAttentionAsync());
        Assert.Equal((orphan.CardTransactionId, 4.00m, "Visa ••1111", true), (item.Id, item.Amount, item.CardLabel, item.CanReverse));

        // A charge that is on a saved sale goes back through Returns, never from here.
        await Assert.ThrowsAsync<PosException>(() => Cards().ReverseAsync(used.CardTransactionId));

        _bridge.Calls.Clear();
        await Cards().ReverseAsync(orphan.CardTransactionId);
        var call = Assert.Single(_bridge.Calls);
        Assert.Equal(("voidrefund", orphan.RefNum), (call.Op, call.RefNum));
        Assert.Empty(await Cards().GetNeedingAttentionAsync());

        await Cards().ReverseAsync(orphan.CardTransactionId); // already taken back: nothing more is sent
        Assert.Single(_bridge.Calls);

        var gone = await Assert.ThrowsAsync<PosException>(() => Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 2)],
            [new PaymentInput(card.Id, null, null, orphan.CardTransactionId)])));
        Assert.Contains("taken back", gone.Message);

        await using var db = DbFactory.CreateDbContext();
        var rows = await db.CardTransactions.OrderBy(c => c.Id).ToListAsync();
        Assert.Equal([CardTransactionKind.Sale, CardTransactionKind.Sale, CardTransactionKind.Void], rows.Select(c => c.Kind));
        Assert.NotNull(rows[1].VoidedAt);
        Assert.Equal((rows[1].Id, CardTransactionStatus.Approved), (rows[2].OriginalId!.Value, rows[2].Status));
        Assert.Equal(1, await db.Sales.CountAsync(s => s.Id == sale.SaleId));
    }

    [PostgresFact]
    public async Task An_answer_that_was_lost_on_the_way_is_unknown_and_shown_to_an_administrator_at_once()
    {
        await EnableAsync();
        // What the helper reports when the SDK fails after the request went out: an "error" that is no answer.
        _bridge.Respond = _ => new CardBridgeResponse("E", "The connection was lost after the request was sent.", OutcomeUnknown: true);

        var unknown = await Assert.ThrowsAsync<CardOutcomeUnknownException>(() => Cards().ChargeAsync(7.25m));
        Assert.Contains("MAY have been charged $7.25", unknown.Message);
        Assert.DoesNotContain("not charged", unknown.Message);

        // An unknown outcome gets no clearer by waiting, so it is not held back for five minutes.
        var item = Assert.Single(await Cards().GetNeedingAttentionAsync());
        Assert.Equal((7.25m, CardTransactionStatus.Unknown, false, false), (item.Amount, item.Status, item.CanReverse, item.CanSettle));
    }

    [PostgresFact]
    public async Task A_take_back_with_no_answer_rules_the_charge_out_until_an_administrator_settles_it()
    {
        await EnableAsync();
        var (coke, _, _, card) = await FixturesAsync();
        var charge = await Cards().ChargeAsync(4.00m);
        CardBridgeResponse Lost(CardBridgeCall call) => call.Op == "sale"
            ? _bridge.Approve(call)
            : throw new CardBridgeException("The card terminal did not answer in time.", outcomeUnknown: true);
        Task<CompletedSale> PayWith(CardCharge c) => Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 2)],
            [new PaymentInput(card.Id, null, null, c.CardTransactionId)]));

        _bridge.Respond = Lost;
        var lost = await Assert.ThrowsAsync<CardOutcomeUnknownException>(() => Cards().ReverseAsync(charge.CardTransactionId));
        Assert.Contains("MAY have gone back", lost.Message);

        // The money may be gone: the charge cannot pay for a sale, and it is not taken back a second time.
        _bridge.Respond = null;
        _bridge.Calls.Clear();
        Assert.Contains("not known whether", (await Assert.ThrowsAsync<PosException>(() => PayWith(charge))).Message);
        Assert.Contains("got no answer", (await Assert.ThrowsAsync<PosException>(() => Cards().ReverseAsync(charge.CardTransactionId))).Message);
        Assert.Empty(_bridge.Calls);

        // The attempt is in front of an administrator at once, with the charge's reference to look up. It can
        // only be settled, not dismissed, and the charge itself offers no Take Back while it is open.
        var attempt = Assert.Single(await Cards().GetNeedingAttentionAsync());
        Assert.Equal((CardTransactionKind.Void, true, charge.RefNum, 4.00m), (attempt.Kind, attempt.CanSettle, attempt.RefNum, attempt.Amount));
        Assert.False(attempt.CanDismiss);
        await Assert.ThrowsAsync<PosException>(() => Cards().MarkReviewedAsync(attempt.Id));
        await Assert.ThrowsAsync<PosException>(() => Cards().MarkReviewedAsync(charge.CardTransactionId));
        _clock.Ahead = TimeSpan.FromMinutes(10);
        var both = await Cards().GetNeedingAttentionAsync();
        Assert.Equal(2, both.Count);
        var waiting = both.Single(i => i.Id == charge.CardTransactionId);
        Assert.Equal((false, false, false), (waiting.CanReverse, waiting.CanSettle, waiting.CanDismiss));

        // Cardknox shows it did not go through: the charge is whole again, and is now taken back for real.
        await Cards().SettleAsync(attempt.Id, wentThrough: false);
        var whole = Assert.Single(await Cards().GetNeedingAttentionAsync());
        Assert.Equal((charge.CardTransactionId, true, true), (whole.Id, whole.CanReverse, whole.CanDismiss));
        await Cards().ReverseAsync(charge.CardTransactionId);
        Assert.Equal("voidrefund", Assert.Single(_bridge.Calls).Op);
        Assert.Empty(await Cards().GetNeedingAttentionAsync());

        // Another charge, and this time Cardknox shows the money did go back: nothing more is sent, ever.
        var second = await Cards().ChargeAsync(4.00m);
        _bridge.Respond = Lost;
        await Assert.ThrowsAsync<CardOutcomeUnknownException>(() => Cards().ReverseAsync(second.CardTransactionId));
        _bridge.Respond = null;
        _bridge.Calls.Clear();
        await Cards().SettleAsync((await Cards().GetNeedingAttentionAsync()).Single(i => i.CanSettle).Id, wentThrough: true);
        _clock.Ahead = TimeSpan.FromMinutes(20);
        Assert.Empty(await Cards().GetNeedingAttentionAsync());
        await Cards().ReverseAsync(second.CardTransactionId); // already taken back
        Assert.Empty(_bridge.Calls);
        Assert.Contains("taken back", (await Assert.ThrowsAsync<PosException>(() => PayWith(second))).Message);

        await using var db = DbFactory.CreateDbContext();
        Assert.NotNull((await db.CardTransactions.SingleAsync(c => c.Id == second.CardTransactionId)).VoidedAt);
        Assert.Equal(0, await db.Sales.CountAsync());
    }

    [PostgresFact]
    public async Task A_sale_cannot_be_saved_with_a_charge_while_it_is_being_taken_back()
    {
        await EnableAsync();
        var (coke, _, _, card) = await FixturesAsync();
        var charge = await Cards().ChargeAsync(4.00m);

        // An administrator presses Take Back; while the void is at the gateway, the cashier who still has the
        // charge on the payment screen presses COMPLETE.
        PosException? refused = null;
        _bridge.RespondAsync = async call =>
        {
            if (call.Op == "voidrefund")
                refused = await Assert.ThrowsAsync<PosException>(() => Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 2)],
                    [new PaymentInput(card.Id, null, null, charge.CardTransactionId)])));
            return _bridge.Approve(call);
        };
        await Cards().ReverseAsync(charge.CardTransactionId);

        Assert.NotNull(refused);
        Assert.Contains("not known whether", refused.Message);
        await using var db = DbFactory.CreateDbContext();
        Assert.Equal(0, await db.Sales.CountAsync());
        Assert.NotNull((await db.CardTransactions.SingleAsync(c => c.Id == charge.CardTransactionId)).VoidedAt);
    }

    [PostgresFact]
    public async Task A_refund_with_no_answer_stops_further_refunds_to_that_card_and_is_never_sent_twice()
    {
        await EnableAsync();
        var (_, _, _, card) = await FixturesAsync();
        var (sale, charge) = await CardSaleAsync();
        var coke = (await Refunds().FindSaleAsync(sale.ReceiptNumber)).Lines.Single(l => l.Name == "Coke");
        var oneCoke = new RefundRequest(sale.SaleId, [new RefundLineRequest(coke.SaleItemId, 1)], card.Id, null);
        async Task<CardRefundState> RoomAsync() => (await Refunds().FindSaleAsync(sale.ReceiptNumber)).Payments[0].CardRefund!;

        _bridge.Respond = call => call.Op == "sale"
            ? _bridge.Approve(call)
            : new CardBridgeResponse("E", "The connection was lost after the request was sent.", OutcomeUnknown: true);
        var lost = await Assert.ThrowsAsync<CardOutcomeUnknownException>(() => Refunds().RefundAsync(oneCoke));
        Assert.Contains("MAY have gone back", lost.Message);

        // Pressing REFUND again sends nothing: nobody knows yet whether the first one went through.
        _bridge.Respond = null;
        _bridge.Calls.Clear();
        Assert.Contains("got no answer", (await Assert.ThrowsAsync<PosException>(() => Refunds().RefundAsync(oneCoke))).Message);
        Assert.Empty(_bridge.Calls);
        Assert.True((await RoomAsync()).Unresolved);
        await using (var db = DbFactory.CreateDbContext())
            Assert.Equal(0, await db.Refunds.CountAsync());

        // Cardknox shows that it went through. The return is done again and saved with that refund.
        var open = Assert.Single(await Cards().GetNeedingAttentionAsync());
        Assert.Equal((CardTransactionKind.Refund, true, 2.00m, charge.RefNum), (open.Kind, open.CanSettle, open.Amount, open.RefNum));
        await Cards().SettleAsync(open.Id, wentThrough: true);
        var room = await RoomAsync();
        Assert.Equal((3.50m, false, true), (room.Refundable, room.Unresolved, room.IsUnsaved(2.00m)));

        var refund = await Refunds().RefundAsync(oneCoke);
        Assert.Empty(_bridge.Calls);
        Assert.Equal((2.00m, "Visa ••1111"), (refund.Total, refund.CardLabel));
        await using (var db = DbFactory.CreateDbContext())
            Assert.Equal(open.Id, (await db.Refunds.SingleAsync()).CardTransactionId);
        _clock.Ahead = TimeSpan.FromMinutes(10);
        Assert.Empty(await Cards().GetNeedingAttentionAsync());
        _clock.Ahead = TimeSpan.Zero;

        // The second Coke: again no answer, but this time Cardknox shows nothing went back, so it is sent again.
        _bridge.Respond = call => throw new CardBridgeException("The card terminal did not answer in time.", outcomeUnknown: true);
        await Assert.ThrowsAsync<CardOutcomeUnknownException>(() => Refunds().RefundAsync(oneCoke));
        _bridge.Respond = null;
        _bridge.Calls.Clear();
        await Cards().SettleAsync(Assert.Single(await Cards().GetNeedingAttentionAsync()).Id, wentThrough: false);
        Assert.Equal((3.50m, false, false), ((await RoomAsync()).Refundable, (await RoomAsync()).Unresolved, (await RoomAsync()).IsUnsaved(2.00m)));
        await Refunds().RefundAsync(oneCoke);
        Assert.Equal(("refund", 2.00m), (Assert.Single(_bridge.Calls).Op, _bridge.Calls[0].Amount!.Value));
        Assert.Equal(1.50m, await Cards().GetRefundableAsync(charge.CardTransactionId));
    }

    [PostgresFact]
    public async Task A_refund_whose_return_could_not_be_saved_is_used_by_the_next_try_instead_of_refunding_twice()
    {
        await EnableAsync();
        var (_, _, _, card) = await FixturesAsync();
        var (sale, charge) = await CardSaleAsync();
        var found = await Refunds().FindSaleAsync(sale.ReceiptNumber);
        var everything = new RefundRequest(sale.SaleId, [.. found.Lines.Select(l => new RefundLineRequest(l.SaleItemId, l.Remaining))], card.Id, null);

        // As when the gateway approved the refund and saving the return then failed: the money is back, no return.
        var sent = await Cards().RefundAsync(charge.CardTransactionId, 5.50m);
        _bridge.Calls.Clear();
        _clock.Ahead = TimeSpan.FromMinutes(10);
        Assert.Contains("return was not saved", Assert.Single(await Cards().GetNeedingAttentionAsync()).Problem);
        _clock.Ahead = TimeSpan.Zero;

        // Nothing is left to refund on the card, and still the return of that amount goes through: with the same refund.
        found = await Refunds().FindSaleAsync(sale.ReceiptNumber);
        Assert.Equal(0m, found.Payments[0].CardRefundable);
        Assert.Null(found.CardRefundTarget(5.50m)!.CardRefund!.Problem(5.50m));
        Assert.Contains("already refunded in full", found.CardRefundTarget(2.00m)!.CardRefund!.Problem(2.00m));

        var refund = await Refunds().RefundAsync(everything);
        Assert.Empty(_bridge.Calls);
        Assert.Equal((5.50m, "Visa ••1111"), (refund.Total, refund.CardLabel));
        await using (var db = DbFactory.CreateDbContext())
            Assert.Equal(sent.CardTransactionId, (await db.Refunds.SingleAsync()).CardTransactionId);
        _clock.Ahead = TimeSpan.FromMinutes(10);
        Assert.Empty(await Cards().GetNeedingAttentionAsync());
        _clock.Ahead = TimeSpan.Zero;

        // One that an administrator marked as checked was dealt with another way: it is not used for a later return.
        var (sale2, charge2) = await CardSaleAsync();
        var coke2 = (await Refunds().FindSaleAsync(sale2.ReceiptNumber)).Lines.Single(l => l.Name == "Coke");
        var handled = await Cards().RefundAsync(charge2.CardTransactionId, 2.00m);
        await Cards().MarkReviewedAsync(handled.CardTransactionId);
        _bridge.Calls.Clear();
        await Refunds().RefundAsync(new RefundRequest(sale2.SaleId, [new RefundLineRequest(coke2.SaleItemId, 1)], card.Id, null));
        Assert.Equal(("refund", 2.00m), (Assert.Single(_bridge.Calls).Op, _bridge.Calls[0].Amount!.Value));
    }

    [PostgresFact]
    public async Task A_card_refund_waits_for_the_gateway_without_keeping_other_registers_from_selling_the_product()
    {
        await EnableAsync();
        var (coke, _, _, card) = await FixturesAsync();
        await using (var db = DbFactory.CreateDbContext())
            await db.Products.Where(p => p.Id == coke.Id).ExecuteUpdateAsync(p => p.SetProperty(x => x.TrackStock, true).SetProperty(x => x.StockQuantity, 10));
        var (sale, _) = await CardSaleAsync();
        var line = (await Refunds().FindSaleAsync(sale.ReceiptNumber)).Lines.Single(l => l.Name == "Coke");

        // While the refund is at the gateway, another register sells the same product: its row must be free.
        var free = false;
        _bridge.RespondAsync = async call =>
        {
            if (call.Op != "sale")
            {
                await using var other = DbFactory.CreateDbContext();
                await using var transaction = await other.Database.BeginTransactionAsync();
                await other.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM products WHERE id = {coke.Id} FOR UPDATE NOWAIT");
                free = true;
            }
            return _bridge.Approve(call);
        };
        var refund = await Refunds().RefundAsync(new RefundRequest(sale.SaleId, [new RefundLineRequest(line.SaleItemId, 1)], card.Id, null));

        Assert.True(free);
        Assert.Equal("Visa ••1111", refund.CardLabel);
        await using var check = DbFactory.CreateDbContext();
        Assert.Equal(9, (await check.Products.SingleAsync(p => p.Id == coke.Id)).StockQuantity); // 10 - 2 sold + 1 back
        Assert.Equal(1, await check.StockMovements.CountAsync(m => m.ProductId == coke.Id && m.Type == StockMovementType.Refund));
    }

    [PostgresFact]
    public async Task A_register_that_only_records_cards_refunds_a_card_by_hand_as_before()
    {
        await EnableAsync();
        var (_, _, _, card) = await FixturesAsync();
        var (sale, _) = await CardSaleAsync();
        var coke = (await Refunds().FindSaleAsync(sale.ReceiptNumber)).Lines.Single(l => l.Name == "Coke");
        var oneCoke = new RefundRequest(sale.SaleId, [new RefundLineRequest(coke.SaleItemId, 1)], card.Id, null);

        // Another register: its terminal is off and no key is saved for it.
        var register2 = Options.Create(new PosOptions { TerminalName = "TEST-2" });
        CardTerminalService CardsOn2(ICardKeyStore keys) => new(DbFactory, Session, Settings(), keys, _bridge, register2,
            Options.Create(new CardOptions()), _clock, NullLogger<CardTerminalService>.Instance);
        RefundService RefundsOn2(ICardKeyStore keys) =>
            new(DbFactory, Session, register2, TimeProvider.System, NullLogger<RefundService>.Instance, CardsOn2(keys));
        var noKey = new MemoryCardKeyStore(null);

        var found = await RefundsOn2(noKey).FindSaleAsync(sale.ReceiptNumber);
        Assert.True(found.CardRefundsByHand);
        Assert.Null(found.CardRefundTarget(2.00m));
        _bridge.Calls.Clear();
        var byHand = await RefundsOn2(noKey).RefundAsync(oneCoke);
        Assert.Null(byHand.CardLabel);
        Assert.Empty(_bridge.Calls);
        await using (var db = DbFactory.CreateDbContext())
            Assert.Null((await db.Refunds.SingleAsync()).CardTransactionId);

        // With the key saved, a register refunds through the POS even with its terminal off: no card is read.
        Assert.False((await RefundsOn2(_keys).FindSaleAsync(sale.ReceiptNumber)).CardRefundsByHand);
        Assert.Equal("Visa ••1111", (await RefundsOn2(_keys).RefundAsync(oneCoke)).CardLabel);
        Assert.Equal("refund", Assert.Single(_bridge.Calls).Op);

        // A register whose terminal is on but whose key is gone does not quietly fall back to "by hand".
        _keys.Clear();
        _bridge.Calls.Clear();
        var chips = (await Refunds().FindSaleAsync(sale.ReceiptNumber)).Lines.Single(l => l.Name == "Chips");
        var noRefund = await Assert.ThrowsAsync<CardDeclinedException>(() => Refunds().RefundAsync(
            new RefundRequest(sale.SaleId, [new RefundLineRequest(chips.SaleItemId, 1)], card.Id, null)));
        Assert.Contains("No Cardknox key", noRefund.Message);
        Assert.Empty(_bridge.Calls);
        await using var check = DbFactory.CreateDbContext();
        Assert.Equal(2, await check.Refunds.CountAsync());
    }

    [PostgresFact]
    public async Task A_charge_that_could_not_be_taken_back_stays_on_the_list()
    {
        await EnableAsync();
        var orphan = await Cards().ChargeAsync(4.00m);
        _bridge.Respond = call => call.Op == "voidrefund" ? new CardBridgeResponse("E", "Could not reach the gateway", FailedToConnect: true) : _bridge.Approve(call);

        var failed = await Assert.ThrowsAsync<CardDeclinedException>(() => Cards().ReverseAsync(orphan.CardTransactionId));
        Assert.Contains("not taken back", failed.Message);

        _clock.Ahead = TimeSpan.FromMinutes(10);
        Assert.Equal(orphan.CardTransactionId, Assert.Single(await Cards().GetNeedingAttentionAsync()).Id);
    }

    [PostgresFact]
    public async Task Returning_part_of_a_card_sale_refunds_that_amount_to_the_same_card()
    {
        await EnableAsync();
        var (_, _, _, card) = await FixturesAsync();
        var (sale, charge) = await CardSaleAsync();

        var found = await Refunds().FindSaleAsync(sale.ReceiptNumber);
        var original = Assert.Single(found.Payments);
        Assert.Equal((charge.CardTransactionId, "Visa ••1111", 5.50m), (original.CardTransactionId!.Value, original.CardLabel, original.CardRefundable));

        _bridge.Calls.Clear();
        var coke = found.Lines.Single(l => l.Name == "Coke");
        var refund = await Refunds().RefundAsync(new RefundRequest(sale.SaleId, [new RefundLineRequest(coke.SaleItemId, 1)], card.Id, "changed mind"));

        Assert.Equal((2.00m, "Visa ••1111"), (refund.Total, refund.CardLabel));
        var call = Assert.Single(_bridge.Calls);
        Assert.Equal(("refund", 2.00m, charge.RefNum), (call.Op, call.Amount!.Value, call.RefNum));

        await using (var db = DbFactory.CreateDbContext())
        {
            var row = await db.CardTransactions.SingleAsync(c => c.Kind == CardTransactionKind.Refund);
            Assert.Equal((charge.CardTransactionId, 2.00m, CardTransactionStatus.Approved), (row.OriginalId!.Value, row.ApprovedAmount!.Value, row.Status));
            Assert.Equal(row.Id, (await db.Refunds.SingleAsync()).CardTransactionId);
        }
        Assert.Equal(3.50m, (await Refunds().FindSaleAsync(sale.ReceiptNumber)).Payments[0].CardRefundable);

        var slip = string.Join("\n", ReceiptFormatter.Receipt(await Refunds().GetRefundReceiptAsync(refund.RefundId), new ReceiptSettings([], [])));
        Assert.Contains("Visa ****1111", slip);

        // The rest: still a refund of an amount (part was refunded already), and then nothing is left to send back.
        found = await Refunds().FindSaleAsync(sale.ReceiptNumber);
        await Refunds().RefundAsync(new RefundRequest(sale.SaleId,
            [.. found.Lines.Select(l => new RefundLineRequest(l.SaleItemId, l.Remaining))], card.Id, null));
        Assert.Equal(("refund", 3.50m), (_bridge.Calls[^1].Op, _bridge.Calls[^1].Amount!.Value));
        Assert.Equal(0m, await Cards().GetRefundableAsync(charge.CardTransactionId));
        _clock.Ahead = TimeSpan.FromMinutes(10);
        Assert.Empty(await Cards().GetNeedingAttentionAsync());
    }

    [PostgresFact]
    public async Task Returning_the_whole_card_sale_voids_the_charge_and_a_refused_refund_saves_nothing()
    {
        await EnableAsync();
        var (_, _, cash, card) = await FixturesAsync();
        var (sale, charge) = await CardSaleAsync();
        var found = await Refunds().FindSaleAsync(sale.ReceiptNumber);
        var everything = new RefundRequest(sale.SaleId, [.. found.Lines.Select(l => new RefundLineRequest(l.SaleItemId, l.Remaining))], card.Id, null);

        // The gateway refuses: no return is saved, nothing goes back into stock, and it can be tried again.
        _bridge.Respond = call => call.Op == "sale" ? _bridge.Approve(call) : new CardBridgeResponse("E", "Transaction not found");
        var refused = await Assert.ThrowsAsync<CardDeclinedException>(() => Refunds().RefundAsync(everything));
        Assert.Contains("Nothing was refunded", refused.Message);
        await using (var db = DbFactory.CreateDbContext())
            Assert.Equal(0, await db.Refunds.CountAsync());

        _bridge.Respond = null;
        _bridge.Calls.Clear();
        var refund = await Refunds().RefundAsync(everything);
        Assert.Equal(5.50m, refund.Total);
        var call = Assert.Single(_bridge.Calls);
        Assert.Equal(("voidrefund", charge.RefNum), (call.Op, call.RefNum));

        // A card that was not charged through the POS is refunded by hand, as before: the terminal is not involved.
        var (coke, _, _, _) = await FixturesAsync();
        var manual = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 1)], [new PaymentInput(card.Id, null)]));
        var manualLines = (await Refunds().FindSaleAsync(manual.ReceiptNumber)).Lines;
        var byHand = await Refunds().RefundAsync(new RefundRequest(manual.SaleId, [new RefundLineRequest(manualLines[0].SaleItemId, 1)], card.Id, null));
        Assert.Null(byHand.CardLabel);
        Assert.Single(_bridge.Calls);

        // Money for a sale that was charged through the POS can still be handed back in cash instead.
        var (sale2, _) = await CardSaleAsync();
        var lines2 = (await Refunds().FindSaleAsync(sale2.ReceiptNumber)).Lines;
        _bridge.Calls.Clear();
        var inCash = await Refunds().RefundAsync(new RefundRequest(sale2.SaleId, [new RefundLineRequest(lines2[0].SaleItemId, 1)], cash.Id, null));
        Assert.Null(inCash.CardLabel);
        Assert.Empty(_bridge.Calls);
    }

    [PostgresFact]
    public async Task An_account_payment_by_card_is_recorded_with_its_charge()
    {
        await EnableAsync();
        var (coke, _, _, card) = await FixturesAsync();
        await using (var db = DbFactory.CreateDbContext())
        {
            var account = await db.PaymentMethods.SingleAsync(m => m.Code == "ACCOUNT");
            var noa = await Customers().SaveCustomerAsync(new CustomerInput(0, null, "Noa", null, null, null, 50m, true));
            await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 3)], [new PaymentInput(account.Id, null)], noa.Id)); // owes 6.00

            var charge = await Cards().ChargeAsync(4.00m);
            await Assert.ThrowsAsync<PosException>(() => Customers().ReceivePaymentAsync(noa.Id, 5.00m, card.Id, default, charge.CardTransactionId));
            var result = await Customers().ReceivePaymentAsync(noa.Id, 4.00m, card.Id, default, charge.CardTransactionId);

            Assert.Equal((2.00m, "Visa ••1111"), (result.Account.Balance, result.CardLabel));
            Assert.Equal(charge.CardTransactionId,
                (await db.CustomerTransactions.SingleAsync(t => t.Type == CustomerTransactionType.Payment)).CardTransactionId);
            await Assert.ThrowsAsync<PosException>(() => Customers().ReceivePaymentAsync(noa.Id, 4.00m, card.Id, default, charge.CardTransactionId));
        }
        _clock.Ahead = TimeSpan.FromMinutes(10);
        Assert.Empty(await Cards().GetNeedingAttentionAsync());
    }

    [PostgresFact]
    public async Task The_whole_path_works_with_the_real_helper_program_in_simulator_mode()
    {
        var folder = Path.Combine(Path.GetTempPath(), "shmeshpos-bridge-" + Guid.NewGuid().ToString("N"));
        try
        {
            var real = new CardBridgeProcess(Options.Create(new CardOptions { BridgePath = CardBridgeProcessTests.BridgeExe(), BridgeTimeoutSeconds = 60 }),
                NullLogger<CardBridgeProcess>.Instance, folder);
            await EnableAsync(CardTerminalSettings.SimulatorDevice, allowSimulator: true);
            _keys.Clear(); // the simulator needs no key
            var cards = Cards(real, allowSimulator: true);
            var (coke, _, _, card) = await FixturesAsync();

            Assert.Contains("Simulator", await cards.TestAsync(new CardTerminalSettings(true, "Simulator"), null));

            var charge = await cards.ChargeAsync(4.00m);
            Assert.True(charge.IsSimulated);
            var sale = await Sales().CompleteSaleAsync(new CompleteSaleRequest([L(coke, 2)], [new PaymentInput(card.Id, null, null, charge.CardTransactionId)]));
            var receipt = string.Join("\n", ReceiptFormatter.Receipt(await Reports().GetReceiptAsync(sale.SaleId), new ReceiptSettings([], [])));
            Assert.Contains("Visa ****1111  Simulated", receipt);
            Assert.Contains("TEST - NO CARD WAS CHARGED", receipt);

            var declined = await Assert.ThrowsAsync<CardDeclinedException>(() => cards.ChargeAsync(3.01m));
            Assert.Contains("Declined (simulated)", declined.Message);

            // The simulator is refused as soon as it is no longer allowed on this register.
            await Assert.ThrowsAsync<CardDeclinedException>(() => Cards(real, allowSimulator: false).ChargeAsync(4.00m));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }
}
