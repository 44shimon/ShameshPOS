using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Web.Script.Serialization;

namespace ShmeshPOS.CardBridge
{
    /// <summary>
    /// One request, read as a single JSON line from standard input. The Cardknox key travels here and nowhere
    /// else: never on the command line (visible to other programs) and never in a file or log.
    /// </summary>
    internal sealed class BridgeRequest
    {
        /// <summary>sale | refund | voidrefund | test</summary>
        public string Op;
        public string Key;
        public string SoftwareName;
        public string SoftwareVersion;
        public decimal Amount;
        public string Invoice;
        public long RefNum;

        /// <summary>SDK device name, e.g. Verifone_P400.4, or "Simulator".</summary>
        public string Device;

        /// <summary>auto | com | ip</summary>
        public string Connection;
        public string ComPort;
        public string Baud;
        public string Ip;
        public string Port;
        public int TimeoutMs;

        /// <summary>Show Cardknox's own window while the card is read (troubleshooting) instead of running silently.</summary>
        public bool ShowWindow;

        public bool IsSimulator => string.Equals(Device, "Simulator", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// No terminal: the card is typed into Cardknox's own payment window on this computer, or swiped on a
        /// USB (keyboard) swiper while that window is open.
        /// </summary>
        public bool IsScreen => string.Equals(Device, "PaymentScreen", StringComparison.OrdinalIgnoreCase);

        public static BridgeRequest Parse(string json)
        {
            var map = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json)
                      ?? throw new FormatException("The request is empty.");
            string Text(string name) => map.TryGetValue(name, out var v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;

            var request = new BridgeRequest
            {
                Op = (Text("op") ?? "").ToLowerInvariant(),
                Key = Text("key"),
                SoftwareName = Text("softwareName") ?? "Shmesh POS",
                SoftwareVersion = Text("softwareVersion") ?? "0",
                Invoice = Text("invoice"),
                Device = Text("device"),
                Connection = (Text("connection") ?? "auto").ToLowerInvariant(),
                ComPort = Text("comPort"),
                Baud = Text("baud"),
                Ip = Text("ip"),
                Port = Text("port"),
                ShowWindow = string.Equals(Text("showWindow"), "true", StringComparison.OrdinalIgnoreCase),
            };
            if (Text("amount") is { Length: > 0 } amount)
                request.Amount = decimal.Parse(amount, NumberStyles.Number, CultureInfo.InvariantCulture);
            if (Text("refNum") is { Length: > 0 } refNum)
                request.RefNum = long.Parse(refNum, NumberStyles.None, CultureInfo.InvariantCulture);
            if (Text("timeoutMs") is { Length: > 0 } timeout)
                request.TimeoutMs = int.Parse(timeout, NumberStyles.None, CultureInfo.InvariantCulture);
            return request;
        }
    }

    /// <summary>The answer. Result is A (approved), D (declined) or E (error), as the gateway reports it.</summary>
    internal sealed class BridgeResult
    {
        public string Result = "E";
        public string Status;
        public string Error;
        public string ErrorCode;
        public string RefNum;
        public string AuthCode;
        public string AuthAmount;
        public string MaskedCard;
        public string CardType;
        public string EntryMethod;
        public bool IsDebit;
        public string Batch;
        public string Details;

        /// <summary>The gateway was never reached, so nothing was charged or refunded.</summary>
        public bool FailedToConnect;

        /// <summary>
        /// The request was sent and no answer came back, so it is not known whether the card was charged or
        /// refunded. The POS records this as "unknown" and never tells the cashier "not charged".
        /// </summary>
        public bool OutcomeUnknown;

        public static BridgeResult Failed(string message, bool failedToConnect = false) =>
            new BridgeResult { Result = "E", Status = "Error", Error = message, FailedToConnect = failedToConnect };

        public static BridgeResult Unknown(string message) =>
            new BridgeResult { Result = "E", Status = "Error", Error = message, OutcomeUnknown = true };

        public Dictionary<string, object> ToMap() => new Dictionary<string, object>
        {
            ["event"] = "result",
            ["result"] = Result,
            ["status"] = Status,
            ["error"] = Error,
            ["errorCode"] = ErrorCode,
            ["refNum"] = RefNum,
            ["authCode"] = AuthCode,
            ["authAmount"] = AuthAmount,
            ["maskedCard"] = MaskedCard,
            ["cardType"] = CardType,
            ["entryMethod"] = EntryMethod,
            ["isDebit"] = IsDebit,
            ["batch"] = Batch,
            ["details"] = Details,
            ["failedToConnect"] = FailedToConnect,
            ["outcomeUnknown"] = OutcomeUnknown,
        };
    }

    /// <summary>
    /// Writes protocol lines to standard output. Every line starts with a marker so anything else a library
    /// prints there is ignored by the POS.
    /// </summary>
    internal sealed class Channel
    {
        public const string Marker = "@@POS ";

        private readonly TextWriter _out;
        private readonly object _gate = new object();
        private string _lastStatus;

        public Channel(TextWriter output) => _out = output;

        public void Status(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            text = text.Trim();
            lock (_gate)
            {
                if (text == _lastStatus) return;
                _lastStatus = text;
                Write(new Dictionary<string, object> { ["event"] = "status", ["text"] = text });
            }
        }

        public void Result(BridgeResult result)
        {
            lock (_gate) Write(result.ToMap());
        }

        private void Write(Dictionary<string, object> map)
        {
            _out.WriteLine(Marker + new JavaScriptSerializer().Serialize(map));
            _out.Flush();
        }
    }

    internal interface IProcessor
    {
        BridgeResult Run(BridgeRequest request, Action<string> status);

        /// <summary>Asks for the transaction in progress to be cancelled. The outcome still comes from <see cref="Run"/>.</summary>
        void Cancel();
    }
}
