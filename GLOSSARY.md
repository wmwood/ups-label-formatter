# UPS Label Formatter glossary

These terms describe the owner's [intended workflow](AGENTS.md#purpose) and
[planned architecture](AGENTS.md#planned-architecture). There are no code aliases
yet. The owner decides product names and meanings.

| Term | Meaning | Source |
| --- | --- | --- |
| Source file | An uploaded image or UPS PDF. It may contain material outside the shipping label. | [Owner’s input requirements](AGENTS.md#purpose) |
| UPS shipping label | The complete region to preserve for printing. Its boundaries can differ from the edges of the source image or PDF page. | [Owner’s crop requirements](AGENTS.md#purpose) |
| Tight crop | The smallest practical region that retains the entire label before adding a margin. | [Owner’s crop requirements](AGENTS.md#purpose) |
| Padding | A small margin added after cropping. The exact amount is undecided. | [Owner’s output requirements](AGENTS.md#purpose) |
| Print-ready JPEG | The cropped and padded JPG intended to print at about 4 × 6 inches. Pixel dimensions depend on the chosen print resolution. | [Owner’s print target](AGENTS.md#purpose) |
| Label processing job | Background work scheduled through Hangfire to locate and format a label. How uploads map to jobs remains open. | [Owner’s background processing plan](AGENTS.md#planned-architecture) |

Keep entries focused on project terminology and useful distinctions. When code
exists, link relevant identifiers and source files alongside the owner decisions.
Update or remove affected entries in the same reviewed feature.
