namespace ShmeshPOS.ViewModels;

/// <summary>What the register shows while a card is being charged: on the sale's payment screen and on an account payment.</summary>
public static class CardWaitText
{
    /// <param name="onScreen">The card is typed or swiped on Cardknox's payment screen, which is open over the POS.</param>
    public static string For(decimal amount, bool onScreen) => onScreen
        ? $"CARD  {amount:C}\nType the card on Cardknox's screen, or swipe it.\nTo cancel, close that screen."
        : $"CARD  {amount:C}\nWaiting for the customer's card…";

    public static string Cancelling(bool onScreen) => onScreen
        ? "Cancelling…\nIf Cardknox's screen is still open, close it."
        : "Cancelling on the card terminal…";
}
