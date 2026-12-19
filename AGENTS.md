# UPS Label Formatter

## Purpose

The application extracts complete UPS shipping labels, crops tightly and preserves
the border and clear space. The output is an upright 1200 × 1800 JPEG at 300 dpi,
centered on white with at least 38 pixels of padding. Use the [glossary](GLOSSARY.md)
for the distinction between the source, label and output.

## Architecture

- **Angular** provides drag and drop and a keyboard-accessible file picker.
  Keep detection and formatting on the backend so both paths use the same rules.
- **.NET** organizes behavior into vertical slices under `src/Server/Features`.
  Keep crop and padding independently testable. Share processing interfaces and
  HTTP contracts under `src/Server/Contracts`.
- **Hangfire** runs processing in the background with in-memory job state. The
  result store is volatile. Completed batches expire after 30 minutes or on clear, replacement, or restart.
- **GitHub to Dokploy** is the preferred deployment path for a single Linux
  container. Follow the [deployment and smoke guide](docs/deployment.md).

## Setup and verification

Follow the pinned toolchain and working directories in [README.md](README.md).
Run these checks from the checkout root.

```powershell
rtk proxy pwsh -NoProfile -File ./eng/check.ps1 -Suite scaffold
rtk proxy pwsh -NoProfile -File ./eng/check.ps1 -Suite server
rtk proxy pwsh -NoProfile -File ./eng/check.ps1 -Suite web
rtk proxy pwsh -NoProfile -File ./eng/check.ps1 -Suite browser
rtk proxy git diff --check HEAD
```

Use standard .NET and Angular formatters. The Linux container smoke profile runs
separately against a dedicated loopback container. Required integration and browser coverage
uses synthetic UPS-style layouts. Verify the full crop before padding, actual
JPEG dimensions and density, and both upload paths through background processing
and download. Keep `sample-files/` and private shipment data out of Git, Docker,
automation and reports.

## Shell commands

When running shell commands, prefer `rtk` (Rust Token Killer) to reduce
command-output token usage.

- Prefix shell commands with `rtk` by default.
- In command chains, prefix each command separately:
  `rtk git add . && rtk git commit -m "msg"`
- If debugging requires unfiltered/raw output, run the command without `rtk`.
- Use `rtk proxy <cmd>` when raw output is needed but usage should still be tracked.

## Ownership and feature workflow

- The owner decides product behavior and terminology, approves scope and revisions,
  and retains PR approval, merge and cleanup authority.
- Planner starts from a reviewed commit containing both documents. Obtain scope
  approval and execution authorization through the feature workflow. Initialization
  alone does not authorize implementation.
- Implementers work in assigned task worktrees. Propose narrow instruction and
  glossary updates with the feature that changes a concept. A different agent
  reviews the exact change. Only Orchestrator integrates changes, writes canonical
  feature state after planning and marks tasks complete.
- Validate the integrated revision against approved requirements. At the existing
  pre-PR quality gate, verify changed terms against their sources and scan the
  glossary for duplicates, contradictions and obsolete entries.
