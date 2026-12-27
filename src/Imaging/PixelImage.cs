using System.Drawing;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace gridart.Imaging;

/// <summary>One 8-bit sRGB pixel with straight (not premultiplied) alpha, in memory order R, G, B, A.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public readonly record struct Rgba32(byte R, byte G, byte B, byte A = byte.MaxValue);

/// <summary>
/// An RGBA bitmap in native memory. SkiaSharp decodes, encodes and owns the buffer; everything that
/// touches colour — resampling, compositing, measuring — is done by this project on the raw rows.
/// </summary>
/// <remarks>
/// Alpha is always <see cref="SKAlphaType.Unpremul"/> and no colour space is attached, so Skia hands
/// over the bytes stored in the file and writes back the bytes it is given. Premultiplying would
/// destroy the colour of transparent pixels, and a colour space would invite conversions.
/// </remarks>
public sealed class PixelImage : IDisposable
{
    /// <summary>Quality for the lossy output formats.</summary>
    private const int LossyQuality = 75;

    private static readonly HashSet<string> ReadableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp",
    };

    private static readonly HashSet<string> WritableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp",
    };

    private readonly SKBitmap bitmap;
    private readonly unsafe byte* pixels;

    /// <summary>Creates a fully transparent black image.</summary>
    public unsafe PixelImage(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);

        bitmap = new SKBitmap();
        if (!bitmap.TryAllocPixels(InfoFor(width, height)))
        {
            bitmap.Dispose();
            throw new InvalidOperationException(
                $"Could not allocate a {width}x{height} image. Lower --tiles-across or --tile-size.");
        }

        pixels = (byte*)bitmap.GetPixels();
        Width = width;
        Height = height;
    }

    /// <summary>Creates an image filled with one colour.</summary>
    public PixelImage(int width, int height, Rgba32 fill)
        : this(width, height)
    {
        for (var y = 0; y < height; y++)
        {
            GetRow(y).Fill(fill);
        }
    }

    public static IReadOnlySet<string> SupportedInputExtensions => ReadableExtensions;

    public static IReadOnlySet<string> SupportedOutputExtensions => WritableExtensions;

    public int Width { get; }

    public int Height { get; }

    public Size Size => new(Width, Height);

    public Rectangle Bounds => new(0, 0, Width, Height);

    public Rgba32 this[int x, int y]
    {
        get => GetRow(y)[x];
        set => GetRow(y)[x] = value;
    }

    /// <summary>
    /// One row of pixels. Rows do not overlap, so threads may read any row and write distinct ones.
    /// </summary>
    public unsafe Span<Rgba32> GetRow(int y)
    {
        ObjectDisposedException.ThrowIf(bitmap.Handle == IntPtr.Zero, this);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, Height);

        return new Span<Rgba32>(pixels + (long)y * Width * sizeof(Rgba32), Width);
    }

    /// <summary>Reads an image's dimensions from its header, without decoding any pixels.</summary>
    public static Size ReadSize(string path)
    {
        using var stream = File.OpenRead(path);
        using var codec = SKCodec.Create(stream) ?? throw NotAnImage(path);
        return new Size(codec.Info.Width, codec.Info.Height);
    }

    /// <summary>Decodes an image file; for an animation, its first frame.</summary>
    public static async Task<PixelImage> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        return Decode(bytes, path);
    }

    /// <summary>Wraps raw RGBA bytes, as produced by <see cref="CopyPixelsTo"/>.</summary>
    public static PixelImage FromPixels(ReadOnlySpan<byte> source, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(source.Length, (long)width * height * 4);

        var image = new PixelImage(width, height);
        for (var y = 0; y < height; y++)
        {
            var row = MemoryMarshal.AsBytes(image.GetRow(y));
            source.Slice(y * row.Length, row.Length).CopyTo(row);
        }

        return image;
    }

    /// <summary>Copies every pixel out as raw RGBA bytes, top row first.</summary>
    public void CopyPixelsTo(Span<byte> destination)
    {
        for (var y = 0; y < Height; y++)
        {
            var row = MemoryMarshal.AsBytes(GetRow(y));
            row.CopyTo(destination[(y * row.Length)..]);
        }
    }

    /// <summary>Writes the image in the format named by the file extension.</summary>
    public async Task SaveAsync(string path, CancellationToken cancellationToken = default)
    {
        EnsureWritable(path);
        await Task.Run(() => Save(path), cancellationToken);
    }

    public void Save(string path)
    {
        EnsureWritable(path);
        using var stream = File.Create(path);
        Encode(stream, Path.GetExtension(path));
    }

    /// <summary>Encodes to <paramref name="stream"/> in the format of <paramref name="extension"/>.</summary>
    public unsafe void Encode(Stream stream, string extension)
    {
        using var pixmap = new SKPixmap(InfoFor(Width, Height), (IntPtr)pixels);

        var written = extension.ToLowerInvariant() switch
        {
            ".png" => pixmap.Encode(stream, SKEncodedImageFormat.Png, 100),
            ".jpg" or ".jpeg" => pixmap.Encode(stream, SKEncodedImageFormat.Jpeg, LossyQuality),
            ".webp" => pixmap.Encode(stream, SKEncodedImageFormat.Webp, LossyQuality),
            _ => throw UnsupportedOutput(extension),
        };

        GC.KeepAlive(this);

        if (!written)
        {
            throw new InvalidOperationException(
                $"Could not encode a {Width}x{Height} image as {extension}. JPEG and WebP have maximum " +
                "dimensions (65,535 px and 16,383 px); use .png for larger mosaics.");
        }
    }

    /// <summary>Throws when the extension of <paramref name="path"/> is not a format this can write.</summary>
    public static void EnsureWritable(string path)
    {
        var extension = Path.GetExtension(path);
        if (!WritableExtensions.Contains(extension))
        {
            throw UnsupportedOutput(extension);
        }
    }

    public void Dispose() => bitmap.Dispose();

    private static unsafe PixelImage Decode(byte[] bytes, string path)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw NotAnImage(path);

        var image = new PixelImage(codec.Info.Width, codec.Info.Height);
        try
        {
            // Anything but Success is refused, including IncompleteInput: Skia fills the missing part
            // of a truncated file with a flat colour, and that is not the photo.
            var result = codec.GetPixels(InfoFor(image.Width, image.Height), (IntPtr)image.pixels);
            if (result != SKCodecResult.Success)
            {
                throw new InvalidDataException($"The image could not be decoded ({result}): '{path}'.");
            }

            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static SKImageInfo InfoFor(int width, int height) =>
        new(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);

    private static InvalidDataException NotAnImage(string path) =>
        new($"Not a supported image: '{path}'. Supported formats: {Join(ReadableExtensions)}.");

    private static InvalidOperationException UnsupportedOutput(string extension) =>
        new($"Cannot write '{extension}' files. Use one of these output extensions: {Join(WritableExtensions)}.");

    private static string Join(IEnumerable<string> extensions) =>
        string.Join(", ", extensions.Order(StringComparer.OrdinalIgnoreCase));
}
