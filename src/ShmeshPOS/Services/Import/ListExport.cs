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
    /// <summary>
    /// A heading that ends with this is information only: the import never reads that column
    /// (see <see cref="ColumnMap"/>).
    /// </summary>
    public const string NotImportedMark = "(not imported)";

    public static string ProductsCsv(IEnumerable<Product> products)
    {
        var csv = new StringBuilder();
        Row(csv, "Name", "Category", "Price", "Tax Rate", "Code", "SKU", "Barcode", "Active", "Button Order");
        foreach (var p in products)
        {
            Row(csv, Cell(p.Name), Cell(p.Category?.Name), Money(p.Price), Percent(p.TaxRate),
                TextCell(p.Code), TextCell(p.Sku), TextCell(p.Barcode), YesNo(p.IsActive), p.SortOrder.ToString(CultureInfo.InvariantCulture));
        }
        return csv.ToString();
    }

    public static string CustomersCsv(IEnumerable<Customer> customers)
    {
        var csv = new StringBuilder();
        // The balance is there to read, not to bring back: under a heading the import took as "Balance", a row whose
        // account number no longer matched would become a new customer owing the same amount again.
        Row(csv, "Account Number", "Name", "Phone", "Address", "Email", "Credit Limit", $"Balance {NotImportedMark}", "Notes", "Active");
        foreach (var c in customers)
        {
            // A blank credit limit means "store default", and the import leaves blank cells alone.
            Row(csv, TextCell(c.AccountNumber), Cell(c.Name), TextCell(c.Phone), Cell(c.Address), Cell(c.Email),
                c.CreditLimit is { } limit ? Money(limit) : "", Money(c.Balance), Cell(c.Notes), YesNo(c.IsActive));
        }
        return csv.ToString();
    }

    private static string Money(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>
    /// Always with the % sign: the import reads a bare number below 1 as a fraction (how Excel stores a percentage),
    /// so a rate of 0.5% written as "0.5" would come back as 50%. And as text: Excel shows a percentage with two
    /// decimals and saves what it shows, so a bare 8.875% would come back as 8.88%.
    /// </summary>
    private static string Percent(decimal rate) => TextCell((rate * 100m).ToString("0.###", CultureInfo.InvariantCulture) + "%");

    private static string YesNo(bool value) => value ? "yes" : "no";

    /// <summary>Each cell is already in its CSV form: from <see cref="Cell"/>, <see cref="TextCell"/> or a plain number or word.</summary>
    private static void Row(StringBuilder csv, params string[] cells)
    {
        csv.AppendJoin(',', cells).Append("\r\n");
    }

    private static string Cell(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        text = GuardFormula(text);
        return text.IndexOfAny([',', '"', '\r', '\n']) >= 0 || text != text.Trim()
            ? Quote(text)
            : text;
    }

    /// <summary>
    /// Codes, barcodes, account and phone numbers, and tax rates. Excel reads a bare 049000000443 as a number: the
    /// leading zero goes and a 13-digit barcode is saved as 4.00638E+12. Written as ="049000000443" it stays text in
    /// Excel, and Excel saves it as the plain text again. The import takes the wrapping off (see <see cref="ColumnMap"/>).
    /// </summary>
    private static string TextCell(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return Quote("=\"" + GuardFormula(text).Replace("\"", "\"\"") + "\"");
    }

    // Excel runs a cell starting with = + - @ as a formula. Names and notes come from people (and imports),
    // so such a cell is written as plain text with a leading apostrophe.
    private static string GuardFormula(string text) =>
        text[0] is '=' or '+' or '@' || (text[0] == '-' && !decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
            ? "'" + text
            : text;

    private static string Quote(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";
}
