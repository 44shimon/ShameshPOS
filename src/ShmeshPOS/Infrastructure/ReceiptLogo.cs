using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ShmeshPOS.Services;

namespace ShmeshPOS.Infrastructure;

/// <summary>
/// The picture printed at the top of receipts (store logo). Whatever file the administrator picks is
/// shrunk to receipt size and stored as a PNG on a white background, so every register prints the same thing.
/// </summary>
public static class ReceiptLogo
{
    // An 80 mm thermal printer has about 576 dots across its 72 mm printable width.
    public const int MaxPixelWidth = 576;
    public const int MaxPixelHeight = 318;

    /// <summary>Largest size the picture prints at, in device-independent pixels (1/96 inch): full width, about 4 cm high.</summary>
    public const double MaxPrintWidth = 272;
    public const double MaxPrintHeight = 150;

    /// <summary>Largest picture file an administrator may pick.</summary>
    public const long MaxFileBytes = 20 * 1024 * 1024;

    /// <summary>Largest stored picture. A normalized picture is always smaller than this.</summary>
    public const int MaxStoredBytes = 1024 * 1024;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool IsPng(byte[] bytes) => bytes.AsSpan().StartsWith(PngSignature);

    /// <summary>Reads a picture file (PNG, JPG, BMP or GIF) and returns it ready to store.</summary>
    public static byte[] FromFile(string path)
    {
        byte[] bytes;
        try
        {
            if (new FileInfo(path).Length > MaxFileBytes)
                throw new PosException("That picture file is too large. Choose one smaller than 20 MB.");
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PosException("The picture file could not be opened.", ex);
        }
        return Normalize(bytes);
    }

    /// <summary>Shrinks a picture to fit the receipt and flattens any transparency onto white. Returns PNG bytes.</summary>
    public static byte[] Normalize(byte[] imageBytes)
    {
        try
        {
            BitmapSource source = Decode(imageBytes, MaxPixelWidth, MaxPixelHeight);

            // Blend onto white: thermal printers print transparent areas unpredictably.
            var bgra = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int width = bgra.PixelWidth, height = bgra.PixelHeight;
            var pixels = new byte[width * height * 4];
            bgra.CopyPixels(pixels, width * 4, 0);
            var flat = new byte[width * height * 3];
            for (int i = 0, o = 0; i < pixels.Length; i += 4, o += 3)
            {
                var alpha = pixels[i + 3];
                flat[o] = Blend(pixels[i], alpha);
                flat[o + 1] = Blend(pixels[i + 1], alpha);
                flat[o + 2] = Blend(pixels[i + 2], alpha);
            }

            var result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, flat, width * 3);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(result));
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException
                                       or InvalidOperationException or IOException or OverflowException
                                       or System.Runtime.InteropServices.COMException)
        {
            throw new PosException("That file is not a picture the POS can use. Choose a PNG, JPG, BMP or GIF file.", ex);
        }
    }

    /// <summary>The stored picture as an image for printing, or null if there is none or it cannot be read.</summary>
    public static BitmapSource? Load(byte[]? logo)
    {
        if (logo is null || logo.Length == 0) return null;
        try
        {
            return Decode(logo, MaxPixelWidth, MaxPixelHeight);
        }
        catch (Exception)
        {
            return null; // a damaged picture must never stop a receipt from printing
        }
    }

    /// <summary>The size a picture of the given pixel size prints at: as large as fits the top of the receipt.</summary>
    public static Size PrintSize(int pixelWidth, int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0) return Size.Empty;
        var scale = Math.Min(MaxPrintWidth / pixelWidth, MaxPrintHeight / pixelHeight);
        return new Size(Math.Round(pixelWidth * scale), Math.Round(pixelHeight * scale));
    }

    private static byte Blend(byte colour, byte alpha) => (byte)((colour * alpha + 255 * (255 - alpha) + 127) / 255);

    /// <summary>Decodes a picture, shrinking it while decoding if it is larger than the given box.</summary>
    private static BitmapImage Decode(byte[] bytes, int maxWidth, int maxHeight)
    {
        int width, height;
        using (var probe = new MemoryStream(bytes))
        {
            var frame = BitmapDecoder.Create(probe, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            width = frame.PixelWidth;
            height = frame.PixelHeight;
        }
        if (width <= 0 || height <= 0) throw new FileFormatException("The picture is empty.");

        var scale = Math.Min(1.0, Math.Min((double)maxWidth / width, (double)maxHeight / height));
        var image = new BitmapImage();
        using (var stream = new MemoryStream(bytes))
        {
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.StreamSource = stream;
            if (scale < 1.0)
            {
                image.DecodePixelWidth = Math.Max(1, (int)Math.Round(width * scale));
                image.DecodePixelHeight = Math.Max(1, (int)Math.Round(height * scale));
            }
            image.EndInit();
        }
        image.Freeze();
        return image;
    }
}
