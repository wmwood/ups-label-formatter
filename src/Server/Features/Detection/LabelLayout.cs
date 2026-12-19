using System.Numerics;
using Server.Contracts;

namespace Server.Features.Detection;

internal sealed class LabelLayout(InkRaster ink, PixelBounds bounds, bool sideways)
{
    private int Width => sideways ? bounds.Height : bounds.Width;
    private int Height => sideways ? bounds.Width : bounds.Height;

    private readonly record struct Rule(int First, int Last);

    internal readonly record struct Evidence(int Dividers, bool HasBarRegion, QuarterTurn? Correction);

    public Evidence Inspect(CancellationToken cancellationToken)
    {
        var rules = new List<Rule>();
        var previousDivider = false;
        var signature = 0UL;
        var barStart = 0;
        var barLength = 0;
        var firstHalfBars = 0;
        var secondHalfBars = 0;
        var firstHalfBarY = 0;
        var secondHalfBarY = 0;
        var xStart = Math.Max(2, Width / 14);
        var xEnd = Width - xStart;

        for (var y = Math.Max(2, Height / 30); y < Height - Math.Max(2, Height / 30); y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var darkness = 0;
            var changes = 0;
            var firstInk = xEnd;
            var lastInk = xStart;
            var previousInk = false;
            for (var x = xStart; x < xEnd; x++)
            {
                var currentInk = IsInk(x, y);
                if (currentInk != previousInk)
                {
                    changes++;
                    previousInk = currentInk;
                }

                if (currentInk)
                {
                    darkness++;
                    firstInk = Math.Min(firstInk, x);
                    lastInk = x;
                }
            }

            var divider = darkness >= (xEnd - xStart) * 0.88;
            if (divider)
            {
                if (previousDivider)
                {
                    rules[^1] = rules[^1] with { Last = y };
                }
                else
                {
                    rules.Add(new Rule(y, y));
                }
            }

            previousDivider = divider;
            var looksLikeBars = changes >= 28 && lastInk - firstInk >= Width * 0.35
                && darkness >= Width * 0.13 && darkness <= Width * 0.65;
            if (!looksLikeBars)
            {
                barLength = 0;
                continue;
            }

            // Repeated dark/light transitions across neighboring rows distinguish a
            // barcode from isolated rows of text. No payload is read or retained.
            var sample = RowSignature(y, xStart, xEnd);
            if (barLength == 0 || BitOperations.PopCount(sample ^ signature) > 5)
            {
                barStart = y;
                barLength = 0;
                signature = sample;
            }

            barLength++;
            var center = barStart + barLength / 2;
            if (center < Height / 2 && barLength > firstHalfBars)
            {
                firstHalfBars = barLength;
                firstHalfBarY = center;
            }
            else if (center >= Height / 2 && barLength > secondHalfBars)
            {
                secondHalfBars = barLength;
                secondHalfBarY = center;
            }
        }

        var minimumBarcodeHeight = Math.Max(4, Height / 35);
        var upper = firstHalfBars >= minimumBarcodeHeight;
        var lower = secondHalfBars >= minimumBarcodeHeight;
        QuarterTurn? correction = null;
        if (upper != lower && HasCompletePanelSequence(rules, upper ? firstHalfBarY : secondHalfBarY, upper, cancellationToken))
        {
            correction = (sideways, upper) switch
            {
                (false, false) => QuarterTurn.None,
                (false, true) => QuarterTurn.Clockwise180,
                (true, false) => QuarterTurn.Clockwise90,
                (true, true) => QuarterTurn.Clockwise270
            };
        }

        return new Evidence(rules.Count, upper || lower, correction);
    }

    private bool HasCompletePanelSequence(
        List<Rule> rules, int barcodeY, bool upsideDown, CancellationToken cancellationToken)
    {
        // The box must enclose end panels beyond the layout rules. A crop
        // through an internal rule can look like a solid outer edge but removes
        // the header-side rule or the rule between the barcode and footer.
        var split = rules.FindIndex(rule => rule.First > barcodeY);
        if (split < 1 || (upsideDown ? rules.Count - split : split) < 3)
        {
            return false;
        }

        var adjacent = upsideDown ? split : split - 2;
        if (HasPanelDivider(rules, adjacent, cancellationToken))
        {
            return true;
        }

        // A shorter service band can separate the divided routing panel from
        // the tracking barcode. Both panels must still be bounded by rules.
        var routing = adjacent + (upsideDown ? 1 : -1);
        return PanelHeight(adjacent) < PanelHeight(routing)
            && HasPanelDivider(rules, routing, cancellationToken);

        int PanelHeight(int index) => rules[index + 1].First - rules[index].Last - 1;
    }

    private bool HasPanelDivider(List<Rule> rules, int first, CancellationToken cancellationToken)
    {
        var top = rules[first].Last;
        var bottom = rules[first + 1].First;
        var gap = bottom - top - 1;
        if (gap < 3)
        {
            return false;
        }

        // Two rules around the central panel must be joined by an internal
        // divider. Confirm the connection between the actual rule positions.
        for (var x = Width / 6; x < Width - Width / 6; x++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dark = 0;
            for (var y = top + 1; y < bottom; y++)
            {
                if (IsInk(x, y))
                {
                    dark++;
                }
            }

            if (dark >= gap * 0.92 && IsInk(x, top) && IsInk(x, bottom))
            {
                return true;
            }
        }

        return false;
    }

    public bool HasOuterBorder() =>
        HorizontalBorder(bounds.Top) && HorizontalBorder(bounds.Bottom - 1)
        && VerticalBorder(bounds.Left) && VerticalBorder(bounds.Right - 1);

    public bool MissingBorderAtImageEdge() =>
        (bounds.Left == 0 && !VerticalBorder(bounds.Left))
        || (bounds.Right == ink.Width && !VerticalBorder(bounds.Right - 1))
        || (bounds.Top == 0 && !HorizontalBorder(bounds.Top))
        || (bounds.Bottom == ink.Height && !HorizontalBorder(bounds.Bottom - 1));

    private bool HorizontalBorder(int y)
    {
        var dark = 0;
        for (var x = bounds.Left; x < bounds.Right; x++)
        {
            if (ink.IsInk(x, y))
            {
                dark++;
            }
        }

        return dark >= bounds.Width * 0.92;
    }

    private bool VerticalBorder(int x)
    {
        var dark = 0;
        for (var y = bounds.Top; y < bounds.Bottom; y++)
        {
            if (ink.IsInk(x, y))
            {
                dark++;
            }
        }

        return dark >= bounds.Height * 0.92;
    }

    private ulong RowSignature(int y, int start, int end)
    {
        var signature = 0UL;
        for (var bit = 0; bit < 64; bit++)
        {
            if (IsInk(start + bit * (end - start) / 64, y))
            {
                signature |= 1UL << bit;
            }
        }

        return signature;
    }

    // Rotate a landscape candidate 90 degrees clockwise for inspection. A
    // barcode above its midpoint means another half turn is required.
    private bool IsInk(int x, int y) => sideways
        ? ink.IsInk(bounds.Left + y, bounds.Bottom - 1 - x)
        : ink.IsInk(bounds.Left + x, bounds.Top + y);
}
