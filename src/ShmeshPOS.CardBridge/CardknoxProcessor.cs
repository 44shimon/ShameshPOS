using System;
using System.Threading;
#if CARDKNOX_SDK
using System.Drawing;
using System.Windows.Forms;
using CardknoxRequest = PaymentEngine.xTransaction.Request;
using CardknoxResponse = PaymentEngine.xTransaction.Response;
#endif

namespace ShmeshPOS.CardBridge
{
    /// <summary>
    /// Runs one request through the Cardknox (Sola) Payment Engine SDK.
    ///
    /// sale        cc:sale on the card terminal (ProcessOutOfScope: the SDK and the terminal handle the card;
    ///             no card number ever reaches the POS).
    /// refund      cc:refund of part of an earlier sale, by its reference number (gateway only, no terminal).
    /// voidrefund  cc:voidrefund of a whole earlier sale: a void if it has not settled yet, otherwise a refund.
    /// test        checks the key with Cardknox and shows a message on the terminal. Charges nothing.
    /// check       loads the SDK only; contacts nobody.
    /// </summary>
    internal sealed class CardknoxProcessor : IProcessor
    {
#if CARDKNOX_SDK
        /// <summary>Gateway API version the SDK samples use.</summary>
        private const string ApiVersion = "4.5.8";

        private volatile CardknoxRequest _active;
        private volatile bool _cancelRequested;

        /// <summary>
        /// Set just before the SDK is asked to charge or refund. From then on, anything other than an answer
        /// (an exception, nothing at all) means the outcome is not known.
        /// </summary>
        private volatile bool _sent;

        public void Cancel()
        {
            _cancelRequested = true;
            try
            {
                _active?.Cancel("Cancelled at the register");
            }
            catch
            {
                // Nothing in progress to cancel, or the SDK refused: the transaction ends by itself.
            }
        }

        public BridgeResult Run(BridgeRequest request, Action<string> status)
        {
            // The SDK is built for Windows Forms programs: give it a UI thread with a message loop, as its own
            // PaymentForm has, and run the request from inside that loop.
            BridgeResult result = null;
            Application.EnableVisualStyles();
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
            SynchronizationContext.Current.Post(_ =>
            {
                try
                {
                    result = Execute(request, status);
                }
                catch (Exception ex)
                {
                    // Before the request went to the SDK nothing can have happened. Afterwards an exception does
                    // not say whether the gateway was reached, so the card may have been charged or refunded.
                    result = _sent ? BridgeResult.Unknown(Describe(ex)) : BridgeResult.Failed(Describe(ex), failedToConnect: true);
                }
                finally
                {
                    Application.ExitThread();
                }
            }, null);
            Application.Run();
            const string stopped = "The card program stopped before the transaction finished.";
            return result ?? (_sent ? BridgeResult.Unknown(stopped) : BridgeResult.Failed(stopped, failedToConnect: true));
        }

        private BridgeResult Execute(BridgeRequest r, Action<string> status)
        {
            if (r.Op == "check")
            {
                // Loads the SDK without contacting Cardknox or the terminal: proves the files are all there.
                var probe = new CardknoxRequest { xSoftwareName = r.SoftwareName };
                return new BridgeResult
                {
                    Result = "A",
                    Status = "Approved",
                    Error = "Cardknox SDK " + probe.GetType().Assembly.GetName().Version + " loaded.",
                };
            }

            if (string.IsNullOrWhiteSpace(r.Key))
                return BridgeResult.Failed("No Cardknox key was given.", failedToConnect: true);

            var request = new CardknoxRequest
            {
                xKey = r.Key,
                xVersion = ApiVersion,
                xSoftwareName = r.SoftwareName,
                xSoftwareVersion = r.SoftwareVersion,
            };
            _active = request;

            switch (r.Op)
            {
                case "sale":
                    if (r.Amount <= 0) return BridgeResult.Failed("The amount must be above zero.", failedToConnect: true);
                    request.xCommand = "cc:sale";
                    request.xAmount = r.Amount;
                    request.xInvoice = r.Invoice;
                    ConfigureDevice(request, r);
                    request.EnableDeviceInsertSwipeTap = true;
                    // Cards are only ever read by the terminal, never typed on this computer.
                    request.EnableKeyedEntry = false;
                    request.EnableSilentMode = !r.ShowWindow;
                    request.KeepTopMost = r.ShowWindow;
                    request.ExitFormIfApproved = true;
                    request.ExitFormIfNotApproved = true;
                    request.ExitFormOnDeviceError = true;
                    if (r.TimeoutMs > 0)
                    {
                        request.Settings.Device_Timeout = r.TimeoutMs;
                        request.Form_Timeout = r.TimeoutMs;
                    }
                    Action<string, Color> listener = (text, _) => status(text);
                    request.Listener_TransactionStatus = listener;
                    request.Listener_DeviceStatus = listener;
                    if (_cancelRequested) return BridgeResult.Failed("Transaction cancelled", failedToConnect: true);
                    _sent = true;
                    return Map(request.ProcessOutOfScope());

                case "refund":
                    if (r.Amount <= 0 || r.RefNum <= 0) return BridgeResult.Failed("A refund needs an amount and a reference number.", failedToConnect: true);
                    request.xCommand = "cc:refund";
                    request.xRefNum = r.RefNum;
                    request.xAmount = r.Amount;
                    request.xInvoice = r.Invoice;
                    _sent = true;
                    return Map(request.Process());

                case "voidrefund":
                    if (r.RefNum <= 0) return BridgeResult.Failed("A reference number is needed.", failedToConnect: true);
                    request.xCommand = "cc:voidrefund";
                    request.xRefNum = r.RefNum;
                    _sent = true;
                    return Map(request.Process());

                case "test":
                    return Test(request, r);

                default:
                    return BridgeResult.Failed("Unknown request: " + r.Op, failedToConnect: true);
            }
        }

        private static BridgeResult Test(CardknoxRequest request, BridgeRequest r)
        {
            if (!request.ValidateKey())
                return BridgeResult.Failed("Cardknox did not accept the key. Check that it was typed in full.");

            ConfigureDevice(request, r);
            bool shown;
            try
            {
                shown = request.Device_TryShowMessage("Shmesh POS", "Terminal test", "Connected", "");
                if (shown)
                {
                    Thread.Sleep(2500);
                    request.Device_TryShowWelcomeScreen();
                }
            }
            finally
            {
                try { request.Device_CloseConnection(); } catch { /* not connected */ }
            }

            return shown
                ? new BridgeResult { Result = "A", Status = "Approved", Error = "The key was accepted and the terminal showed the test message." }
                : BridgeResult.Failed("The key was accepted, but the terminal did not answer. Check the model, the cable and the connection settings.");
        }

        private static void ConfigureDevice(CardknoxRequest request, BridgeRequest r)
        {
            if (string.IsNullOrWhiteSpace(r.Device))
                throw new InvalidOperationException("No card terminal model is set.");

            switch (r.Connection)
            {
                case "com":
                    request.Device_Set(r.Device, r.ComPort, string.IsNullOrWhiteSpace(r.Baud) ? "115200" : r.Baud, "N", "8");
                    break;
                case "ip":
                    request.Device_Set(r.Device, r.Ip, string.IsNullOrWhiteSpace(r.Port) ? "9001" : r.Port);
                    break;
                default:
                    // The SDK finds the terminal itself (as Cardknox's own PaymentForm does when no port is set).
                    request.Settings.Device_Name = r.Device;
                    break;
            }
        }

        private static BridgeResult Map(CardknoxResponse response)
        {
            if (response == null)
                return BridgeResult.Unknown("The card terminal gave no answer.");

            var result = (response.xResult ?? "").Trim().ToUpperInvariant();
            return new BridgeResult
            {
                Result = result == "A" || result == "D" ? result : "E",
                Status = response.xStatus,
                Error = response.xError,
                ErrorCode = response.xErrorCode,
                RefNum = response.xRefNum,
                AuthCode = response.xAuthCode,
                AuthAmount = response.xAuthAmount,
                MaskedCard = response.xMaskedCardNumber,
                CardType = response.xCardType,
                EntryMethod = response.xEntryMethod,
                IsDebit = response.xIsDebit,
                Batch = response.xBatch,
                Details = JoinNonEmpty(response.xReceiptBody1, response.xReceiptBody2_CVM, response.xReceiptBody3),
                FailedToConnect = response.xFailedToConnect,
            };
        }

        private static string JoinNonEmpty(params string[] parts)
        {
            var text = string.Join("\n", Array.FindAll(parts, p => !string.IsNullOrWhiteSpace(p))).Trim();
            return text.Length == 0 ? null : text;
        }

        private static string Describe(Exception ex)
        {
            var inner = ex.GetBaseException();
            return string.IsNullOrWhiteSpace(inner.Message) ? inner.GetType().Name : inner.Message;
        }
#else
        public void Cancel()
        {
        }

        public BridgeResult Run(BridgeRequest request, Action<string> status) =>
            BridgeResult.Failed(
                "This copy of Shmesh POS was built without the Cardknox SDK, so it cannot use a card terminal. " +
                "Put the SDK files in vendor\\cardknox and build again (see README, Card terminal).",
                failedToConnect: true);
#endif
    }
}
