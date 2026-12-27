using System.Drawing;
using gridart.Imaging;

namespace gridart.Tests;

/// <summary>
/// Compares <see cref="Resampler"/>, which is written for speed, with a direct evaluation of the
/// Lanczos3 definition that is written to be obviously right.
/// </summary>
public class ResamplerReferenceTests
{
    [Theory]
    [InlineData(61, 47, 9, 7)]     // strong reduction, sizes that are no multiple of the batch
    [InlineData(61, 47, 50, 45)]   // slight reduction
    [InlineData(13, 9, 40, 31)]    // enlargement
    [InlineData(3, 2, 5, 8)]       // fewer source rows than one batch
    [InlineData(1, 1, 4, 3)]
    [InlineData(40, 5, 1, 1)]
    public void Matches_the_definition(int width, int height, int targetWidth, int targetHeight)
    {
        var random = new Random(1);
        using var source = new PixelImage(width, height);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                source[x, y] = new Rgba32(
                    (byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256),
                    (byte)(random.Next(4) == 0 ? random.Next(128, 256) : 255));
            }
        }

        using var actual = Resampler.Stretch(source, new Size(targetWidth, targetHeight));

        for (var y = 0; y < targetHeight; y++)
        {
            for (var x = 0; x < targetWidth; x++)
            {
                var expected = Reference(source, x, y, targetWidth, targetHeight);
                var pixel = actual[x, y];

                Assert.InRange(pixel.R - expected.R, -1, 1);
                Assert.InRange(pixel.G - expected.G, -1, 1);
                Assert.InRange(pixel.B - expected.B, -1, 1);
                Assert.InRange(pixel.A - expected.A, -1, 1);
            }
        }
    }

    private static Rgba32 Reference(PixelImage source, int x, int y, int targetWidth, int targetHeight)
    {
        double r = 0, g = 0, b = 0, a = 0, sum = 0;
        for (var sy = 0; sy < source.Height; sy++)
        {
            var wy = Weight(sy, y, source.Height, targetHeight);
            for (var sx = 0; sx < source.Width; sx++)
            {
                var weight = wy * Weight(sx, x, source.Width, targetWidth);
                var p = source[sx, sy];
                var alpha = weight * p.A / 255d;
                r += ColorMath.SrgbToLinear(p.R) * alpha;
                g += ColorMath.SrgbToLinear(p.G) * alpha;
                b += ColorMath.SrgbToLinear(p.B) * alpha;
                a += alpha;
                sum += weight;
            }
        }

        return new Rgba32(
            ColorMath.LinearToSrgb((float)(r / a)),
            ColorMath.LinearToSrgb((float)(g / a)),
            ColorMath.LinearToSrgb((float)(b / a)),
            (byte)Math.Clamp(Math.Round(a / sum * 255), 0, 255));
    }

    private static double Weight(int sample, int target, int sourceLength, int targetLength)
    {
        var step = (double)sourceLength / targetLength;
        var distance = Math.Abs(sample + 0.5 - (target + 0.5) * step) / Math.Max(1, step);

        return distance switch
        {
            0 => 1,
            >= 3 => 0,
            _ => Math.Sin(Math.PI * distance) / (Math.PI * distance)
                * Math.Sin(Math.PI * distance / 3) / (Math.PI * distance / 3),
        };
    }
}
