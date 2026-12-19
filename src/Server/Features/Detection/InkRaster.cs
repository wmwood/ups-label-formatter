using Server.Contracts;
using SkiaSharp;

namespace Server.Features.Detection;

// Keep one byte per source pixel. Visiting a dark pixel changes its state but
// preserves the original mask for the structural checks that follow.
internal sealed class InkRaster
{
    private readonly byte[] pixels;
    private readonly record struct Run(int Left, int Right, int Y);

    public InkRaster(SKBitmap bitmap, CancellationToken cancellationToken)
    {
        Width = bitmap.Width;
        Height = bitmap.Height;
        pixels = new byte[checked(Width * Height)];
        var bytes = bitmap.GetPixelSpan();
        var opaque = bitmap.AlphaType == SKAlphaType.Opaque;
        var premultiplied = bitmap.AlphaType == SKAlphaType.Premul;
        var direct = bitmap.ColorType is SKColorType.Bgra8888 or SKColorType.Rgba8888
            && bytes.Length >= (long)bitmap.RowBytes * Height;
        for (var y = 0; y < Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = direct ? bytes.Slice(y * bitmap.RowBytes, Width * 4) : default;
            for (var x = 0; x < Width; x++)
            {
                var offset = x * 4;
                bool dark;
                if (direct)
                {
                    var r = row[offset + (bitmap.ColorType == SKColorType.Bgra8888 ? 2 : 0)];
                    var b = row[offset + (bitmap.ColorType == SKColorType.Bgra8888 ? 0 : 2)];
                    dark = IsDark(r, row[offset + 1], b, opaque ? 255 : row[offset + 3], premultiplied);
                }
                else
                {
                    var color = bitmap.GetPixel(x, y);
                    dark = IsDark(color.Red, color.Green, color.Blue, color.Alpha, false);
                }

                if (dark)
                {
                    pixels[y * Width + x] = 1;
                }
            }
        }
    }

    public int Width { get; }
    public int Height { get; }

    public bool IsInk(int x, int y) => pixels[y * Width + x] != 0;

    private static bool IsDark(int red, int green, int blue, int alpha, bool premultiplied)
    {
        var luminance = (77 * red + 150 * green + 29 * blue) / 256;
        var overWhite = (premultiplied ? luminance : luminance * alpha / 255) + 255 - alpha;
        return overWhite < 146;
    }

    public IEnumerable<PixelBounds> FindOutlines(CancellationToken cancellationToken)
    {
        var pending = new Queue<Run>();
        for (var y = 0; y < Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var x = 0; x < Width; x++)
            {
                if (pixels[y * Width + x] != 1)
                {
                    continue;
                }

                var start = VisitRun(x, y);
                x = start.Right - 1;
                var left = start.Left;
                var right = start.Right;
                var top = y;
                var bottom = y + 1;
                pending.Enqueue(start);
                while (pending.TryDequeue(out var run))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    left = Math.Min(left, run.Left);
                    right = Math.Max(right, run.Right);
                    top = Math.Min(top, run.Y);
                    bottom = Math.Max(bottom, run.Y + 1);
                    VisitNeighbors(run, run.Y - 1, pending);
                    VisitNeighbors(run, run.Y + 1, pending);
                }

                if (right - left >= 64 && bottom - top >= 64)
                {
                    yield return new PixelBounds(left, top, right, bottom);
                }
            }
        }
    }

    private void VisitNeighbors(Run run, int y, Queue<Run> pending)
    {
        if (y < 0 || y >= Height)
        {
            return;
        }

        for (var x = run.Left; x < run.Right; x++)
        {
            if (pixels[y * Width + x] != 1)
            {
                continue;
            }

            var neighbor = VisitRun(x, y);
            pending.Enqueue(neighbor);
            x = neighbor.Right - 1;
        }
    }

    private Run VisitRun(int x, int y)
    {
        var row = y * Width;
        var left = x;
        var right = x + 1;
        while (left > 0 && pixels[row + left - 1] == 1)
        {
            left--;
        }

        while (right < Width && pixels[row + right] == 1)
        {
            right++;
        }

        Array.Fill(pixels, (byte)2, row + left, right - left);
        return new Run(left, right, y);
    }
}
