using System.Drawing;
using gridart.Imaging;

namespace gridart.Tests;

/// <summary>
/// Pins what the rest of the pipeline takes for granted about pixels: files are read and written
/// without touching their colours, and resampling keeps a photo's brightness.
/// </summary>
public sealed class PixelImageTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("gridart-pixels-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public async Task Png_round_trip_keeps_every_channel_even_under_full_transparency()
    {
        using var image = new PixelImage(3, 1);
        image[0, 0] = new Rgba32(200, 40, 40, 0);
        image[1, 0] = new Rgba32(10, 250, 130, 7);
        image[2, 0] = new Rgba32(1, 2, 3);

        var path = Path.Combine(root, "alpha.png");
        await image.SaveAsync(path);
        using var loaded = await PixelImage.LoadAsync(path);

        Assert.Equal(image.GetRow(0).ToArray(), loaded.GetRow(0).ToArray());
    }

    [Theory]
    [InlineData(".jpg")]
    [InlineData(".jpeg")]
    [InlineData(".webp")]
    [InlineData(".PNG")]
    public async Task Every_output_format_can_be_read_back(string extension)
    {
        using var image = new PixelImage(40, 20, new Rgba32(180, 90, 60));
        var path = Path.Combine(root, "image" + extension);

        await image.SaveAsync(path);

        Assert.Equal(new Size(40, 20), PixelImage.ReadSize(path));
        using var loaded = await PixelImage.LoadAsync(path);
        var pixel = loaded[20, 10];
        Assert.InRange(pixel.R, 176, 184);
        Assert.InRange(pixel.G, 86, 94);
        Assert.InRange(pixel.B, 56, 64);
    }

    [Fact]
    public async Task Unsupported_output_is_refused_before_a_file_is_created()
    {
        using var image = new PixelImage(4, 4);
        var path = Path.Combine(root, "image.tiff");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => image.SaveAsync(path));

        Assert.Contains(".png", error.Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Damaged_files_are_rejected_not_padded()
    {
        using var image = new PixelImage(200, 200);
        for (var y = 0; y < 200; y++)
        {
            for (var x = 0; x < 200; x++)
            {
                image[x, y] = new Rgba32((byte)(x * 7), (byte)(y * 5), (byte)(x * y));
            }
        }

        var whole = Path.Combine(root, "whole.png");
        image.Save(whole);

        var truncated = Path.Combine(root, "truncated.png");
        var bytes = await File.ReadAllBytesAsync(whole);
        await File.WriteAllBytesAsync(truncated, bytes[..(bytes.Length / 2)]);

        var text = Path.Combine(root, "text.png");
        await File.WriteAllTextAsync(text, "not an image");

        await Assert.ThrowsAsync<InvalidDataException>(() => PixelImage.LoadAsync(truncated));
        await Assert.ThrowsAsync<InvalidDataException>(() => PixelImage.LoadAsync(text));
    }

    [Fact]
    public void A_flat_colour_survives_any_resize_unchanged()
    {
        for (var value = 0; value <= 255; value += 5)
        {
            var colour = new Rgba32((byte)value, (byte)(255 - value), 77);
            using var image = new PixelImage(50, 30, colour);
            using var smaller = Resampler.CropToFill(image, new Size(9, 11));
            using var larger = Resampler.Stretch(image, new Size(83, 61));

            foreach (var resized in new[] { smaller, larger })
            {
                for (var y = 0; y < resized.Height; y++)
                {
                    foreach (var pixel in resized.GetRow(y))
                    {
                        Assert.Equal(colour, pixel);
                    }
                }
            }
        }
    }

    [Fact]
    public void Downscaling_averages_light_not_gamma_encoded_bytes()
    {
        // A fine black-and-white checkerboard emits half the light of white: sRGB 188, not 128.
        using var image = new PixelImage(128, 128, new Rgba32(0, 0, 0));
        for (var y = 0; y < 128; y++)
        {
            for (var x = y % 2; x < 128; x += 2)
            {
                image[x, y] = new Rgba32(255, 255, 255);
            }
        }

        using var resized = Resampler.CropToFill(image, new Size(8, 8));

        Assert.InRange(resized[4, 4].G, 186, 190);
    }

    [Fact]
    public void Crop_keeps_the_centre_and_the_proportions()
    {
        // Red | green | blue thirds, wide image, square target: only the green centre may remain.
        using var image = new PixelImage(300, 100, new Rgba32(0, 200, 0));
        for (var y = 0; y < 100; y++)
        {
            image.GetRow(y)[..80].Fill(new Rgba32(200, 0, 0));
            image.GetRow(y)[220..].Fill(new Rgba32(0, 0, 200));
        }

        using var resized = Resampler.CropToFill(image, new Size(20, 20));

        Assert.Equal(new Rgba32(0, 200, 0), resized[0, 0]);
        Assert.Equal(new Rgba32(0, 200, 0), resized[19, 19]);
    }

    [Fact]
    public void Hidden_colour_of_transparent_pixels_does_not_bleed()
    {
        using var image = new PixelImage(64, 64, new Rgba32(0, 0, 255, 0));
        for (var y = 0; y < 64; y++)
        {
            image.GetRow(y)[..32].Fill(new Rgba32(255, 0, 0));
        }

        using var resized = Resampler.CropToFill(image, new Size(9, 9));

        for (var x = 0; x < 9; x++)
        {
            Assert.Equal(0, resized[x, 4].B);
        }
    }

    [Fact]
    public void Resizing_to_the_same_size_copies_the_pixels_verbatim()
    {
        using var image = new PixelImage(5, 5, new Rgba32(200, 40, 40, 0));
        using var copy = Resampler.CropToFill(image, new Size(5, 5));

        Assert.Equal(new Rgba32(200, 40, 40, 0), copy[2, 2]);
    }
}
