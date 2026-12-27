using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;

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

    /// <summary>Source rows added per pass; the signature of <see cref="AddWeighted"/> depends on it.</summary>
    private const int RowsPerPass = 4;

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
            // More bands than cores, so that no core sits idle while the last band finishes.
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
    /// Produces target rows <paramref name="fromRow"/>..<paramref name="toRow"/>. A row's value does not
    /// depend on which band it is in, so the output is the same on any number of cores.
    /// </summary>
    /// <remarks>
    /// The vertical pass comes first because it is the one that vectorises well: whole source rows are
    /// added to the target rows they contribute to, at full SIMD width, and the horizontal pass is left
    /// with only the few target rows. Source rows are streamed, so each is converted once and only the
    /// target rows still in progress are in memory.
    /// </remarks>
    private static void ResampleBand(
        PixelImage source, PixelImage target, Kernel[] columns, Kernel[] rows, int fromRow, int toRow)
    {
        var batch = new Vector4[RowsPerPass][];
        for (var i = 0; i < batch.Length; i++)
        {
            batch[i] = new Vector4[source.Width];
        }

        var scaled = new Vector4[target.Width];
        var inProgress = new Vector4[]?[toRow - fromRow];
        var spare = new Stack<Vector4[]>();
        var oldest = fromRow;

        var end = rows[toRow - 1].End;
        for (var first = rows[fromRow].Start; first < end; first += RowsPerPass)
        {
            var next = Math.Min(end, first + RowsPerPass);
            for (var sourceRow = first; sourceRow < next; sourceRow++)
            {
                ToLinearPremultiplied(source.GetRow(sourceRow), batch[sourceRow - first]);
            }

            // Kernels start and end in row order, so the target rows using this batch are consecutive,
            // and the oldest is always the first to be complete.
            for (var y = oldest; y < toRow && rows[y].Start < next; y++)
            {
                var kernel = rows[y];
                var sum = inProgress[y - fromRow];
                if (sum is null)
                {
                    if (spare.TryPop(out sum))
                    {
                        Array.Clear(sum);
                    }
                    else
                    {
                        sum = new Vector4[source.Width];
                    }

                    inProgress[y - fromRow] = sum;
                }

                AddWeighted(
                    sum, batch,
                    kernel.WeightAt(first), kernel.WeightAt(first + 1),
                    kernel.WeightAt(first + 2), kernel.WeightAt(first + 3));

                if (kernel.End <= next)
                {
                    ResampleRow(sum, scaled, columns);
                    FromLinearPremultiplied(scaled, target.GetRow(y));

                    inProgress[y - fromRow] = null;
                    spare.Push(sum);
                    oldest = y + 1;
                }
            }
        }
    }

    /// <summary>
    /// Adds four weighted rows to <paramref name="sum"/> in one pass, which costs a quarter of the
    /// memory traffic of adding them one by one. Rows outside the kernel have weight zero.
    /// </summary>
    /// <remarks>
    /// Deliberately without fused multiply-add: this way the result does not depend on the vector width
    /// or instruction set of the machine.
    /// </remarks>
    private static void AddWeighted(
        Vector4[] sum, Vector4[][] batch, float weight0, float weight1, float weight2, float weight3)
    {
        var target = MemoryMarshal.Cast<Vector4, float>(sum.AsSpan());
        var row0 = MemoryMarshal.Cast<Vector4, float>(batch[0].AsSpan())[..target.Length];
        var row1 = MemoryMarshal.Cast<Vector4, float>(batch[1].AsSpan())[..target.Length];
        var row2 = MemoryMarshal.Cast<Vector4, float>(batch[2].AsSpan())[..target.Length];
        var row3 = MemoryMarshal.Cast<Vector4, float>(batch[3].AsSpan())[..target.Length];

        var wide = MemoryMarshal.Cast<float, Vector<float>>(target);
        var wide0 = MemoryMarshal.Cast<float, Vector<float>>(row0)[..wide.Length];
        var wide1 = MemoryMarshal.Cast<float, Vector<float>>(row1)[..wide.Length];
        var wide2 = MemoryMarshal.Cast<float, Vector<float>>(row2)[..wide.Length];
        var wide3 = MemoryMarshal.Cast<float, Vector<float>>(row3)[..wide.Length];

        for (var i = 0; i < wide.Length; i++)
        {
            wide[i] += wide0[i] * weight0 + wide1[i] * weight1 + (wide2[i] * weight2 + wide3[i] * weight3);
        }

        for (var i = wide.Length * Vector<float>.Count; i < target.Length; i++)
        {
            target[i] += row0[i] * weight0 + row1[i] * weight1 + (row2[i] * weight2 + row3[i] * weight3);
        }
    }

    private static void ResampleRow(Vector4[] row, Vector4[] scaled, Kernel[] columns)
    {
        for (var x = 0; x < scaled.Length; x++)
        {
            var weights = columns[x].Weights;
            var samples = row.AsSpan(columns[x].Start, weights.Length);
            var sum = Vector4.Zero;

            for (var k = 0; k < samples.Length; k++)
            {
                sum += samples[k] * weights[k];
            }

            scaled[x] = sum;
        }
    }

    /// <summary>
    /// Weighting by alpha keeps the hidden colour of transparent pixels from bleeding into their
    /// visible neighbours.
    /// </summary>
    private static void ToLinearPremultiplied(ReadOnlySpan<Rgba32> row, Span<Vector4> linear)
    {
        var toLinear = ColorMath.SrgbToLinearTable;
        linear = linear[..row.Length];

        for (var x = 0; x < row.Length; x++)
        {
            var p = row[x];
            ref var value = ref linear[x];
            value.X = toLinear[p.R];
            value.Y = toLinear[p.G];
            value.Z = toLinear[p.B];
            value.W = 1f;

            // Photos are opaque, so the common case skips the multiplication.
            if (p.A != byte.MaxValue)
            {
                value *= p.A / 255f;
            }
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
        /// <summary>One past the last source sample.</summary>
        public int End => Start + Weights.Length;

        /// <summary>The weight of a source sample; zero outside the kernel.</summary>
        public float WeightAt(int sample)
        {
            var index = sample - Start;
            return (uint)index < (uint)Weights.Length ? Weights[index] : 0f;
        }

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
