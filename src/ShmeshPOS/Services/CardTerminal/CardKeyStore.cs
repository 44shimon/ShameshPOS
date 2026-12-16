using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ShmeshPOS.Services;

/// <summary>
/// Keeps this register's Cardknox key. The key is what lets a program charge and refund cards on the store's
/// merchant account, so it is kept out of the database (which is backed up and copied around) and out of the
/// log, and is never shown again after it is saved.
/// </summary>
public interface ICardKeyStore
{
    bool HasKey { get; }

    /// <summary>The last characters of the saved key, to recognise which key it is; null when none is saved.</summary>
    string? Hint { get; }

    /// <summary>The key itself, for the card program only. Null when none is saved or it cannot be read.</summary>
    string? Load();

    void Save(string key);
    void Clear();
}

/// <summary>
/// The key in a file in the Windows profile of the account that runs the POS (%LocalAppData%\ShmeshPOS\card),
/// encrypted with Windows data protection for that account. Another Windows account on the same computer can
/// neither read the folder nor decrypt the file, and cannot put a different key in its place; copied to another
/// computer the file is useless. The price: if the POS is run under a second Windows account on this computer,
/// the key has to be entered once for that account too.
/// </summary>
public class DpapiCardKeyStore(string directory) : ICardKeyStore
{
    public const string FileName = "card-terminal.key";

    // Ties the encrypted file to this purpose; it is not a secret.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ShmeshPOS card terminal key v1");

    private string FilePath => Path.Combine(directory, FileName);

    public bool HasKey => File.Exists(FilePath);

    public string? Hint => Load() is { Length: >= 8 } key ? key[^4..] : null;

    public string? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var plain = ProtectedData.Unprotect(Convert.FromBase64String(File.ReadAllText(FilePath).Trim()), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or IOException or UnauthorizedAccessException)
        {
            // Damaged, or copied from another computer or Windows account: treated as "no key", so it has to be entered again.
            return null;
        }
    }

    public void Save(string key)
    {
        key = Validate(key);
        try
        {
            Directory.CreateDirectory(directory);
            var cipher = ProtectedData.Protect(Encoding.UTF8.GetBytes(key), Entropy, DataProtectionScope.CurrentUser);
            File.WriteAllText(FilePath, Convert.ToBase64String(cipher));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new PosException($"The Cardknox key could not be saved in {directory}. Check that this Windows account may write there.", ex);
        }
    }

    public void Clear()
    {
        try
        {
            File.Delete(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PosException("The saved Cardknox key could not be removed.", ex);
        }
    }

    /// <summary>Trims the key and rejects anything that cannot be one (pasted with spaces, cut short …).</summary>
    public static string Validate(string? key)
    {
        key = key?.Trim() ?? "";
        if (key.Length is < 16 or > 300 || key.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new PosException("That does not look like a Cardknox key. Paste the whole key, with no spaces.");
        return key;
    }
}
