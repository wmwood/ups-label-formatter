using Server.Contracts;

namespace Server.Features.Sources;

public static class SourceLimits
{
    internal const int MaxDimension = 6000;
    internal const int MaxPixels = 16_000_000;

    public static Diagnostic? ValidateSelection(IReadOnlyList<long> fileLengths)
    {
        if (fileLengths.Count == 0)
        {
            return new Diagnostic("no_files", "Choose at least one file.");
        }

        if (fileLengths.Count > BatchContract.MaxFiles)
        {
            return new Diagnostic("file_count_limit", "Choose at most 20 files.");
        }

        long remaining = BatchContract.MaxTotalFileBytes;
        foreach (var length in fileLengths)
        {
            if (length < 0)
            {
                return new Diagnostic("invalid_file_length", "An upload has an invalid file length.");
            }

            if (length > remaining)
            {
                return new Diagnostic("total_bytes_limit", "Choose a selection of at most 100 MiB.");
            }

            remaining -= length;
        }

        return null;
    }

    public static Diagnostic? ValidateFileLength(long length) => length switch
    {
        < 0 => new Diagnostic("invalid_file_length", "The upload has an invalid file length."),
        0 => new Diagnostic("empty_file", "This file is empty. Upload a file with content."),
        > BatchContract.MaxFileBytes => new Diagnostic("file_bytes_limit", "This file exceeds 20 MiB."),
        _ => null
    };

    internal static bool IsSupportedSize(double width, double height) =>
        width > 0 && height > 0 &&
        width <= MaxDimension && height <= MaxDimension &&
        width * height <= MaxPixels;

    internal static Diagnostic UnsafeDimensions { get; } =
        new("unsafe_dimensions", "This page is too large to decode safely. Upload a smaller page or image.");

    internal static Diagnostic AllocationFailed { get; } =
        new("render_resources", "The page could not be rendered with available resources. Try a smaller file.");
}
