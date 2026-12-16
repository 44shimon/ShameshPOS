namespace ShmeshPOS.Models;

public class Payment
{
    public long Id { get; set; }

    public long SaleId { get; set; }
    public Sale? Sale { get; set; }

    public int PaymentMethodId { get; set; }
    public PaymentMethod? PaymentMethod { get; set; }

    /// <summary>Amount applied to the sale. A sale paid in parts (e.g. cash and card) has one payment per part.</summary>
    public decimal Amount { get; set; }

    /// <summary>Cash handed over by the customer. Only set for cash payments.</summary>
    public decimal? CashReceived { get; set; }

    /// <summary>Change returned to the customer. Only set for cash payments.</summary>
    public decimal? ChangeGiven { get; set; }

    /// <summary>The charge on the card terminal that this payment is, when the card was taken through the POS.</summary>
    public long? CardTransactionId { get; set; }
    public CardTransaction? CardTransaction { get; set; }

    public DateTime CreatedAt { get; set; }
}
