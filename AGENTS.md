# UPS Label Formatter

## Purpose

The owner wants a print-ready JPEG from an image file or UPS PDF. Locate the UPS
shipping label within the source, crop tightly around the complete label, then add
a small margin. The result should print at approximately 4 × 6 inches on a shipping
label printer. Use the [glossary](GLOSSARY.md) for the distinction between the
source, label and output.

## Planned architecture

- **Angular** provides drag and drop and a file picker. Both should accept multiple
  files. Keep label detection and rendering on the backend so both paths use the
  same processing rules.
- **.NET** organizes backend behavior into vertical slices by use case. Keep each
  slice's request handling and related logic together. Keep crop and padding logic
  testable independently of HTTP and job scheduling.
- **Hangfire** runs label processing in the background. Plan for a portable,
  disposable deployment. An in-memory database is acceptable. Confirm what must
  survive a restart before promising recovery of queued work or generated files.
- **GitHub to Dokploy** is the preferred deployment path. Deployment configuration,
  framework versions and the image and PDF libraries are still open.

Before implementing output sizing, agree on padding, orientation, print resolution
and how to handle sources with no label or multiple labels. A physical print target
alone does not determine pixel dimensions.

## Setup and verification

This baseline contains instructions and a glossary only. Git is sufficient to
inspect it. Run these checks at the checkout root in PowerShell.

```powershell
rtk proxy git status --short --branch
rtk proxy git diff --check HEAD
```

The second command checks tracked changes, including staged additions, for
whitespace errors. To inventory local tools for the planned stack, run
`rtk proxy dotnet --list-sdks`, `rtk proxy node --version` and
`rtk proxy npm --version`. These do not establish version compatibility.

Application setup, build, formatting, unit tests and end-to-end checks are
unavailable until scaffolding exists. The first feature should verify and document
the actual prerequisites, working directories and commands for installing
dependencies, building, running and checking each component it introduces.

Use standard formatting for the chosen .NET and Angular toolchains. Require unit
tests and representative end-to-end checks using synthetic labels. For example,
test that cropping retains the full label before padding. Exercise both upload
paths with images and PDFs through background processing to the resulting JPEG.
Check print dimensions against the agreed sizing rules.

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
