using System.Printing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Microsoft.Extensions.Logging;
using ShmeshPOS.Services;

namespace ShmeshPOS.Infrastructure;

/// <summary>Sends fixed-width text to a Windows printer (normally an 80 mm thermal receipt printer).</summary>
public interface IReceiptPrinter
{
    IReadOnlyList<string> InstalledPrinters();

    /// <param name="printerName">A Windows printer name, or null for the Windows default printer.</param>
    /// <param name="logo">Optional picture printed centred above the text (see <see cref="ReceiptLogo"/>).</param>
    void Print(IReadOnlyList<string> lines, string? printerName, string jobName, byte[]? logo = null);

    /// <summary>Sends the ESC/POS "open cash drawer" pulse to the receipt printer the drawer is plugged into.</summary>
    void OpenDrawer(string printerName);
}

public class ReceiptPrinter(ILogger<ReceiptPrinter> logger) : IReceiptPrinter
{
    // 80 mm roll with ~72 mm printable width ≈ 272 device-independent pixels (1/96 inch).
    private const double PageWidth = 280;
    private const double FontSize = 11.5;
    private const double LineHeight = 15;
    private const double LogoGap = 8;

    public IReadOnlyList<string> InstalledPrinters()
    {
        try
        {
            using var server = new LocalPrintServer();
            return server.GetPrintQueues([EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections])
                .Select(q => q.FullName).OrderBy(n => n).ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    public void Print(IReadOnlyList<string> lines, string? printerName, string jobName, byte[]? logo = null)
    {
        var dialog = new PrintDialog();
        try
        {
            if (printerName is not null)
            {
                var server = new LocalPrintServer();
                dialog.PrintQueue = server.GetPrintQueue(printerName);
            }
        }
        catch (Exception ex)
        {
            throw new PosException($"The receipt printer “{printerName}” was not found. Check it in Administration → Settings.", ex);
        }

        var document = BuildDocument(lines, logo);
        try
        {
            dialog.PrintDocument(((IDocumentPaginatorSource)document).DocumentPaginator, jobName);
        }
        catch (Exception ex)
        {
            throw new PosException("The receipt could not be printed. Check that the printer is on and has paper.", ex);
        }
    }

    // ESC p m t1 t2: pulse drawer pin 2 for 25 x 2 ms on, 250 x 2 ms off. Understood by Epson, Star, Bixolon and most clones.
    private static readonly byte[] DrawerKick = [0x1B, 0x70, 0x00, 0x19, 0xFA];

    public void OpenDrawer(string printerName)
    {
        if (!RawPrinter.Send(printerName, DrawerKick, "Open drawer", out var dataType))
            throw new PosException($"The cash drawer did not open. Check that “{printerName}” is on and the drawer cable is plugged into it.");
        logger.LogInformation("Open-drawer signal sent to {Printer} as {DataType}", printerName, dataType);
    }

    /// <summary>One continuous page as long as the receipt, so roll printers cut once at the end.</summary>
    internal static FlowDocument BuildDocument(IReadOnlyList<string> lines, byte[]? logo = null)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0), LineHeight = LineHeight };
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0) paragraph.Inlines.Add(new LineBreak());
            // Spaces are significant (column alignment), so keep them as non-breaking.
            paragraph.Inlines.Add(new Run(lines[i].Replace(' ', ' ')));
        }

        var document = new FlowDocument
        {
            FontFamily = new FontFamily("Consolas, Courier New"),
            FontSize = FontSize,
            PageWidth = PageWidth,
            ColumnWidth = PageWidth,
            PagePadding = new Thickness(4, 8, 4, 24),
        };

        var pictureHeight = 0.0;
        if (ReceiptLogo.Load(logo) is { } picture)
        {
            var size = ReceiptLogo.PrintSize(picture.PixelWidth, picture.PixelHeight);
            var image = new Image
            {
                Source = picture,
                Width = size.Width,
                Height = size.Height,
                Stretch = Stretch.Fill,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            document.Blocks.Add(new BlockUIContainer(image) { Margin = new Thickness(0, 0, 0, LogoGap) });
            pictureHeight = size.Height + LogoGap;
        }

        document.Blocks.Add(paragraph);
        document.PageHeight = Math.Max(200, lines.Count * LineHeight + pictureHeight + 60);
        return document;
    }
}

/// <summary>
/// Writes bytes straight to a printer, bypassing the driver's page rendering, so nothing is printed, fed or cut
/// unless the bytes say so.
/// </summary>
internal static class RawPrinter
{
    /// <summary>Pass-through datatype for classic (version 3, GDI) printer drivers.</summary>
    public const string Raw = "RAW";

    /// <summary>
    /// Pass-through datatype for XPS-based drivers (every version 4 driver). Windows spools a "RAW" job for such
    /// a driver as an empty document, so the bytes never reach the printer; a receipt printer may still feed and
    /// cut a blank slip for it.
    /// </summary>
    public const string XpsPass = "XPS_PASS";

    private const uint PrinterDriverXps = 0x00000002;
    private const int ErrorInsufficientBuffer = 122;

    /// <summary>DRIVER_INFO_8 as far as dwPrinterDriverAttributes; strings are left as pointers.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DriverInfo8
    {
        public uint Version;
        public IntPtr Name, Environment, DriverPath, DataFile, ConfigFile, HelpFile, DependentFiles, MonitorName,
            DefaultDataType, PreviousNames;
        public uint DriverDateLow, DriverDateHigh;
        public ulong DriverVersion;
        public IntPtr MfgName, OemUrl, HardwareId, Provider, PrintProcessor, VendorSetup, ColorProfiles, InfPath;
        public uint Attributes;
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetPrinterDriver(IntPtr handle, string? environment, int level, IntPtr buffer, int size, out int needed);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private sealed class DocInfo
    {
        public string? DocName;
        public string? OutputFile;
        public string? DataType;
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string printerName, out IntPtr handle, IntPtr defaults);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr handle);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int StartDocPrinter(IntPtr handle, int level, [In] DocInfo docInfo);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndDocPrinter(IntPtr handle);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool StartPagePrinter(IntPtr handle);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool EndPagePrinter(IntPtr handle);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool WritePrinter(IntPtr handle, byte[] bytes, int count, out int written);

    /// <summary>The datatype that makes the named printer's driver pass bytes through untouched.</summary>
    public static string? DataTypeFor(string printerName)
    {
        if (!OpenPrinter(printerName, out var handle, IntPtr.Zero)) return null;
        try
        {
            return DataTypeFor(handle);
        }
        finally
        {
            ClosePrinter(handle);
        }
    }

    private static string DataTypeFor(IntPtr handle)
    {
        GetPrinterDriver(handle, null, 8, IntPtr.Zero, 0, out var needed);
        if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer || needed < Marshal.SizeOf<DriverInfo8>()) return Raw;

        var buffer = Marshal.AllocHGlobal(needed);
        try
        {
            if (!GetPrinterDriver(handle, null, 8, buffer, needed, out _)) return Raw;
            var driver = Marshal.PtrToStructure<DriverInfo8>(buffer);
            return driver.Version >= 4 || (driver.Attributes & PrinterDriverXps) != 0 ? XpsPass : Raw;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static bool Send(string printerName, byte[] bytes, string documentName, out string dataType)
    {
        dataType = Raw;
        if (!OpenPrinter(printerName, out var handle, IntPtr.Zero)) return false;
        try
        {
            dataType = DataTypeFor(handle);
            if (StartDocPrinter(handle, 1, new DocInfo { DocName = documentName, DataType = dataType }) == 0) return false;
            try
            {
                if (!StartPagePrinter(handle)) return false;
                var ok = WritePrinter(handle, bytes, bytes.Length, out var written) && written == bytes.Length;
                EndPagePrinter(handle);
                return ok;
            }
            finally
            {
                EndDocPrinter(handle);
            }
        }
        finally
        {
            ClosePrinter(handle);
        }
    }
}
