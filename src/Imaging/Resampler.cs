using System.Drawing;
using System.Numerics;

namespace gridart.Imaging;

/// <summary>
/// Lanczos3 resampling in linear light.
/// </summary>
/// <remarks>
/// Skia can resize too, but not like this: its filters average gamma-encoded bytes, which darkens every
/// downscaled photo, and it has no Lanczos kernel. Keeping a tile's colours is the core promise of this
/// project, so the resize is done here rather than delegated.
/// </remarks>
public static class Resampler
{
    private const int LanczosRadius = 3;

    /// <summary>
    /// Scales <paramref name="source"/> to cover <paramref name="size"/> and trims the overhang equally
    /// on both sides, so the content keeps its proportions.
    /// </summary>
    public static PixelImage CropToFill(PixelImage source, Size size)
    {
        var scale = Math.Max((double)size.Width / source.Width, (double)size.Height / source.Height);
        var width = size.Width / scale;
        var height = size.Height / scale;

        // Sequential: tiles are already loaded on every core.
        return Resample(
            source,
            new RectangleD((source.Width - width) / 2, (source.Height - height) / 2, width, height),
            size,
            bands: 1,
            CancellationToken.None);
    }

    /// <summary>Scales the whole image to exactly <paramref name="size"/>, using every core.</summary>
    public static PixelImage Stretch(
        PixelImage source, Size size, CancellationToken cancellationToken = default) =>
        Resample(
            source,
            new RectangleD(0, 0, source.Width, source.Height),
            size,
            // More bands than cores keeps the intermediate buffers small on a very large output.
            bands: Math.Min(size.Height, Environment.ProcessorCount * 4),
            cancellationToken);

    private readonly record struct RectangleD(double X, double Y, double Width, double Height);

    private static PixelImage Resample(
        PixelImage source, RectangleD region, Size size, int bands, CancellationToken cancellationToken)
    {
        var target = new PixelImage(size.Width, size.Height);
        try
        {
            if (source.Size == size)
            {
                // Nothing to resample, so nothing may change, not even by a rounding step.
                for (var y = 0; y < size.Height; y++)
                {
                    source.GetRow(y).CopyTo(target.GetRow(y));
                }

                return target;
            }

            var columns = Kernel.Build(source.Width, region.X, region.Width, size.Width);
            var rows = Kernel.Build(source.Height, region.Y, region.Height, size.Height);

            if (bands == 1)
            {
                ResampleBand(source, target, columns, rows, 0, size.Height);
            }
            else
            {
                Parallel.For(
                    0,
                    bands,
                    new ParallelOptions
                    {
                        CancellationToken = cancellationToken,
                        MaxDegreeOfParallelism = Environment.ProcessorCount,
                    },
                    band => ResampleBand(
                        source, target, columns, rows,
                        (int)((long)band * size.Height / bands),
                        (int)((long)(band + 1) * size.Height / bands)));
            }

            return target;
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Produces target rows <paramref name="fromRow"/>..<paramref name="toRow"/>: first every source row
    /// they need is resampled horizontally, then those are combined vertically. A row's value does not
    /// depend on which band it is in, so the output is the same on any number of cores.
    /// </summary>
    private static void ResampleBand(
        PixelImage source, PixelImage target, Kernel[] columns, Kernel[] rows, int fromRow, int toRow)
    {
        var width = target.Width;
        var firstSource = rows[fromRow].Start;
        var lastSource = rows[toRow - 1].Start + rows[toRow - 1].Weights.Length;

        var intermediate = new Vector4[lastSource - firstSource][];
        var linear = new Vector4[source.Width];

        for (var i = 0; i < intermediate.Length; i++)
        {
            ToLinearPremultiplied(source.GetRow(firstSource + i), linear);

            var line = intermediate[i] = new Vector4[width];
            for (var x = 0; x < width; x++)
            {
                var kernel = columns[x];
                var samples = linear.AsSpan(kernel.Start, kernel.Weights.Length);
                var sum = Vector4.Zero;

                for (var k = 0; k < samples.Length; k++)
                {
                    sum += samples[k] * kernel.Weights[k];
                }

                line[x] = sum;
            }
        }

        var accumulated = new Vector4[width];
        for (var y = fromRow; y < toRow; y++)
        {
            var kernel = rows[y];
            Array.Clear(accumulated);

            for (var k = 0; k < kernel.Weights.Length; k++)
            {
                var weight = kernel.Weights[k];
                var line = intermediate[kernel.Start - firstSource + k];

                for (var x = 0; x < accumulated.Length; x++)
                {
                    accumulated[x] += line[x] * weight;
                }
            }

            FromLinearPremultiplied(accumulated, target.GetRow(y));
        }
    }

    /// <summary>
    /// Weighting by alpha keeps the hidden colour of transparent pixels from bleeding into their
    /// visible neighbours.
    /// </summary>
    private static void ToLinearPremultiplied(ReadOnlySpan<Rgba32> row, Span<Vector4> linear)
    {
        for (var x = 0; x < row.Length; x++)
        {
            var p = row[x];
            linear[x] = new Vector4(
                ColorMath.SrgbToLinear(p.R),
                ColorMath.SrgbToLinear(p.G),
                ColorMath.SrgbToLinear(p.B),
                1f) * (p.A / 255f);
        }
    }

    private static void FromLinearPremultiplied(ReadOnlySpan<Vector4> linear, Span<Rgba32> row)
    {
        for (var x = 0; x < row.Length; x++)
        {
            var v = linear[x];
            var alpha = (byte)Math.Clamp(MathF.Round(v.W * 255f), 0f, 255f);

            row[x] = alpha == 0
                ? default
                : new Rgba32(
                    ColorMath.LinearToSrgb(v.X / v.W),
                    ColorMath.LinearToSrgb(v.Y / v.W),
                    ColorMath.LinearToSrgb(v.Z / v.W),
                    alpha);
        }
    }

    /// <summary>The source samples that make up one target pixel along one axis.</summary>
    private readonly record struct Kernel(int Start, float[] Weights)
    {
        public static Kernel[] Build(int sourceLength, double offset, double length, int targetLength)
        {
            var step = length / targetLength;

            // Widened when shrinking so every source pixel contributes; never narrowed when enlarging.
            var scale = Math.Max(1d, step);
            var radius = LanczosRadius * scale;
            var kernels = new Kernel[targetLength];

            for (var i = 0; i < targetLength; i++)
            {
                var centre = offset + (i + 0.5) * step - 0.5;
                var first = Math.Clamp((int)Math.Ceiling(centre - radius), 0, sourceLength - 1);
                var last = Math.Clamp((int)Math.Floor(centre + radius), first, sourceLength - 1);

                var raw = new double[last - first + 1];
                var sum = 0d;
                for (var k = 0; k < raw.Length; k++)
                {
                    raw[k] = Lanczos((first + k - centre) / scale);
                    sum += raw[k];
                }

                // Normalised, so a flat colour stays exactly that colour, also at the edges.
                kernels[i] = new Kernel(first, Array.ConvertAll(raw, w => (float)(w / sum)));
            }

            return kernels;
        }

        private static double Lanczos(double x)
        {
            x = Math.Abs(x);
            if (x < 1e-8)
            {
                return 1d;
            }

            if (x >= LanczosRadius)
            {
                return 0d;
            }

            var px = Math.PI * x;
            return LanczosRadius * Math.Sin(px) * Math.Sin(px / LanczosRadius) / (px * px);
        }
    }
}
