# Changelog

All notable changes to Direct2dCad are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/); versions are the git tags (`major.minor.patch`).
Entries before 0.2.1 are summarized from the release commits.

## [Unreleased]

Hardening after 0.2.1: a review of rendering, files, editing, the AI assistant, MCP and the tool layer.

### Added

- Undo/redo invariant tests (random command sequences must undo and redo to exact snapshots), schema-driven fuzzing
  of all 112 tools directly and over MCP, Stryker.NET mutation testing configurations under `mutation/` and
  per-assembly line-coverage floors (`scripts/testing/coverage-floors.json`) checked in CI.
- CI: job timeouts, hang and crash dumps for test runs (`Run-Regression.ps1 -BlameHangTimeout`), NuGet caching,
  per-pull-request cancellation, and failed tests and the coverage table in the job summary
  (`scripts/testing/Write-TestSummary.ps1`).
- A weekly workflow (`scheduled-extended.yml`) for the NativeAOT Avalonia publish and its headless smoke, Stryker on
  `Direct2dCad.Commands`, the `Scale` and `Perf` test categories, the generated-views check and the architecture
  check. Pull request CI excludes `Scale` and `Perf` (`Run-Regression.ps1 -ExcludeCategories`).
- A release workflow (`release.yml`) that builds both editions from a version tag and uploads a draft GitHub release
  with checksums, an SPDX SBOM and separate symbol ZIPs; optional MSI signing when a certificate is configured.
- Start page with recent files, a sample drawing, drag-and-drop opening and an AI assistant setup walkthrough.
- Accessibility improvements: Windows high-contrast palettes and >=4.5:1 status text contrast, screen-reader
  announcements, accessible button and canvas automation names, and `F6`/`Shift+F6` pane navigation in both hosts.
- This changelog.

### Changed

- Full Chinese, Japanese and English localization across toolboxes, dialogs, commands, error messages and DXF reports,
  plus a unified CsWin32 `Direct2dCad.Windows.Interop` OLE host shared by WPF and Avalonia (retiring
  `Direct2dCad.Ole.Windows`).
- Release Avalonia builds omit the in-process smoke harness by default (`-p:SmokeTests=true` enables it for verification).
- Rendering: the global 8192-unit precision gate that switched retained caches off is gone; selection and drag reuse
  scene tiles; settled views draw from pixel-aligned tiles; both hosts render at the monitor's DPI; caches trim in
  two LRU stages with backoff instead of being cleared. Wheel zoom on a 100k-entity drawing went from about 103 ms to
  0.22 ms per frame, and pans in unrotated layout viewports from 135-350 ms to about 0.3 ms.
- Lines inside scaled block references keep the width of a plain line on screen and on paper; dash lengths still
  scale with the block.
- Line type dash lengths are document units and no longer grow with the line weight or zoom; dots and dashes shorter
  than the line stay visible.
- The WPF and Avalonia hosts share one service registration, the JSON settings stores, the keyboard shortcut catalog,
  the exit confirmation and the recovery timer.
- The in-app AI agent asks for approval in the assistant panel before irreversible tool calls (discarding unsaved
  changes, overwriting files, clearing recovery copies, changing application settings).
- The MCP listener accepts only clients of the same Windows user (or, when the user cannot be read, the same
  session), and tool paths must be local drive paths.
- DXF import admits 1.2M objects and 600 MB, so a drawing at the native 1M-entity limit can be exchanged; importing
  1M mixed entities peaks at about 1.4 GB. Moving many entities into a block is one pass over the draw order
  (Create Block on 1M entities takes about 0.1 s).
- Release builds produce portable PDBs with SourceLink and keep them out of the shipped folder, MSI and ZIP.

### Fixed

- Saving flushes to disk before replacing the file, applies the loader's limits first so it never writes a file
  that cannot be reopened, and cleans up stale temporary files; a failed save after Overwrite shows an error instead
  of crashing; unreadable settings are backed up instead of being overwritten with defaults.
- DXF export writes ellipses, elliptical arcs and rectangles and is a valid R2004 file; import skips and reports bad
  entities, parses numbers invariantly and keeps `*U` blocks.
- Grip drags snap to objects and the grid; picking keeps its screen tolerance at any block scale and measures true
  ellipse distance; window, crossing and polygon selection use real geometry.
- OLE objects inside blocks are drawn on screen, OLE preparation no longer refreshes forever, oversized images are
  scaled down instead of failing the frame, and WPF print no longer draws images upside down.
- Paste is all-or-nothing; Create Block, style, transform and layout undo restore exactly what they changed.
- Codex no longer budgets against the LM Studio context window; truncated and cut-off model streams are reported as
  such; committed tool calls keep their receipt after a cancel.
- DXF HATCH import no longer hangs on huge arc or ellipse edge angles and no longer reserves memory for boundary
  counts the file does not contain. HATCH transparency (group 440) is read and written as AutoCAD does, with the
  low byte as opacity; it was inverted in both directions. Semi-transparent fills in DXF files exported by earlier
  builds therefore import with inverted opacity, as they always did in AutoCAD.
- SVG and PDF export of pattern fills far from the origin (survey coordinates) end and cover the region instead of
  looping until memory runs out or drawing one misplaced line.
- Explode refuses a block mirrored on one axis that holds text, images or OLE objects, which have no mirrored form,
  instead of turning or leaving them unmirrored; a failed explode no longer leaves erased copies in the saved file.
- Purge keeps the built-in default graphic style and the fill and text styles new entities will be drawn with.
- Pattern fills turn by their hatch angle on screen and in WPF print. Every writer stores the angle in radians but
  both drew it as degrees, so a hatch set to 45 degrees turned by less than one.
- Typing MOVE, ROTATE, SCALE, MIRROR, DUPLICATE or DIST (or an alias) alone in the terminal starts the interactive
  tool; the one-shot tool commands of the same names answered first and printed their usage. With values, such as
  `MOVE 10,0`, they still run at once.
- Exploding thousands of block references, purging a drawing with many styles and undoing a purge of many blocks take
  time in proportion to the drawing: explode combined its changes once per reference (8,000 references took 16 s and
  allocated 36 GB), purge scanned every entity once per style (21 s for 1,101 styles over 1M entities), and undo
  refreshed all block bounds once per restored block.
- A purge that finds nothing no longer adds an undo step, marks the drawing modified or drops the redo history.
- SVG, PDF and PNG export errors no longer say that a DXF file could not be written.
- Avalonia: the Search "select all results" and Layers "set as current" buttons and the fallback cursor badge show
  their icons.

## [0.2.1] - 2026-11-17

### Added

- MCP stdio transport (`--mcp-stdio` bridge).

### Fixed

- Launch-only MCP values are no longer written to the saved settings; invalid document names are explained.

## [0.2.0] - 2026-11-17

### Changed

- Whole-solution review: project structure, DXF, AI streaming and MCP authentication.
- Lines are stroked in device space under the mirrored view, which speeds up zooming.

### Fixed

- The selection box stays anchored to the drawing while panning.
- Tools accept quoted plain numbers and report the received value in errors.

## [0.1.9] - 2026-11-15

### Changed

- Moved to .NET 11 (SDK 11.0.100); MCP workspace integration.

### Fixed

- Property panel scrolling and Terminal container bindings.

## [0.1.8] - 2026-10-24

### Added

- NURBS spline editing (fit-point and control-point splines).

### Fixed

- Release builds isolate their intermediates; CI looks up deterministic source paths correctly.

## [0.1.7] - 2026-10-11

### Added

- Avalonia NativeAOT edition with its own MSI, installable side by side with the WPF edition.

### Changed

- Render cache, precision decisions and image bindings; hardened packaging.

## [0.1.6] - 2026-10-08

### Added

- `Direct2dCad.Application` layer with a headless tool executor shared by the Terminal, the AI agents and the MCP
  server; ellipses, elliptical arcs and their DXF export; render sessions and resource budgets.

### Changed

- AI agent refactoring; rendering and print support.

## [0.1.5] - 2026-10-04

### Added

- The MSI lets you choose the installation directory.

## [0.1.4] - 2026-10-04

### Changed

- Render optimization: geometry realization, scene tile and resource caches.

## [0.1.3] - 2026-10-04

### Added

- On-canvas numeric input for curves.

### Changed

- Edit cursors, path corner grips and mouse editing; rewritten READMEs.

## [0.0.0.2] - 2026-10-03

### Added

- First GitHub release: self-contained WPF MSI and portable ZIP with checksums.
- Stroke styles for every drawing type; incremental editing and undo with table changes.

### Changed

- Spatial index, render cache and toolbox refresh performance for large documents.

## [0.0.0.1] - 2026-08-29

First tagged build: Direct2D canvas, drawing and editing tools, printing, the radial menu, the AI toolbox and
localized UI (Chinese, English, Japanese).

[Unreleased]: https://github.com/yoi102/Direct2dCad/compare/0.2.1...HEAD
[0.2.1]: https://github.com/yoi102/Direct2dCad/compare/0.2.0...0.2.1
[0.2.0]: https://github.com/yoi102/Direct2dCad/compare/0.1.9...0.2.0
[0.1.9]: https://github.com/yoi102/Direct2dCad/compare/0.1.8...0.1.9
[0.1.8]: https://github.com/yoi102/Direct2dCad/compare/0.1.7...0.1.8
[0.1.7]: https://github.com/yoi102/Direct2dCad/compare/0.1.6...0.1.7
[0.1.6]: https://github.com/yoi102/Direct2dCad/compare/0.1.5...0.1.6
[0.1.5]: https://github.com/yoi102/Direct2dCad/compare/0.1.4...0.1.5
[0.1.4]: https://github.com/yoi102/Direct2dCad/compare/0.1.3...0.1.4
[0.1.3]: https://github.com/yoi102/Direct2dCad/compare/0.0.0.2...0.1.3
[0.0.0.2]: https://github.com/yoi102/Direct2dCad/compare/0.0.0.1...0.0.0.2
[0.0.0.1]: https://github.com/yoi102/Direct2dCad/releases/tag/0.0.0.1
