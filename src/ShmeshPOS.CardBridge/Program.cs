using System;
using System.IO;
using System.Text;
using System.Threading;

namespace ShmeshPOS.CardBridge
{
    internal static class Program
    {
        [STAThread]
        private static int Main()
        {
            var utf8 = new UTF8Encoding(false);
            var input = new StreamReader(Console.OpenStandardInput(), utf8);
            var channel = new Channel(new StreamWriter(Console.OpenStandardOutput(), utf8));

            try
            {
                var line = input.ReadLine();
                if (string.IsNullOrWhiteSpace(line))
                {
                    channel.Result(BridgeResult.Failed("No request was received.", failedToConnect: true));
                    return 2;
                }

                var request = BridgeRequest.Parse(line);
                IProcessor processor = request.IsSimulator ? new Simulator() : new CardknoxProcessor();

                // The POS keeps standard input open; a later "cancel" line asks to stop the transaction in progress.
                var listener = new Thread(() =>
                {
                    try
                    {
                        string next;
                        while ((next = input.ReadLine()) != null)
                            if (next.Trim() == "cancel") processor.Cancel();
                    }
                    catch
                    {
                        // The POS went away; the transaction carries on to its own end.
                    }
                }) { IsBackground = true, Name = "cancel listener" };
                listener.Start();

                channel.Result(processor.Run(request, channel.Status));
                return 0;
            }
            catch (Exception ex)
            {
                // Reached only before anything was sent to the terminal or the gateway (bad request, start-up failure).
                channel.Result(BridgeResult.Failed("The card program could not start the transaction: " + ex.Message, failedToConnect: true));
                return 1;
            }
        }
    }
}
