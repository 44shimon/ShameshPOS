using System;
using System.Globalization;
using System.Threading;

namespace ShmeshPOS.CardBridge
{
    /// <summary>
    /// Pretend terminal for trying the POS without hardware or a Cardknox account. Nothing is charged.
    /// The POS only allows it when Card:AllowSimulator is turned on in its settings file.
    /// Amounts ending in .01 are declined, .02 fail with an error, .03 wait 20 seconds (to try Cancel),
    /// .04 make this program exit without an answer and .05 answer "sent, but no answer came back" (both to
    /// try the "unknown outcome" path; .05 also does so for a refund or take-back of that amount).
    /// </summary>
    internal sealed class Simulator : IProcessor
    {
        private readonly ManualResetEventSlim _cancelled = new ManualResetEventSlim();

        public void Cancel() => _cancelled.Set();

        public BridgeResult Run(BridgeRequest request, Action<string> status)
        {
            switch (request.Op)
            {
                case "test":
                    return new BridgeResult { Result = "A", Status = "Approved", Error = "Simulator: no key or terminal is checked, and no card is ever charged." };
                case "refund":
                case "voidrefund":
                    Thread.Sleep(300);
                    return Cents(request) == 5 ? LostAnswer() : Approved(request, "Refund");
                case "sale":
                    break;
                default:
                    return BridgeResult.Failed("Unknown request: " + request.Op, failedToConnect: true);
            }

            var cents = Cents(request);
            status("SIMULATOR: present card");
            if (_cancelled.Wait(cents == 3 ? 20000 : 1200))
                return new BridgeResult { Result = "E", Status = "Error", Error = "Transaction cancelled", ErrorCode = "CANCEL" };

            switch (cents)
            {
                case 1:
                    return new BridgeResult { Result = "D", Status = "Declined", Error = "Declined (simulated)", ErrorCode = "01334", RefNum = NewRefNum() };
                case 2:
                    return new BridgeResult { Result = "E", Status = "Error", Error = "Gateway error (simulated)", ErrorCode = "99999" };
                case 4:
                    Environment.Exit(3);
                    break;
                case 5:
                    return LostAnswer();
            }

            status("SIMULATOR: approved");
            return Approved(request, "Sale");
        }

        private static int Cents(BridgeRequest request) => (int)(decimal.Remainder(Math.Abs(request.Amount), 1m) * 100m);

        private static BridgeResult LostAnswer() => BridgeResult.Unknown("The connection was lost after the request was sent (simulated).");

        private static BridgeResult Approved(BridgeRequest request, string what) => new BridgeResult
        {
            Result = "A",
            Status = "Approved",
            RefNum = NewRefNum(),
            AuthCode = "SIM" + new Random().Next(100, 999).ToString(CultureInfo.InvariantCulture),
            AuthAmount = request.Amount.ToString("0.00", CultureInfo.InvariantCulture),
            MaskedCard = "4xxxxxxxxxxx1111",
            CardType = "Visa",
            EntryMethod = "Simulated",
            Batch = "0",
            Details = "Simulated " + what + ": no card was charged.",
        };

        private static string NewRefNum() =>
            (9000000000L + (DateTime.UtcNow.Ticks / 10000 % 1000000000L)).ToString(CultureInfo.InvariantCulture);
    }
}
