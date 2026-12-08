using System.Globalization;
using System.Text;
using ShmeshPOS.Models;

namespace ShmeshPOS.Services.Import;

/// <summary>
/// Writes products and customers as CSV with the headings the import understands, so a list can be saved,
/// edited in Excel and imported back to update many records at once.
/// </summary>
public static class ListExport
{
    public static string ProductsCsv(IEnumerable<Product> products)
    {
        var csv = new StringBuilder();
        Row(csv, "Name", "Category", "Price", "Tax Rate", "Code", "SKU", "Barcode", "Active", "Button Order");
        foreach (var p in products)
        {
            Row(csv, p.Name, p.Category?.Name, Money(p.Price), (p.TaxRate * 100m).ToString("0.###", CultureInfo.InvariantCulture),
                p.Code, p.Sku, p.Barcode, YesNo(p.IsActive), p.SortOrder.ToString(CultureInfo.InvariantCulture));
        }
        return csv.ToString();
    }

    public static string CustomersCsv(IEnumerable<Customer> customers)
    {
        var csv = new StringBuilder();
        Row(csv, "Account Number", "Name", "Phone", "Address", "Email", "Credit Limit", "Balance", "Notes", "Active");
        foreach (var c in customers)
        {
            // A blank credit limit means "store default", and the import leaves blank cells alone.
            Row(csv, c.AccountNumber, c.Name, c.Phone, c.Address, c.Email, c.CreditLimit is { } limit ? Money(limit) : null,
                Money(c.Balance), c.Notes, YesNo(c.IsActive));
        }
        return csv.ToString();
    }

    private static string Money(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    private static string YesNo(bool value) => value ? "yes" : "no";

    private static void Row(StringBuilder csv, params string?[] cells)
    {
        csv.AppendJoin(',', cells.Select(Cell)).Append("\r\n");
    }

    private static string Cell(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        // Excel runs a cell starting with = + - @ as a formula. Names and notes come from people (and imports),
        // so such a cell is written as plain text with a leading apostrophe.
        if (text[0] is '=' or '+' or '@' || (text[0] == '-' && !decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out _)))
            text = "'" + text;
        return text.IndexOfAny([',', '"', '\r', '\n']) >= 0 || text != text.Trim()
            ? "\"" + text.Replace("\"", "\"\"") + "\""
            : text;
    }
}
