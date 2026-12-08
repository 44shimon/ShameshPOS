using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Services;

namespace ShmeshPOS.Tests;

public class ReceiptLogoTests
{
    /// <summary>A PNG of one colour (BGRA), optionally see-through.</summary>
    internal static byte[] Png(int width, int height, byte blue, byte green, byte red, byte alpha = 255)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = blue;
            pixels[i + 1] = green;
            pixels[i + 2] = red;
            pixels[i + 3] = alpha;
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static (int Width, int Height, byte[] Bgr) Pixels(byte[] png)
    {
        var image = ReceiptLogo.Load(png)!;
        var bgr = new FormatConvertedBitmap(image, PixelFormats.Bgr24, null, 0);
        var pixels = new byte[bgr.PixelWidth * bgr.PixelHeight * 3];
        bgr.CopyPixels(pixels, bgr.PixelWidth * 3, 0);
        return (bgr.PixelWidth, bgr.PixelHeight, pixels);
    }

    [Theory]
    [InlineData(2000, 1000, 576, 288)] // wide: limited by the paper width
    [InlineData(1000, 1000, 318, 318)] // square: limited by the height
    [InlineData(200, 100, 200, 100)]   // small pictures are stored as they are
    public void Pictures_are_shrunk_to_fit_the_receipt(int width, int height, int expectedWidth, int expectedHeight)
    {
        var stored = ReceiptLogo.Normalize(Png(width, height, 0, 0, 0));

        Assert.True(ReceiptLogo.IsPng(stored));
        Assert.True(stored.Length <= ReceiptLogo.MaxStoredBytes);
        var (w, h, _) = Pixels(stored);
        Assert.Equal((expectedWidth, expectedHeight), (w, h));
    }

    [Fact]
    public void Transparent_areas_become_white_paper()
    {
        var (_, _, clear) = Pixels(ReceiptLogo.Normalize(Png(20, 10, 0, 0, 0, alpha: 0)));
        Assert.All(clear, value => Assert.Equal(255, value));

        var (_, _, solid) = Pixels(ReceiptLogo.Normalize(Png(20, 10, 0, 0, 0)));
        Assert.All(solid, value => Assert.Equal(0, value));
    }

    [Fact]
    public void A_file_that_is_not_a_picture_is_refused_with_a_clear_message()
    {
        var ex = Assert.Throws<PosException>(() => ReceiptLogo.Normalize("this is not a picture"u8.ToArray()));
        Assert.Contains("PNG", ex.Message);
        Assert.Throws<PosException>(() => ReceiptLogo.Normalize([]));
        Assert.Null(ReceiptLogo.Load("damaged"u8.ToArray()));
        Assert.Null(ReceiptLogo.Load(null));
    }

    [Fact]
    public void Pictures_print_as_large_as_fits_the_top_of_the_receipt()
    {
        Assert.Equal(new Size(272, 136), ReceiptLogo.PrintSize(576, 288));
        Assert.Equal(new Size(150, 150), ReceiptLogo.PrintSize(318, 318));
        Assert.Equal(new Size(272, 136), ReceiptLogo.PrintSize(200, 100)); // small pictures are enlarged
        Assert.Equal(new Size(75, 150), ReceiptLogo.PrintSize(100, 200));
    }

    [Fact]
    public void The_printed_page_has_the_picture_above_the_text_and_is_long_enough_for_both()
    {
        var logo = ReceiptLogo.Normalize(Png(576, 288, 0, 0, 0));
        // Long enough that the page is sized by its content, not by the minimum page height.
        string[] lines = ["Shmesh Canteen", .. Enumerable.Repeat("Coke                                 $2.50", 20)];

        var (plainHeight, plainBlocks, withHeight, firstBlockIsPicture, pictureSize, lastBlockIsText) = OnStaThread(() =>
        {
            var plain = ReceiptPrinter.BuildDocument(lines);
            var withLogo = ReceiptPrinter.BuildDocument(lines, logo);
            var image = (withLogo.Blocks.FirstBlock as BlockUIContainer)?.Child as Image;
            return (plain.PageHeight, plain.Blocks.Count, withLogo.PageHeight, image is not null,
                image is null ? Size.Empty : new Size(image.Width, image.Height), withLogo.Blocks.LastBlock is Paragraph);
        });

        Assert.Equal(1, plainBlocks);
        Assert.True(firstBlockIsPicture);
        Assert.True(lastBlockIsText);
        Assert.Equal(new Size(272, 136), pictureSize);
        Assert.True(withHeight >= plainHeight + 136);
    }

    [Fact]
    public void A_damaged_picture_never_stops_the_receipt()
    {
        var blocks = OnStaThread(() => ReceiptPrinter.BuildDocument(["Coke"], "damaged"u8.ToArray()).Blocks.Count);
        Assert.Equal(1, blocks);
    }

    /// <summary>WPF documents and controls can only be created on a single-threaded-apartment thread.</summary>
    private static T OnStaThread<T>(Func<T> action)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("The STA test body failed.", failure);
        return result;
    }
}

[Collection(PostgresTestBase.CollectionName)]
public class ReceiptLogoSettingsTests : PostgresTestBase
{
    [PostgresFact]
    public async Task The_receipt_picture_is_saved_for_every_register_and_can_be_removed()
    {
        var settings = new SettingsService(DbFactory, Session, TimeProvider.System, NullLogger<SettingsService>.Instance);
        Assert.Null((await settings.GetReceiptSettingsAsync()).Logo);

        // A noisy full-size picture: far longer than the old 1,000-character limit on settings.
        var noise = new byte[ReceiptLogo.MaxPixelWidth * ReceiptLogo.MaxPixelHeight * 3];
        new Random(7).NextBytes(noise);
        var bitmap = BitmapSource.Create(ReceiptLogo.MaxPixelWidth, ReceiptLogo.MaxPixelHeight, 96, 96, PixelFormats.Bgr24, null, noise,
            ReceiptLogo.MaxPixelWidth * 3);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        var logo = ReceiptLogo.Normalize(stream.ToArray());
        Assert.True(logo.Length > 100_000);

        await settings.SaveReceiptSettingsAsync(new ReceiptSettings(["Shmesh Canteen"], ["Thank you!"], logo));
        var saved = await settings.GetReceiptSettingsAsync();
        Assert.Equal(logo, saved.Logo);
        Assert.Equal(["Shmesh Canteen"], saved.Header);

        await Assert.ThrowsAsync<PosException>(() =>
            settings.SaveReceiptSettingsAsync(new ReceiptSettings(["Shmesh Canteen"], [], "not a png"u8.ToArray())));
        Assert.Equal(logo, (await settings.GetReceiptSettingsAsync()).Logo);

        await settings.SaveReceiptSettingsAsync(new ReceiptSettings(["Shmesh Canteen"], ["Thank you!"]));
        Assert.Null((await settings.GetReceiptSettingsAsync()).Logo);
    }
}
