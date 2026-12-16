using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShmeshPOS.Infrastructure;

namespace ShmeshPOS.Services;

/// <summary>One request for the card helper program. See the CardBridge project for what each operation does.</summary>
/// <param name="Op">sale | refund | voidrefund | test | check</param>
public sealed record CardBridgeCall(
    string Op, CardTerminalSettings Terminal, string? Key, decimal? Amount = null, string? Invoice = null, string? RefNum = null);

/// <param name="Result">A approved, D declined, E error.</param>
/// <param name="FailedToConnect">The gateway was never reached: nothing was charged or refunded.</param>
/// <param name="OutcomeUnknown">
/// The helper sent the request and got no answer (the SDK failed part-way), so the card may have been charged
/// or refunded. Only meaningful on an error result.
/// </param>
public sealed record CardBridgeResponse(
    string Result, string? Error = null, string? ErrorCode = null, string? RefNum = null, string? AuthCode = null,
    string? AuthAmount = null, string? MaskedCard = null, string? CardType = null, string? EntryMethod = null,
    string? Batch = null, string? Details = null, bool FailedToConnect = false, bool OutcomeUnknown = false)
{
    public bool IsApproved => Result == "A";
    public bool IsDeclined => Result == "D";

    /// <summary>Not an answer at all: nobody knows whether the money moved.</summary>
    public bool IsUnknown => !IsApproved && !IsDeclined && OutcomeUnknown;
}

/// <summary>The helper program gave no answer.</summary>
/// <param name="outcomeUnknown">
/// True when the request may have reached the terminal or the gateway (the helper started, then crashed or
/// hung), so a charge or refund may have gone through. False when it certainly did not (the helper never started).
/// </param>
public class CardBridgeException(string message, bool outcomeUnknown, Exception? inner = null) : Exception(message, inner)
{
    public bool OutcomeUnknown { get; } = outcomeUnknown;
}

public interface ICardBridge
{
    /// <summary>
    /// Runs one request and waits for its answer. <paramref name="cancelOnTerminal"/> asks the terminal to stop
    /// waiting for a card; it does not end the wait here, because the answer (cancelled, or approved after all)
    /// still has to come from the terminal.
    /// </summary>
    Task<CardBridgeResponse> RunAsync(CardBridgeCall call, IProgress<string>? status = null, CancellationToken cancelOnTerminal = default);
}

/// <summary>
/// Starts CardBridge\ShmeshPOS.CardBridge.exe for one request: the request goes in as one JSON line on its
/// standard input (so the key is never on a command line), status lines and the result come back on its
/// standard output.
/// </summary>
/// <param name="workDirectory">
/// A folder the helper may write in (the SDK keeps logs and a settings cache there); Program Files is read-only
/// for ordinary Windows accounts.
/// </param>
public class CardBridgeProcess(IOptions<CardOptions> options, ILogger<CardBridgeProcess> logger, string workDirectory) : ICardBridge
{
    public const string Marker = "@@POS ";

    /// <summary>
    /// How long Cardknox's payment screen stays open by default. Typing a card (or reading one out on the phone)
    /// takes longer than a tap on a terminal.
    /// </summary>
    public const int ScreenTimeoutSeconds = 240;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    public string BridgePath => string.IsNullOrWhiteSpace(options.Value.BridgePath)
        ? Path.Combine(AppContext.BaseDirectory, "CardBridge", "ShmeshPOS.CardBridge.exe")
        : options.Value.BridgePath;

    public async Task<CardBridgeResponse> RunAsync(CardBridgeCall call, IProgress<string>? status = null, CancellationToken cancelOnTerminal = default)
    {
        var path = BridgePath;
        if (!File.Exists(path))
            throw new CardBridgeException("The card terminal program is not installed on this register. Install Shmesh POS again.", outcomeUnknown: false);

        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = WorkingDirectory(path),
        };

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("Process.Start returned nothing.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not start the card terminal program {Path}", path);
            throw new CardBridgeException("The card terminal program could not be started. See the log.", outcomeUnknown: false, ex);
        }

        using (process)
        {
            // Cardknox's payment screen must take the keyboard from the POS: a USB swiper types the card into
            // whichever window has it. Windows lets the helper come to the front only if the POS allows it.
            if (call is { Op: "sale", Terminal.IsScreen: true })
                AllowSetForegroundWindow(process.Id);

            var errors = new StringBuilder();
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is { Length: > 0 } line && errors.Length < 4000) errors.AppendLine(line);
            };
            process.BeginErrorReadLine();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(30, options.Value.BridgeTimeoutSeconds)));
            var stdinGate = new object();
            try
            {
                await process.StandardInput.WriteLineAsync(Serialize(call));
                await process.StandardInput.FlushAsync(timeout.Token);

                // Standard input stays open: a "cancel" line can follow while the customer is at the terminal.
                await using var cancelRegistration = cancelOnTerminal.Register(() =>
                {
                    lock (stdinGate)
                    {
                        try
                        {
                            process.StandardInput.WriteLine("cancel");
                            process.StandardInput.Flush();
                        }
                        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
                        {
                            // Already finished.
                        }
                    }
                });

                CardBridgeResponse? response = null;
                while (response is null && await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
                {
                    if (!line.StartsWith(Marker, StringComparison.Ordinal)) continue; // something a library printed
                    using var json = JsonDocument.Parse(line[Marker.Length..]);
                    var root = json.RootElement;
                    switch (Text(root, "event"))
                    {
                        case "status" when Text(root, "text") is { Length: > 0 } text:
                            status?.Report(text);
                            break;
                        case "result":
                            response = ToResponse(root);
                            break;
                    }
                }

                if (response is null)
                {
                    await WaitForExitAsync(process, TimeSpan.FromSeconds(5));
                    logger.LogError("The card terminal program ended without an answer for {Op} (exit code {ExitCode}): {Errors}",
                        call.Op, process.HasExited ? process.ExitCode : null, errors.ToString().Trim());
                    throw new CardBridgeException("The card terminal program stopped without an answer.", outcomeUnknown: true);
                }

                lock (stdinGate)
                {
                    try { process.StandardInput.Close(); } catch (IOException) { }
                }
                if (!await WaitForExitAsync(process, TimeSpan.FromSeconds(10)))
                    Kill(process);
                return response;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                Kill(process);
                logger.LogError("The card terminal program did not answer {Op} within {Seconds} s and was stopped", call.Op, options.Value.BridgeTimeoutSeconds);
                throw new CardBridgeException("The card terminal did not answer in time.", outcomeUnknown: true);
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
            {
                Kill(process);
                logger.LogError(ex, "Talking to the card terminal program failed during {Op}: {Errors}", call.Op, errors.ToString().Trim());
                throw new CardBridgeException("The card terminal program failed. See the log.", outcomeUnknown: true, ex);
            }
        }
    }

    private string WorkingDirectory(string bridgePath)
    {
        try
        {
            Directory.CreateDirectory(workDirectory);
            return workDirectory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not create the card terminal work folder; using the program folder");
            return Path.GetDirectoryName(bridgePath)!;
        }
    }

    private string Serialize(CardBridgeCall call)
    {
        var t = call.Terminal;
        return JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["op"] = call.Op,
            ["key"] = call.Key,
            ["softwareName"] = "Shmesh POS",
            ["softwareVersion"] = typeof(CardBridgeProcess).Assembly.GetName().Version?.ToString(3) ?? "0",
            ["amount"] = call.Amount?.ToString("0.00", CultureInfo.InvariantCulture),
            ["invoice"] = call.Invoice,
            ["refNum"] = call.RefNum,
            ["device"] = t.Device,
            ["connection"] = t.Connection switch { CardConnection.Com => "com", CardConnection.Network => "ip", _ => "auto" },
            ["comPort"] = t.ComPort,
            ["baud"] = t.Baud.Length > 0 ? t.Baud : CardTerminalSettings.DefaultBaud,
            ["ip"] = t.IpAddress,
            ["port"] = t.Port.Length > 0 ? t.Port : CardTerminalSettings.DefaultNetworkPort,
            ["timeoutMs"] = (TimeoutSeconds(t, options.Value) * 1000).ToString(CultureInfo.InvariantCulture),
            ["showWindow"] = t.ShowVendorWindow ? "true" : "false",
        });
    }

    /// <summary>
    /// How long the terminal, or Cardknox's payment screen, waits for a card. The screen gets longer, but always
    /// ends before the POS gives up on the helper program, so that an idle screen is a plain "not charged" and
    /// not an unknown outcome.
    /// </summary>
    internal static int TimeoutSeconds(CardTerminalSettings terminal, CardOptions options)
    {
        var seconds = Math.Clamp(options.TerminalTimeoutSeconds, 30, 600);
        if (!terminal.IsScreen) return seconds;
        var helperLimit = Math.Max(30, options.BridgeTimeoutSeconds);
        return Math.Clamp(Math.Max(seconds, ScreenTimeoutSeconds), 30, Math.Max(30, helperLimit - 30));
    }

    private static CardBridgeResponse ToResponse(JsonElement root) => new(
        Text(root, "result") is "A" or "D" ? Text(root, "result")! : "E",
        Text(root, "error"), Text(root, "errorCode"), Text(root, "refNum"), Text(root, "authCode"), Text(root, "authAmount"),
        Text(root, "maskedCard"), Text(root, "cardType"), Text(root, "entryMethod"), Text(root, "batch"), Text(root, "details"),
        root.TryGetProperty("failedToConnect", out var failed) && failed.ValueKind == JsonValueKind.True,
        root.TryGetProperty("outcomeUnknown", out var unknown) && unknown.ValueKind == JsonValueKind.True);

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan wait)
    {
        using var cts = new CancellationTokenSource(wait);
        try
        {
            await process.WaitForExitAsync(cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private void Kill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            logger.LogWarning(ex, "Could not stop the card terminal program");
        }
    }
}
