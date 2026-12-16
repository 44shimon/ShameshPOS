using System.Text.RegularExpressions;

namespace ShmeshPOS.Services;

/// <summary>How the card terminal is plugged into the register.</summary>
public enum CardConnection
{
    /// <summary>Let the SDK find it (the usual choice for a USB terminal).</summary>
    Auto,

    /// <summary>A named COM port, as shown in Windows Device Manager.</summary>
    Com,

    /// <summary>Over the store network, by IP address and port.</summary>
    Network,
}

/// <summary>
/// One register's card terminal. Kept in the database per register name, like the receipt printer.
/// The Cardknox key is not part of this: it never goes into the database (see <see cref="ICardKeyStore"/>).
/// </summary>
/// <param name="Enabled">Card payments on this register go through the terminal.</param>
/// <param name="Device">
/// The SDK's name for the terminal model, e.g. Verifone_P400.4; or <see cref="ScreenDevice"/> when there is no
/// terminal and the card is typed or swiped on Cardknox's own payment screen on this computer.
/// </param>
/// <param name="ShowVendorWindow">Show Cardknox's own window while the card is read, for troubleshooting.</param>
public sealed partial record CardTerminalSettings(
    bool Enabled,
    string Device = "",
    CardConnection Connection = CardConnection.Auto,
    string ComPort = "",
    string Baud = "",
    string IpAddress = "",
    string Port = "",
    bool ShowVendorWindow = false)
{
    public const string SimulatorDevice = "Simulator";

    /// <summary>
    /// Not a terminal: Cardknox's own payment window opens on the register's screen and the card is typed
    /// there, or swiped on a USB (keyboard) swiper. The window sends the card to Cardknox itself, so the POS
    /// never sees a card number this way either.
    /// </summary>
    public const string ScreenDevice = "PaymentScreen";
    public const string DefaultBaud = "115200";
    public const string DefaultNetworkPort = "9001";

    public static readonly CardTerminalSettings Off = new(false);

    /// <summary>Terminal models offered in Settings. Any other name the SDK supports can be typed in.</summary>
    public static readonly IReadOnlyList<string> KnownDevices =
    [
        "Verifone_P400.4", "Verifone_P200.4", "Verifone_M400.4", "Verifone_E285.4", "Verifone_Mx915.4", "Verifone_Mx925.4",
        "Verifone_Vx805.4", "Pax_A35.3", "Pax_A80.3", "Pax_A920.3", "Pax_S300.3", "Ingenico_Lane3000.14", "IDTech_VP3300.12",
    ];

    public bool IsSimulator => string.Equals(Device.Trim(), SimulatorDevice, StringComparison.OrdinalIgnoreCase);
    public bool IsScreen => string.Equals(Device.Trim(), ScreenDevice, StringComparison.OrdinalIgnoreCase);

    /// <summary>A real terminal that is plugged in somewhere, so the connection settings apply.</summary>
    private bool HasConnection => !IsSimulator && !IsScreen;

    [GeneratedRegex(@"^[A-Za-z0-9_.]{3,40}$")]
    private static partial Regex DevicePattern();

    [GeneratedRegex(@"^COM\d{1,3}$", RegexOptions.IgnoreCase)]
    private static partial Regex ComPattern();

    [GeneratedRegex(@"^[A-Za-z0-9.\-]{1,100}$")]
    private static partial Regex HostPattern();

    /// <summary>Tidied copy: trimmed, and connection details that don't apply are dropped.</summary>
    public CardTerminalSettings Normalized() => this with
    {
        Device = IsScreen ? ScreenDevice : Device.Trim(),
        Connection = HasConnection ? Connection : CardConnection.Auto,
        ComPort = HasConnection && Connection == CardConnection.Com ? ComPort.Trim().ToUpperInvariant() : "",
        Baud = HasConnection && Connection == CardConnection.Com ? Baud.Trim() : "",
        IpAddress = HasConnection && Connection == CardConnection.Network ? IpAddress.Trim() : "",
        Port = HasConnection && Connection == CardConnection.Network ? Port.Trim() : "",
        // Cardknox's screen is always shown when it is how the card is entered; the option is for terminals.
        ShowVendorWindow = HasConnection && ShowVendorWindow,
    };

    /// <summary>Why these settings can't be used, or null when they can.</summary>
    public string? Problem(bool allowSimulator)
    {
        var s = Normalized();
        if (s.Device.Length == 0)
            return s.Enabled ? "Choose the card terminal model." : null;
        if (s.IsScreen)
            return null; // nothing is plugged in: there is no model or connection to get wrong
        if (s.IsSimulator)
            return allowSimulator || !s.Enabled ? null : "The simulator is for testing only and is not allowed on this register.";
        if (!DevicePattern().IsMatch(s.Device))
            return "The terminal model can use letters, numbers, dots and underscores, e.g. Verifone_P400.4.";
        switch (s.Connection)
        {
            case CardConnection.Com:
                if (!ComPattern().IsMatch(s.ComPort)) return "Enter the terminal's COM port as shown in Windows Device Manager, e.g. COM9.";
                if (s.Baud.Length > 0 && !(int.TryParse(s.Baud, out var baud) && baud is >= 1200 and <= 921600))
                    return "Enter the baud rate as a number, e.g. 115200, or leave it empty.";
                break;
            case CardConnection.Network:
                if (!HostPattern().IsMatch(s.IpAddress)) return "Enter the terminal's IP address, e.g. 192.168.1.50.";
                if (s.Port.Length > 0 && !(int.TryParse(s.Port, out var port) && port is >= 1 and <= 65535))
                    return "Enter the terminal's network port as a number, e.g. 9001, or leave it empty.";
                break;
        }
        return null;
    }
}
