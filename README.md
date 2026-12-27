# 🖼️ GridArt

**Photomosaics that hold up at both distances.** Give GridArt one base image and a folder of photos.
Zoomed out, the result looks like the base image; zoomed in, every cell is one of your own photos.

![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4) ![License: MIT](https://img.shields.io/badge/license-MIT-green)

```bash
dotnet run --project src --no-launch-profile -- ./base.jpg ./photos -n 80 -s 48 -f
```

## What makes it different

- 🎨 **Your photos keep their own colours.** Many mosaic tools quietly tint each tile toward the target. GridArt does not, unless you ask for it with `--color-adjust`.
- 1️⃣ **One photo, one cell.** No image is reused by default. If the folder is too small to fill the grid, the limit is raised by the smallest amount that works, and the run says so.
- 📐 **Tiles are shaped like the base image,** so landscape photos are not cropped to squares.
- 👁️ **Matching follows perception.** Cells are compared in CIELAB, patch by patch, so structure counts as well as average colour.
- 📏 **Likeness is measured.** Every run ends with a mean ΔE (CIE76) between the mosaic and the base image.
- ⏯️ **Interrupted runs resume.** Decoded tiles are cached as they load, and preview images appear while you wait.

## How it works

```mermaid
flowchart LR
    B[Base image] --> A[Split into n × n cells<br/>and fingerprint each in CIELAB]
    P[Photo folder] --> L[Decode, resize, crop<br/>in parallel]
    L <--> C[(Tile cache)]
    L --> F[Fingerprint each tile]
    A --> M{Match}
    F --> M
    M --> R[Render tiles<br/>pixel for pixel]
    R --> O[Mosaic + mean ΔE]
    L -. every 60 s .-> S[Preview: stage-NNN]
```

The grid is always `n × n`. The cells carry the aspect ratio of the base image, so a square grid of
base-shaped cells is what gives the whole mosaic the right proportions.

## Getting started

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
git clone git@github.com:fuszenecker/GridArt.git
cd GridArt
dotnet build
dotnet run --project src --no-launch-profile -- --help
```

The mosaic is written beside the base image as `<base-image>.mosaic.png`. The exit code is 0 on
success and 1 on failure.

**Supported files:** reads PNG, JPEG, BMP, GIF and WebP; writes PNG, JPEG and WebP.

### How many photos do I need?

One per cell, so `n²`:

| `--tiles-across` | Photos for no reuse | Output size, long edge, at `-s 48` |
| ---: | ---: | ---: |
| 32 tiles | 1,024 photos | 1,536 px |
| 64 tiles (default) | 4,096 photos | 3,072 px |
| 80 tiles | 6,400 photos | 3,840 px |
| 120 tiles | 14,400 photos | 5,760 px |

## Options

| Option | Default | Effect |
| --- | --- | --- |
| `-o`, `--output <path>` | `<base>.mosaic.png` | Output file |
| `-n`, `--tiles-across <n>` | 64 tiles | Tiles per axis |
| `-s`, `--tile-size <px>` | 48 px | Longer edge of a tile |
| `-g`, `--signature-grid <n>` | 3 patches | Match patches per axis; 1 compares average colour only |
| `-c`, `--color-adjust <0-1>` | 0 (off) | Tint tiles toward the base image |
| `-r`, `--max-reuse <n>` | 1 use | Placements allowed per photo; 0 = unlimited |
| `-d`, `--repeat-distance <n>` | 2 cells | Minimum distance between two uses of one photo; never relaxed |
| `--recursive <bool>` | true | Scan subfolders |
| `-f`, `--overwrite` | off | Replace an existing output file |
| `--stage-interval <s>` | 60 s | Time between previews; 0 = off |
| `--no-cache`, `--clear-cache`, `--cache-dir <path>` | cache on | Tile cache control |
| `-q`, `--quiet` | off | Hide progress |

Every option can also be set in `appsettings.json` or through the environment, for example
`Mosaic__TilesAcross=80`.

### Tuning

| You want | Try |
| --- | --- |
| A better likeness from far away | More tiles (`-n`), more photos, or a little tint (`-c 0.2`) |
| More detail up close | Larger tiles (`-s 96`) |
| A good result from a small photo collection | Fewer tiles (`-n 32`), or `-r 0 -d 4` to allow reuse but keep repeats apart |

## The tile cache

Decoding thousands of full-size photos is the slowest part of a run, so cell-sized tiles are stored in
the local application data folder (`%LOCALAPPDATA%\GridArt\cache` on Windows, usually
`~/.local/share/GridArt/cache` on Linux). Each tile is appended as soon as it is ready. Stop a run half
way and the next one continues from there. Changing the base image's proportions or `--tile-size`
needs new tiles; changing any other option does not.

## Development

```bash
dotnet test
```

The suite has 127 tests. Among other things, they check that a default run reproduces source pixels
exactly, that repeat distance is honoured across the whole grid, and that the cache never changes the
output.

[`AGENTS.md`](AGENTS.md) records the design decisions in depth: the reasoning, the measurements, and
the bugs that led to each rule. Read it before changing the matching, resizing or cache code.

| Path | Contents |
| --- | --- |
| `src/Imaging/MosaicBuilder.cs` | Grid sizing, matching, rendering, scoring |
| `src/Imaging/TileLibrary.cs`, `TileCache.cs` | Parallel loading and the on-disk cache |
| `src/Imaging/PixelImage.cs`, `Resampler.cs` | Reading and writing images, resizing in linear light |
| `src/Imaging/ColorMath.cs`, `ColorSignature.cs` | sRGB ↔ linear ↔ CIELAB, fingerprints |
| `src/CommandLine.cs`, `MosaicOptions.cs` | Options |
| `tests/gridart.Tests/` | xUnit tests |

## License

[MIT](LICENSE). Images are read and written with [SkiaSharp](https://github.com/mono/SkiaSharp), also under the MIT license.
