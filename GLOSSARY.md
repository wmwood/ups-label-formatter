# UPS Label Formatter glossary

These terms describe the [product and architecture](AGENTS.md). The owner
decides product names and meanings.

| Term | Meaning | Code |
| --- | --- | --- |
| Source file | An ordered uploaded PDF, PNG, JPEG, or static GIF. Its page may contain material outside the shipping label. | [`BatchUpload`](src/Server/Features/Batches/BatchUpload.cs), [`SourceReader`](src/Server/Features/Sources/SourceReader.cs) |
| Source page | One normalized raster from a PDF page or the only frame of a static image. Page ordinals are one-based and remain stable across skips. | [`SourceOutcome`, `PageRaster`](src/Server/Contracts/ProcessingPorts.cs) |
| UPS shipping label | The complete boxed region preserved for printing, including its border and clear space. | [`LabelCandidate`](src/Server/Contracts/ProcessingPorts.cs) |
| Tight crop | The half-open rectangle that preserves the complete label before rotation and padding. | [`PixelBounds`](src/Server/Contracts/ProcessingPorts.cs) |
| Padding | White space around the centered upright crop, at least 38 pixels on each side. | [`LabelFormatter`](src/Server/Features/Formatting/LabelFormatter.cs) |
| Print-ready JPEG | A label image sized 1200 × 1800 pixels at 300 dpi for a 4 × 6 inch print. | [`FormattedLabel`](src/Server/Contracts/ProcessingPorts.cs) |
| Batch | One ordered upload selection and its file, page, and result state. An isolated reference and access token allow the same tab to reconnect. | [`BatchReference`, `BatchSnapshot`](src/Server/Contracts/BatchContract.cs) |
| Label processing job | Hangfire background execution of one batch through decoding, label detection, and formatting. | [`BatchProcessor`](src/Server/Features/Batches/BatchProcessor.cs) |
| Result lifetime | The completed batch's 30-minute memory retention, ending earlier on clear, replacement, or restart. | [`ResultLifetime`](src/Server/Contracts/BatchContract.cs), [`BatchStore`](src/Server/Features/Batches/BatchStore.cs) |

Keep entries focused on project terminology and useful distinctions. Update or
remove affected entries in the same reviewed feature.
