namespace ShmeshPOS.Models;

public enum CardTransactionKind
{
    /// <summary>A card was charged on the terminal.</summary>
    Sale,

    /// <summary>Money sent back to the card of an earlier charge (a return).</summary>
    Refund,

    /// <summary>An earlier charge taken back in full because the sale did not go through.</summary>
    Void,
}

public enum CardTransactionStatus
{
    /// <summary>Sent to the terminal; no answer recorded yet. A row left like this means the POS stopped mid-way.</summary>
    Pending,
    Approved,
    Declined,

    /// <summary>Answered with an error (cancelled, terminal not connected, key refused …): nothing was charged.</summary>
    Failed,

    /// <summary>No answer came back, so the card may or may not have been charged. Needs checking with Cardknox.</summary>
    Unknown,
}

/// <summary>
/// Everything sent to the card terminal, written before it is sent and completed when the answer arrives, in
/// its own database transaction. A charge is therefore on record even if the sale it was meant for is never
/// saved; such "unattached" charges are listed in Administration → Settings so they can be taken back.
/// No card number is ever stored: only the masked number the gateway returns.
/// </summary>
public class CardTransaction
{
    public long Id { get; set; }

    public CardTransactionKind Kind { get; set; }
    public CardTransactionStatus Status { get; set; }

    /// <summary>Amount asked for.</summary>
    public decimal Amount { get; set; }

    /// <summary>Amount the gateway approved; null unless approved.</summary>
    public decimal? ApprovedAmount { get; set; }

    /// <summary>Our own unique number for this attempt, sent to the gateway as the invoice.</summary>
    public required string Invoice { get; set; }

    /// <summary>The gateway's reference number: what a later refund or void refers to.</summary>
    public string? RefNum { get; set; }
    public string? AuthCode { get; set; }
    public string? CardType { get; set; }

    /// <summary>Masked card number as returned by the gateway, e.g. 4xxxxxxxxxxx1111.</summary>
    public string? MaskedCard { get; set; }
    public string? EntryMethod { get; set; }
    public string? Batch { get; set; }

    /// <summary>Decline reason or error text.</summary>
    public string? Message { get; set; }

    /// <summary>Extra receipt text from the terminal (chip card details), kept as received.</summary>
    public string? Details { get; set; }

    /// <summary>For a refund or void: the charge it takes back.</summary>
    public long? OriginalId { get; set; }
    public CardTransaction? Original { get; set; }

    /// <summary>On a charge: when it was taken back in full.</summary>
    public DateTime? VoidedAt { get; set; }

    /// <summary>Made with the built-in simulator: no card was involved.</summary>
    public bool IsSimulated { get; set; }

    public required string TerminalName { get; set; }

    public int UserId { get; set; }
    public User? User { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }

    /// <summary>An administrator looked into this problem transaction and dismissed it from the list.</summary>
    public DateTime? ReviewedAt { get; set; }
    public int? ReviewedById { get; set; }

    /// <summary>Last four digits of the card, or "" when unknown.</summary>
    public string Last4 => LastFour(MaskedCard);

    /// <summary>"Visa ••1111", for screens and receipts.</summary>
    public string CardLabel => Label(CardType, MaskedCard);

    public static string LastFour(string? maskedCard)
    {
        var digits = new string((maskedCard ?? "").Where(char.IsDigit).ToArray());
        return digits.Length >= 4 && (maskedCard ?? "").Length > 4 ? digits[^4..] : "";
    }

    public static string Label(string? cardType, string? maskedCard)
    {
        var last4 = LastFour(maskedCard);
        var type = string.IsNullOrWhiteSpace(cardType) ? "Card" : cardType.Trim();
        return last4.Length == 0 ? type : $"{type} ••{last4}";
    }
}
