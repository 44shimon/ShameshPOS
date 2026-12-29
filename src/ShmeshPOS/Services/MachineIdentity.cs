using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace ShmeshPOS.Services;

/// <summary>
/// What is read from the computer to tell it from every other one. A value that cannot be read, or that the
/// maker left as a placeholder, is empty.
/// </summary>
/// <param name="Windows">The identifier Windows gave this installation (MachineGuid).</param>
/// <param name="Firmware">The identifier the maker put in the computer's firmware (SMBIOS system UUID).</param>
/// <param name="Board">The motherboard's serial number.</param>
/// <param name="Disk">The serial number of the disk Windows is on.</param>
public sealed record MachineCriteria(string Windows, string Firmware, string Board, string Disk);

public interface IMachineCriteriaSource
{
    MachineCriteria Read();
}

/// <summary>This computer's machine ID, and which of the criteria it is made from.</summary>
/// <param name="Value">For example 3F9A-17C2-0B4D-99E1-A2C3-5D7F. Nothing about the computer can be read back from it.</param>
/// <param name="Basis">One letter for each criterion that was there: W (Windows), F (firmware), B (motherboard), D (disk); R when none was, and the ID is a made-up one kept on this computer.</param>
public sealed record MachineId(string Value, string Basis);

public interface IMachineIdentity
{
    MachineId Get();
}

/// <summary>
/// The machine ID is a fingerprint of a combination of criteria (see <see cref="MachineCriteria"/>), so that it
/// names the computer and not the POS that happens to be installed on it. Only the fingerprint ever leaves the
/// computer: the serial numbers themselves are never sent, logged or stored.
///
/// It is worked out from the criteria alone, so reinstalling the POS gives the same ID again. It is also kept
/// in a file, with a fingerprint of each criterion, so that the ID stays what it was when criteria cannot be
/// read one day, or when one part is replaced: the disk, the motherboard (which holds two of the criteria), or
/// Windows itself. Two parts replaced at once (a new Windows on a new disk, say), or another computer, is a new
/// machine.
/// </summary>
public sealed class MachineIdentity(IMachineCriteriaSource source, string stateFile, ILogger<MachineIdentity> logger) : IMachineIdentity
{
    private const string Salt = "ShmeshPOS|machine|v1|";
    private static readonly string[] Letters = ["W", "F", "B", "D"];
    private readonly Lock _gate = new();
    private MachineId? _id;

    private sealed record State(string Id, string Basis, Dictionary<string, string> Marks);

    public MachineId Get()
    {
        lock (_gate)
            return _id ??= Work();
    }

    private MachineId Work()
    {
        MachineCriteria criteria;
        try
        {
            criteria = source.Read();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The computer's identifiers could not be read");
            criteria = new MachineCriteria("", "", "", "");
        }

        string[] values = [Clean(criteria.Windows), Clean(criteria.Firmware), Clean(criteria.Board), Clean(criteria.Disk)];
        var marks = new Dictionary<string, string>();
        for (var i = 0; i < Letters.Length; i++)
            if (values[i].Length > 0) marks[Letters[i]] = Mark(Letters[i], values[i]);

        var kept = Load();
        if (kept is not null && IsSameMachine(kept.Marks, marks))
        {
            // What can be read today is remembered, so that the next change is measured from the computer as it is now.
            var merged = new Dictionary<string, string>(kept.Marks);
            foreach (var (letter, mark) in marks) merged[letter] = mark;
            if (!Same(merged, kept.Marks)) Save(kept with { Marks = merged });
            return new MachineId(kept.Id, kept.Basis);
        }

        MachineId id;
        if (marks.Count > 0)
        {
            var basis = string.Concat(Letters.Where(marks.ContainsKey));
            id = new MachineId(Format(SHA256.HashData(Encoding.UTF8.GetBytes(Salt + string.Join("|", values)))), basis);
        }
        else
        {
            // Nothing about this computer could be read. A made-up ID still names it for as long as its file stays.
            id = new MachineId(Format(RandomNumberGenerator.GetBytes(32)), "R");
            logger.LogWarning("None of the computer's identifiers could be read; the machine ID is a made-up one kept in {File}", stateFile);
        }

        if (kept is not null)
            logger.LogWarning("This is not the computer the machine ID was made on (or most of it was replaced); it has a new machine ID");
        Save(new State(id.Value, id.Basis, marks));
        logger.LogInformation("Machine ID {MachineId} (based on {Basis})", id.Value, id.Basis);
        return id;
    }

    /// <summary>
    /// The same computer as long as nothing that can be read today says otherwise, or one part was replaced and
    /// the rest still says what it said. What cannot be read today says nothing either way.
    /// </summary>
    private static bool IsSameMachine(Dictionary<string, string> kept, Dictionary<string, string> now)
    {
        bool Changed(string letter) => kept.TryGetValue(letter, out var before) && now.TryGetValue(letter, out var today) && before != today;
        // Parts, not criteria: the firmware identifier and the board's serial number are both the motherboard's,
        // so a new motherboard is one replaced part although it changes two values.
        var changedParts = (Changed("W") ? 1 : 0) + (Changed("F") || Changed("B") ? 1 : 0) + (Changed("D") ? 1 : 0);
        // Nothing contradicts the kept ID: also when nothing at all could be read today, and for a made-up ID.
        if (changedParts == 0) return true;
        if (changedParts > 1) return false;

        // One part was replaced. The others have to vouch for the computer: two of them, or the only other one
        // of a computer that never gave more than two criteria.
        var same = kept.Count(k => now.TryGetValue(k.Key, out var mark) && mark == k.Value);
        return same >= Math.Max(1, Math.Min(2, kept.Count - 1));
    }

    private static bool Same(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out var value) && value == pair.Value);

    private static string Mark(string letter, string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Salt + letter + "|" + value)))[..16];

    /// <summary>Twelve bytes as six groups of four: short enough to read out over the phone.</summary>
    private static string Format(byte[] hash)
    {
        var hex = Convert.ToHexString(hash, 0, 12);
        return string.Join("-", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 4, 4)));
    }

    /// <summary>Upper case, no spaces; empty for what makers write when they did not fill a serial number in.</summary>
    internal static string Clean(string? value)
    {
        var text = new string((value ?? "").Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c)).ToArray()).ToUpperInvariant();
        if (text.Length < 4) return "";
        if (text.Distinct().Count() == 1) return ""; // 00000000, FFFFFFFF, ........
        string[] placeholders =
        [
            "TOBEFILLEDBYO.E.M.", "TOBEFILLEDBYOEM", "DEFAULTSTRING", "NONE", "N/A", "NOTAPPLICABLE", "NOTSPECIFIED", "UNKNOWN",
            "SYSTEMSERIALNUMBER", "BASEBOARDSERIALNUMBER", "0123456789", "123456789", "1234567890", "NOTAVAILABLE", "INVALID", "OEM",
        ];
        return placeholders.Contains(text) ? "" : text;
    }

    private State? Load()
    {
        try
        {
            if (!File.Exists(stateFile)) return null;
            var state = JsonSerializer.Deserialize<State>(File.ReadAllText(stateFile));
            return state is { Id.Length: > 0, Basis: not null, Marks: not null } ? state : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "The machine ID file {File} could not be read; the ID is worked out again", stateFile);
            return null;
        }
    }

    private void Save(State state)
    {
        // A name of its own: a half-written file that another Windows account left behind is never in the way.
        var partial = $"{stateFile}.{Environment.ProcessId}.partial";
        try
        {
            if (Path.GetDirectoryName(stateFile) is { Length: > 0 } folder) Directory.CreateDirectory(folder);
            File.WriteAllText(partial, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(partial, stateFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // For example the file was made by another Windows account of this computer, which alone may replace
            // it. The ID is still the same next time as long as the computer's identifiers read the same.
            logger.LogWarning(ex, "The machine ID could not be kept in {File}", stateFile);
            try
            {
                File.Delete(partial);
            }
            catch (Exception leftover) when (leftover is IOException or UnauthorizedAccessException)
            {
                // Nothing more to do about a file that cannot be removed either.
            }
        }
    }
}

/// <summary>Reads the criteria from Windows. Every one of them is optional: what cannot be read is left empty.</summary>
public sealed class WindowsMachineCriteria(ILogger<WindowsMachineCriteria> logger) : IMachineCriteriaSource
{
    public MachineCriteria Read()
    {
        var (firmware, board) = Try("the firmware", ReadFirmware, ("", ""));
        return new MachineCriteria(Try("the Windows identifier", ReadWindowsId, ""), firmware, board, Try("the disk", ReadDiskSerial, ""));
    }

    private T Try<T>(string what, Func<T> read, T fallback)
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            logger.LogInformation("Could not read {What} of this computer ({Reason}); the machine ID is made without it", what, ex.Message);
            return fallback;
        }
    }

    private static string ReadWindowsId()
    {
        // The 64-bit view: a 32-bit view of the registry has no MachineGuid.
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        return key?.GetValue("MachineGuid") as string ?? "";
    }

    private static (string Firmware, string Board) ReadFirmware()
    {
        const uint rsmb = 0x52534D42; // 'RSMB': the raw SMBIOS tables
        var size = GetSystemFirmwareTable(rsmb, 0, null, 0);
        if (size == 0) return ("", "");
        var buffer = new byte[size];
        var read = GetSystemFirmwareTable(rsmb, 0, buffer, size);
        return read == 0 || read > size ? ("", "") : Smbios.Read(buffer.AsSpan(0, (int)read));
    }

    private static string ReadDiskSerial()
    {
        var drive = Path.GetPathRoot(Environment.SystemDirectory) is { Length: >= 2 } root ? root[..2] : "C:";
        var serial = ReadDiskSerial(@"\\.\" + drive);
        // A volume that spans disks does not answer for one of them; the first disk is then the next best thing.
        return serial.Length > 0 ? serial : ReadDiskSerial(@"\\.\PhysicalDrive0");
    }

    private static string ReadDiskSerial(string device)
    {
        const uint shareReadWrite = 0x1 | 0x2, openExisting = 3, queryProperty = 0x002D1400;
        // No access rights are asked for: asking a disk what it is needs none, so this works without administrator rights.
        using var handle = CreateFileW(device, 0, shareReadWrite, IntPtr.Zero, openExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) return "";

        var query = new StoragePropertyQuery(); // the device's own description, the standard query
        var buffer = new byte[1024];
        if (!DeviceIoControl(handle, queryProperty, ref query, Marshal.SizeOf<StoragePropertyQuery>(), buffer, buffer.Length, out var returned, IntPtr.Zero))
            return "";
        if (returned < 28) return "";
        var offset = BitConverter.ToInt32(buffer, 24); // STORAGE_DEVICE_DESCRIPTOR.SerialNumberOffset
        if (offset <= 0 || offset >= returned) return "";
        var end = Array.IndexOf(buffer, (byte)0, offset, returned - offset);
        return Encoding.ASCII.GetString(buffer, offset, (end < 0 ? returned : end) - offset).Trim();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public int PropertyId;
        public int QueryType;
        public int AdditionalParameters;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint provider, uint table, byte[]? buffer, uint size);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref StoragePropertyQuery input, int inputSize,
        byte[] output, int outputSize, out int returned, IntPtr overlapped);
}

/// <summary>Finds the system's identifier and the motherboard's serial number in the raw SMBIOS tables.</summary>
internal static class Smbios
{
    /// <param name="raw">What Windows hands out for 'RSMB': eight bytes about the tables, then the tables.</param>
    public static (string Firmware, string Board) Read(ReadOnlySpan<byte> raw)
    {
        if (raw.Length < 8) return ("", "");
        var length = (int)Math.Min(BitConverter.ToUInt32(raw.Slice(4, 4)), (uint)(raw.Length - 8));
        var tables = raw.Slice(8, length);
        string firmware = "", board = "";

        var at = 0;
        while (at + 4 <= tables.Length)
        {
            var type = tables[at];
            var formatted = tables[at + 1];
            if (formatted < 4 || at + formatted > tables.Length) break;

            // After the formatted part come the structure's texts, each ended by a zero; one more zero ends them all.
            var texts = at + formatted;
            var next = texts;
            while (next + 1 < tables.Length && (tables[next] != 0 || tables[next + 1] != 0)) next++;
            next = Math.Min(next + 2, tables.Length);

            if (type == 1 && formatted >= 0x18 && firmware.Length == 0)
                firmware = Convert.ToHexString(tables.Slice(at + 8, 16));
            else if (type == 2 && formatted >= 8 && board.Length == 0)
                board = Text(tables[texts..next], tables[at + 7]);
            else if (type == 127)
                break;

            at = next;
        }
        return (firmware, board);
    }

    /// <summary>The text with this number (they count from one; zero means there is none).</summary>
    private static string Text(ReadOnlySpan<byte> texts, int number)
    {
        if (number == 0) return "";
        var start = 0;
        for (var index = 1; start < texts.Length; index++)
        {
            var end = texts[start..].IndexOf((byte)0);
            if (end <= 0) return "";
            if (index == number) return Encoding.ASCII.GetString(texts.Slice(start, end)).Trim();
            start += end + 1;
        }
        return "";
    }
}
