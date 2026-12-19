using Server.Contracts;

namespace Server.Features.Detection;

public sealed class LabelDetector : ILabelDetector
{
    private const int MaximumPixels = 32_000_000;
    private const int MaximumOutlines = 192;

    public DetectionOutcome Detect(PageRaster page, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bitmap = page.Bitmap;
        if ((long)bitmap.Width * bitmap.Height > MaximumPixels)
        {
            return new([], [TooComplex()]);
        }

        var ink = new InkRaster(bitmap, cancellationToken);
        var labels = new List<LabelCandidate>();
        var ambiguous = false;
        var clipped = false;
        var maximumReached = false;
        var inspected = 0;
        // Components are disjoint but their bounding boxes can overlap. Limit
        // rescanning work even when a page contains densely nested outlines.
        var remainingArea = 3L * bitmap.Width * bitmap.Height;
        foreach (var bounds in ink.FindOutlines(cancellationToken))
        {
            remainingArea -= (long)bounds.Width * bounds.Height;
            if (++inspected > MaximumOutlines || remainingArea < 0)
            {
                maximumReached = true;
                break;
            }

            var sideways = bounds.Width > bounds.Height;
            var layout = new LabelLayout(ink, bounds, sideways);
            var evidence = layout.Inspect(cancellationToken);
            var hasLabelFeatures = evidence.Dividers >= 2 && evidence.HasBarRegion;
            if (!layout.HasOuterBorder())
            {
                if (hasLabelFeatures && layout.MissingBorderAtImageEdge())
                {
                    clipped = true;
                }
                else if (evidence.HasBarRegion || new LabelLayout(ink, bounds, !sideways).Inspect(cancellationToken).HasBarRegion)
                {
                    ambiguous = true;
                }

                continue;
            }

            if (hasLabelFeatures && evidence.Correction is { } correction)
            {
                labels.Add(new LabelCandidate(bounds, correction));
            }
            else if (evidence.HasBarRegion)
            {
                ambiguous = true;
            }
        }

        // Large nested graphics and intersecting outlines cannot describe
        // independently printable labels.
        var overlapping = new HashSet<int>();
        for (var i = 0; i < labels.Count; i++)
        {
            for (var j = i + 1; j < labels.Count; j++)
            {
                if (Intersects(labels[i].Bounds, labels[j].Bounds))
                {
                    overlapping.Add(i);
                    overlapping.Add(j);
                }
            }
        }

        var results = labels.Where((_, index) => !overlapping.Contains(index))
            .OrderBy(label => label.Bounds.Top)
            .ThenBy(label => label.Bounds.Left)
            .ToArray();
        var diagnostics = new List<Diagnostic>();
        if (clipped)
        {
            diagnostics.Add(new Diagnostic("labelClipped", "Part of a label is outside the image. Upload a copy that shows the entire border."));
        }

        if (ambiguous || overlapping.Count != 0)
        {
            diagnostics.Add(new Diagnostic("labelAmbiguous", "A label outline or orientation is uncertain. Upload a clearer copy with labels fully visible and separated."));
        }

        if (maximumReached)
        {
            diagnostics.Add(TooComplex());
        }

        if (results.Length == 0 && diagnostics.Count == 0)
        {
            diagnostics.Add(new Diagnostic("noLabel", "No complete label was found. Upload a clearer image showing a full boxed UPS label."));
        }

        return new DetectionOutcome(results, diagnostics);
    }

    private static Diagnostic TooComplex() =>
        new("detectionLimit", "The page is too large or complex to inspect. Upload a smaller page with fewer labels.");

    private static bool Intersects(PixelBounds a, PixelBounds b) =>
        a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;
}
