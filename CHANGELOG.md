# Changelog

All notable changes to Direct2dCad are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/); versions are the git tags (`major.minor.patch`).
Entries before 0.2.1 are summarized from the release commits.

## [Unreleased]

### Added

- External Commercial Multi-Tenant Web CAD SaaS platform (`web/` + `Direct2dCad.Server` + `docs/WEB-SAAS-AND-AI-CAD.md`): zero-WASM React 19 + TypeScript + HiDPI HTML5 Canvas 2D CAD workbench with Dynamic Input HUD (`F12`), 35+ command registry with autocomplete and `F2` command log, Polar Tracking (`F10`), full Layer Properties Manager (`LA` with freeze/rename/delete/isolate/unisolate), context-aware right-click menus, smooth splines (`SPL`), solid & hatched fills (`H`), radius/diameter/angular dimensions (`DRA`/`DDI`/`DAN`), multi-point area & perimeter measurement (`AA`), reusable Block Library (`B`/`IN`), cross-drawing clipboard (`Ctrl+C`/`X`/`V`), draw order (`Front`/`Back`), multi-select batch property editor, and SignalR entity-level `ScenePatch` live sync.
- Commercial AI CAD Suite (`Direct2dCad.Server/AI/CadAiCopilotService.cs` + `web/src/components/AiCopilotPanel.tsx`): multi-provider OpenAI-compatible multi-round Tool Calling (Gemini, OpenAI, DeepSeek, Qwen, Ollama, LM Studio), multimodal Vision sketch-to-CAD upload, built-in zero-key parametric CAD engine (flanges, mounting plates, polygons, annotations) with atomic `Ctrl+Z` undo, automated DRC Design Audit (micro-segments, duplicates, near-closed contours, text size, dimensions, layer checks) with `(X, Y)` focus, pin-to-comment, and one-click auto-fix, engineering BOM & circular Hole Schedule with CSV/Markdown export, workspace BYOK configuration, and per-plan daily AI quotas.
- Commercial SaaS operational governance & `.d2cad` fidelity (`Direct2dCad.Server/Endpoints/SaasAdvancedEndpoints.cs`, `CloudEmailSender.cs`, `CloudDatabaseInitializer.cs`, `ServerCadSceneService.cs`): 30-day soft-delete Recycle Bin with EF Core global query filters, Forgot/Reset Password flow with SMTP and dev outbox fallback, workspace rename UI, Stripe-compatible checkout & HMAC-SHA256 verified billing webhooks with invoice history, idempotent automatic schema upgrade for legacy Phase-0 databases, local dev demo account seeding (`demo@direct2dcad.local`), native round-trip fidelity for `CadSpline`, `CadFillStyle` (solid & hatch), rotated rectangles/ellipses, `CadImage`, and `ZIndex`, plus expanded backend integration tests (27 tests) and Playwright E2E tests (4 SaaS suites).
- Cross-platform Skia rendering backend (`Direct2dCad.Rendering.Skia` + `Direct2dCad.Rendering.Skia.Tests`) implementing `ICadRenderSession` and `ICadTextMetrics` on SkiaSharp/HarfBuzz with bundled font fallback (`SkiaFontResolver`), usable headless on Linux/servers, in WebAssembly, and optionally on Avalonia desktop via `--renderer=skia`.
- Shared cross-platform Avalonia UI library (`Direct2dCad.Avalonia.UI` + headless `Direct2dCad.Avalonia.UI.Tests`) extracted from `Direct2dCad.Avalonia`, plus a WebAssembly browser client (`Direct2dCad.Browser` + Playwright `Direct2dCad.Browser.E2E.Tests`) running Skia/WebGL2 with runtime en-US/ja-JP/zh-CN localization, Inter + Noto Sans CJK fallback fonts, HTML5 file open/download, drag-and-drop `.d2cad`/`.dxf` open, and browser input guards.
- Cloud workspace and real-time collaboration backend (`Direct2dCad.Cloud.Contracts`, `Direct2dCad.Server`, `Direct2dCad.Server.Tests`, `docker-compose.yml`) with SQLite and PostgreSQL support, JWT Bearer auth and workspace RBAC, SHA-256 content-addressed revision storage with conflict detection and restore, expiring checkout locks, SignalR collaboration (`/hubs/collaboration`), server-side Skia thumbnails/exports/DXF import, and Cloud workspace UI integration in Avalonia desktop and Web (`Ctrl+S` auto-sync).
- Stream-based `.d2cad` storage (`CadDocumentStorage.SaveAsync`/`LoadAsync` over `Stream` in `Direct2dCad.IO/CadDocumentStorage.Stream.cs` + `CadDocumentStreamStorageTests`) for browser and cloud object storage without temporary OS paths.
- Operational acceptance (`scripts/oat/`, `.github/workflows/acceptance.yml`). `Invoke-LocalOat.ps1` runs the WPF or
  Avalonia portable package from an isolated folder over MCP: save, kill with unsaved edits and recover, open a drawing
  passed on the command line, and with `-PreviousPackage` check that a drawing, a recovery copy and a preference left
  by the previous release survive the upgrade. `Test-MsiLifecycle.ps1` installs the previous release's MSI, upgrades,
  checks that a downgrade is refused, repairs a deleted file, installs the other edition beside it and uninstalls,
  checking shortcuts, registry values, the file association (where the package registers one) and that user settings,
  recovery copies and drawings stay; after a failure it removes what it installed. The release workflow runs both on a
  clean runner and creates the draft release only if they pass.
- A running log, `app-yyyyMMdd.log` (WPF `%LOCALAPPDATA%\Direct2dCad\logs`, Avalonia
  `%LOCALAPPDATA%\Direct2dCad\Avalonia\logs`, or `logs` under `DIRECT2DCAD_SETTINGS_DIRECTORY`): each start and exit,
  failed operations shown to the user with the full exception, settings repairs, MCP problems and Direct2D failures.
  Kept 14 days, at most 8 MB a day, the last eighth for errors only. A message repeated within a minute is written
  once and counted, and at most 60 warnings and messages a minute are written, so a flood cannot silence the rest of
  the day. Several running instances take turns writing to the same file; the file is opened for appending only, so an
  instance that gives up waiting for its turn still adds whole entries and cannot overwrite another's. Crash logs stay
  separate. Recovery cleanup, MCP shutdown, toolbox layout and render budget failures, which used `Debug.WriteLine`
  and so vanished from release builds, now reach it.
- Help → Check for updates in both editions, and a check at startup at most once a day (Settings → General, on by
  default; `is_startup_update_check_enabled` in get/set_application_settings). It asks the GitHub API for the latest
  release with only the program name and version; when a newer one exists, the title bar shows its version and opens
  the release page. Nothing is downloaded. `DIRECT2DCAD_DISABLE_UPDATE_CHECK=1` turns every check off; smoke, OAT and
  UI-test runs set it or are recognized, so they never reach the network.
- Both MSIs list their edition under "Open with" for `.d2cad` files; double-clicking a drawing opens it. The default
  program is left to Windows and the user, so both editions can stay installed side by side.
- CodeQL analysis of the C# sources and workflows, Dependabot updates for GitHub Actions and NuGet packages, and a
  security policy (`SECURITY.md`).
- Weekly checks: the local package lifecycle (install, upgrade, rollback, tamper rejection, uninstall) and,
  experimentally and without failing the run, the UI automation suite on a hosted runner.

### Changed

- WPF writes crash logs to `%LOCALAPPDATA%\Direct2dCad\logs`, beside the running log, instead of the roaming
  `%APPDATA%\Direct2dCad\logs`: they describe one machine and need not travel with the profile. At start, WPF deletes
  running and crash logs older than 14 days from the old folder, and the folder once it is empty. With
  `DIRECT2DCAD_SETTINGS_DIRECTORY` set, logs stay in its `logs` folder as before.
- Updated components: Avalonia 12.2.1 (Dock 12.2.0, Material.Avalonia 3.22.1), AvalonDock 5.1.0 and smaller package
  updates. The `Riok.Mapperly` prerelease, referenced since the first commit but never used, is removed, so
  `Riok.Mapperly.Abstractions.dll` no longer ships with either edition.

### Fixed

- Avalonia desktop and browser drag-and-drop file opening: Avalonia's `DragDrop.DragEnterEvent` / `DragOverEvent` / `DropEvent` route by `Bubble` only (never `Tunnel`), so registering `MainView` drop handlers with `RoutingStrategies.Tunnel` prevented dropped `.d2cad`/`.dxf` files from opening. Switched `MainView` and `MainWindow` to `Bubble` routing with `Background="Transparent"` hit-test coverage, added stream-based staging in `Direct2dCad.Browser` (`BrowserFileDialogService.StageDroppedFileAsync`) and HTML5 opaque `dragover` handling, and explicitly set `DragDropEffects.None` for rejected file drops (e.g., `.png`) in both Avalonia and WPF.
- A drawing saved from a new document kept the tab title "Untitled" for good, also when opened later; every recovery
  copy was named "Untitled". A drawing whose name the program chose (a new drawing, a template, the sample, a recovery
  copy, a DXF import, or the file it was last saved to) now takes the name of the file it is saved to or opened from,
  and the file stores that name, so the drawing reopens under it; a save that fails or is cancelled leaves the name as
  it was. A name the user typed (a rename, the assistant's rename or create tools, a named template drawing) is kept,
  even when it matches the file name: the file records whether its name was typed or chosen, so this holds after the
  drawing is reopened, and a chosen name also follows a file renamed outside Direct2dCad. 0.2.1 and 0.2.2 open these
  files as before (they skip the new trailing field); files without the record are judged by their name. Sample and
  recovered names are recognized whatever UI language they were made under. The tab tooltip shows the file's path, in
  the Avalonia host too.
- The weekly mutation-testing job ran out of time (45 minutes) after more Commands tests were added; it now has 90.
- `Test-LocalPackage.ps1` and `Build-LocalPackage.ps1` needed PowerShell 7 (`pwsh`); they now also run on Windows
  PowerShell 5.1.
- Choosing a fill style or fill colour as the drawing default in the property panel created styles and hatch patterns
  in the drawing outside undo, so every colour tried stayed in the saved file. The panel now only records the choice;
  the style is found or created when a shape is drawn, in the same undo step as the shape.
- WPF print preview: when the printer driver's own dialog chose a paper the printer does not list, the paper list kept
  showing the previous paper while the custom one printed. The list now shows and selects a "Custom (W × H mm)" entry,
  and choosing a listed paper afterwards prints that paper. A paper wider than it is tall, printed in portrait, was
  turned upright and the page laid out across it; it now prints as the driver gives it.
- After a graphics device recovered but its frames kept failing, the render host recreated the device in a tight loop.
  From the second consecutive failure it now waits 250 ms, doubling up to 5 s, until a frame draws, and the running log
  records the device loss, the backoff and the recovery. Render cache preparation that keeps failing waits the same
  way; a resized view, a reattached surface or a newly created device draws without waiting out the backoff. A view
  preview that failed on the device recreated it at every pan or zoom step; failed previews now count as failed frames
  and back off on their own (full frames are drawn meanwhile), and switching between hardware and WARP starts the
  backoff over.
- The Avalonia smoke harness reported a managed Debug build as NativeAOT (the SDK writes IsDynamicCodeSupported=false
  into every build's runtimeconfig because the project publishes NativeAOT), so such a build could pass
  `-RequireNativeAot`. It now checks for the CoreCLR runtime in the process; a managed run must pass
  `--allow-managed-smoke`, and the report lists the checks it skipped and why.
- PDF export drew characters outside the Basic Multilingual Plane (emoji, CJK Extension B and later) as "?". They are
  now drawn with the first installed font that has them (Meiryo, Segoe UI Emoji, Segoe UI Symbol, SimSun-ExtB,
  MingLiU-ExtB, Segoe UI Historic), embedded as a subset with a mapping for copy and search; "?" remains only when no
  font has the character. A font whose licence forbids embedding a subset is skipped, and one unreadable glyph fails
  only its own character. Invisible characters (joiners, variation selectors such as the one after an emoji, the soft
  hyphen) draw nothing; before, they drew a box or a full-width gap. Emoji are drawn in colour from the font's colour
  layers, and ZWJ sequences (families, couples, professions), skin tones and keycaps as the glyphs the font has for
  them; copying and searching give back the whole sequence. Two characters drawn with the same glyph each copy back
  as themselves. Country flags stay letters, as on screen: Segoe UI Emoji has no flag glyphs.
- DXF import placed centred and right-aligned MTEXT and TEXT using a width of 0.6 × height per character, so the text
  drifted off its alignment point. The width is now the one this program draws the text at, from Meiryo's own
  character widths (an estimate per character where Meiryo is not installed; emoji and symbols Meiryo lacks in Segoe
  UI Emoji or Segoe UI Symbol, which draw them), and MTEXT with a reference width is wrapped to it, after spaces and
  between CJK characters, following the basic Japanese and Chinese line-breaking rules (no closing punctuation or
  small kana at a line start, no opening bracket at a line end), before it is placed by its wrapped lines.
- Region booleans cut at four times the tolerance but traced contours at one, so a vertex 1-4 tolerances from an edge
  could leave a result that "could not close". Tracing now uses the same tolerance; where two curves end a little apart
  they are trimmed or extended to meet, so the result can be used in the next boolean, and the operation reports an
  error when they cannot meet. Shapes that touch within tolerance without crossing (circles almost touching, a corner
  almost on an edge, a hole almost touching its outline) used to give a result the next boolean rejected, or failed
  with "Distinct boundaries cannot be separated"; touching corners and edges now share an exact point, touching seams
  are merged away, and a result that still could not be used again (a curved corner almost on a curve) is reported as
  an error instead of being created.
- Avalonia: the view-details flyout has the close button (`CloseViewSettingsButton`) the WPF host has.
## [0.2.2] - 2026-12-06

Hardening after 0.2.1: a review of rendering, files, editing, the AI assistant, MCP and the tool layer.

### Added

- Undo/redo invariant tests (random command sequences must undo and redo to exact snapshots), schema-driven fuzzing
  of all 118 tools directly and over MCP, Stryker.NET mutation testing configurations under `mutation/` and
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
- Interactive Move, Copy, Rotate, Scale and Mirror (keeping or replacing the source) and a Measure tool, on the
  canvas, in the ribbon and context menu, and in the terminal (`MOVE`, `COPYOBJ`, `ROTATE`, `SCALE`, `MIRROR`,
  `MEASURE`). Typed alone they start the tool; with values they still act at once.
- Explode (`EXPLODE`), Purge (`PURGE`) and Match Properties (`MATCHPROP`); per-entity lock and unlock; hatch scale
  and angle in the property panel; continuous block insertion; double-click to edit a block; all eight object snap
  modes with their own markers; active drawing layer controls in the Layers toolbox and the status bar.
- AI and MCP tools `explode_entities`, `purge_unused` (requires `confirm=true`), `match_properties`, `export_svg`,
  `export_pdf` and `export_png` (same path, overwrite and approval rules as `export_dxf`; PNG needs a host renderer),
  and `keep_source` for mirroring in `transform_entities`. Like the Export commands, the export tools write the block
  being edited (`space: "block_edit"`) and draw OLE objects, and SVG/PDF return what they could not draw (`losses`).
- `ZOOM PREVIOUS` with a view history per space (model or block, each layout, each layout viewport) and `ZOOM OBJECT`.
- SVG, vector PDF and PNG export of the space on screen, matching the screen and print: line weights, line types,
  hidden and frozen layers, block layer inheritance, text size and alignment, hatch patterns, images and OLE objects.
  PDF text keeps Latin-1 symbols and uses the standard Asian fonts for Chinese, Japanese and Korean.
- DXF: the full 256-colour ACI palette, aligned TEXT, MTEXT with its attachment point, `%%c`/`%%d`/`%%p` symbols,
  HATCH import with the file's own pattern lines, and export of pattern fills as HATCH.
- DXF line types in both directions. Export writes every line type in the LTYPE table (custom ones, imported ones and
  the scaled ones EXPLODE makes) with layers and entities pointing at theirs, and sets `$LTSCALE`/`$CELTSCALE` to 1;
  entities without their own style are written ByLayer instead of Continuous. Import reads the LTYPE table, group 6 on
  layers and entities, the entity scale (group 48, as a scaled line type) and `$LTSCALE`, and reports what it
  approximates (shapes and text inside complex line types, ByBlock, `$CELTSCALE`). AutoCAD drops a whole drawing with a
  line type of more than 12 dashes and gaps, so export shortens longer patterns and says so.
- Gradient fills honour their scale (the extent around the centre) and, when not centred, an origin offset from the
  shape's centre along the shape's own axes, on screen, in previews, print and SVG/PDF/PNG export; the AI tools
  describe both. DXF imports gradient HATCH (LINEAR, CYLINDER, SPHERICAL, HEMISPHERICAL, CURVED and their inverted
  forms, laid out as AutoCAD 2026 draws them) and exports LINEAR, CYLINDER, SPHERICAL (centred or shifted) and
  HEMISPHERICAL, so those survive a round trip through AutoCAD; one gradient re-imported stays one style. What AutoCAD
  cannot hold (more than two colours, other extents, a sphere on a region that is not square) is listed in the export
  summary, what the import approximates in the import summary, and a bad colour value no longer aborts the import.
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
- WPF prints through the same Direct2D print page as Avalonia, and the WPF print dialog gains the printer driver
  settings button: settings start from the user's printing preferences and the driver's choices become the job's
  DEVMODE. The preview is drawn from the printed page and is redrawn only when the page changes (not for copies or
  resolution); a preview that cannot be drawn no longer disables Print. The WPF-only print renderer is gone.
- Both hosts end the print command when the page is handed to the spooler, then report once whether the job
  completed, failed or was cancelled (a cancel in the print queue is a cancel, not "nothing was submitted"); after
  2 minutes without a final status the outcome is reported as unknown. The AI/MCP `print_document` tool reports
  `spooled`, `cancelled`, `failed` or `unknown`. Avalonia's preview starts in the drawing's orientation, as WPF's does.
- Pages clip to the chosen range; the model extents keep a 5 mm margin so heavy border lines print whole. On paper,
  hatch lines are kept until they are closer than their own stroke, closer continuous lines print as solid ink,
  dashed and dotted hatches print every dash at any size, and a page holds about half a million hatch lines,
  thinning only its densest families.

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
- Move, Copy, Rotate, Scale and Mirror commit the point the snap marker shows (a click was snapped twice); objects
  they cannot handle (locked, on locked layers, OLE objects for rotation) are left out before the preview with one
  message; targets locked or erased elsewhere mid-operation are dropped instead of making every click fail.
- Esc removes a new layout viewport after keyboard zoom or Fit while adjusting its view.
- `ZOOM P` restores the previous view instead of undoing the last selection.
- Entity search adds and removes results when text content, dimension text or block names change, and updates in
  place on edits and keystrokes (1M entities: from about 0.3 s to a few milliseconds per keystroke).
- Explode keeps what the block looked like: ByBlock colours take the reference's colour while keeping their own line
  weight and type, the pieces take the reference's place in the draw order, and fills keep their angle, scale and
  origin under the reference's rotation, scale and mirroring.
- Purge removes the draw-order priority of the layers it deletes (restored on undo), is all-or-nothing, and checks
  again on redo what is protected or in use.
- Match Properties applies only what each target supports and, with a source on a locked layer, everything except the
  layer; a failed keep-source mirror removes its copies; mirroring with keep-source needs only that the layer takes
  the copy, like Copy.
- Undoing Rename Style no longer fails when another style has the same name.
- Changing a hatch's colour or pattern keeps its scale, angle and origin; hatches imported from DXF appear in the fill
  list; stepping the hatch scale or angle reuses equal styles and removes the auto-named style it replaces in the same
  undo step.
- The Locked checkbox is disabled where it cannot apply and reports a refused change instead of showing a wrong state;
  several entities can be locked at once; `LOCK` and `UNLOCK` commands.
- `EXPLODE`, `PURGE` and `INSERT` in the terminal report the real reason when nothing happens (read-only drawing,
  error); explode errors are localized; `ZOOM` help lists EXTENTS, PREVIOUS and OBJECT.
- With 1M entities selected the property panel refreshes after an edit in well under a millisecond (was about 70 ms),
  and adding a layer among 10,000 no longer takes 150 ms.
- Choosing the text tool's font creates its text style as an undoable command.
- Recolouring reuses an existing style of that colour and removes the auto-named colour style it replaces when nothing
  (not even an erased entity) uses it, in the same undo step; picking colours one after another no longer leaves a
  style per pick.
- Drawing with an explicit colour creates its style in the same undo step as the entity (shared by later entities of
  that colour), so undo no longer leaves styles behind.
- Trim, fillet, break, region booleans, measurement and intersection snap find intersections of nearly touching long
  curves again; window selection no longer picks entities that have no geometry.
- Gradient fills with more than one colour are drawn on screen, in cached tiles and command lists, in blocks and on
  Direct2D print pages; they had no fill at all. A gradient turns and mirrors with its shape or block reference, and
  SVG and PDF export write real linear and radial gradients with every stop (PDF used the first colour only).
- Previews while drawing and pasting show gradient fills of several colours; SVG and PDF export turn hatch patterns with
  rotated rectangles and ellipses like the screen and print.
- Inverted text in layouts knocks out in the paper colour instead of the model background colour.
- Direct2D print pages (Avalonia print) draw line weights at their plotted width in millimetres at any page scaling,
  rasterize OLE objects at the chosen print resolution, and WPF print turns hatches with rotated shapes like the screen.
- WPF print reads gradient angles in radians and applies text styles' width factor and oblique angle like the screen;
  Direct2D vector pages (Avalonia print) keep hatches and rotated, slanted or CJK text as vectors instead of images.
- Avalonia shows the curve-edit panel once, over the canvas, and returns the keyboard to the canvas after its buttons,
  like WPF; the status bar, view details and edit panel carry the same automation ids as WPF.
- `set_entity_fill` with a hatch keeps the entity's pattern, colour, scale, angle, origin and annotative flag when
  they are left out instead of resetting them; moves by zero, rotations by zero and scaling by one add no undo step;
  measuring a composite path with many spline segments shares one step budget (64 s to about 1 s in the fuzz run).
- DXF: MTEXT format stripping is linear and can be cancelled; HATCH pattern spacing follows the drawing units;
  hatches with straight edges no longer write bulges that made AutoCAD reject the file.
- SVG export no longer fails on control characters; PDF pages over 5.08 m use `/UserUnit` (PDF 1.6); PDF content is
  compressed as it is written (1M entities: 2 GB allocated before, 165 MB after); SVG, PDF and PNG export the same
  space; PNG bounds skip frozen layers.
- SVG, PDF and PNG export errors no longer say that a DXF file could not be written.
- Avalonia: the Search "select all results" and Layers "set as current" buttons and the fallback cursor badge show
  their icons.
- EXPLODE keeps the dash lengths of scaled block references (an equal line type such as "Hidden x2" is reused or
  created) and gives nested ByBlock and layer-0 children exactly the colour the screen drew them with. Scales within
  about 1e-6 of 1 keep the line type and the fill, names carry at most six significant digits, text (which the
  screen never dashes) keeps its style, and a scale whose dashes would overflow keeps the original line type.
  Thousands of references at distinct scales explode, undo and redo in about a second (5,000 took 8 s to explode and
  6 s to undo, 10,000 up to 3 minutes), and PURGE removes thousands of unused line types in one pass.
- A linear gradient on a polyline, polygon, region or path keeps its colour bands when EXPLODE turns its block, and
  ROTATE, SCALE and MIRROR move off-centre and linear gradients with the shape (they kept their old place). The
  gradient scale is bounded to 1e-6-1e6 and the centre offset to 1e9 mm, so the screen, PDF and SVG agree.
- SVG and PDF export draw dimensions solid, as the screen and print do (they took their layer's line type), and
  draw dash, dot and dash-dot stroke styles at the lengths the screen and print draw them, for every cap (they kept
  the removed WPF print renderer's 4-on-2-off dashes and nearly invisible dots).
- The property panel's lock checkbox stays usable on locked entities, alone or in a multiple selection, so they can
  be unlocked from the panel; in Avalonia this now includes OLE objects, whose panel takes WPF's image layout.
- Avalonia multiple selections show the "Multiple values" hints WPF shows, instead of the first entity's value.
- WPF undoes and redoes the drawing with Ctrl+Z / Ctrl+Y / Ctrl+Shift+Z from the property, layer and other panels,
  not only from the canvas, as Avalonia does; text boxes keep their own undo. Avalonia's terminal copies its selected
  lines with Ctrl+C, as WPF's does, and WPF's Layers list gains the row menu Avalonia's has (set as current, add,
  delete, visible, locked, frozen, move up and down, refresh).
- Terminal messages follow the UI language: MVIEW steps and errors, block editing, zoom to selection, copy and paste,
  tool mode changes, step input errors, and the log's own tags and AI tool outcomes were English.
- Entities on layer 0 inside a block take the line type, line weight and (without a style of their own) the colour
  of the reference's layer on screen and on paper, as export and EXPLODE already did; cached block drawings follow
  later changes to that layer and its default style.
- A dashed line type no longer disappears on screen, on paper and in move/copy/paste previews when the entity has its
  own caps, join or dash style: the line type gives the dashes and the entity's caps and join still apply.
- Code review remediation (Phases 1-5):
  - Security & storage: `save_document` with an explicit `file_path` no longer overwrites the open file without
    `overwrite=true`; layouts with paper dimensions <= 20 mm round-trip cleanly; `.d2cad` validates non-entity finite
    values, enforces dimension JSON size bounds and skips newer unknown sections before decode; `ARRAY` runs in O(N);
    DXF skips group `999` comments while counting them toward the group budget; SVG/PDF enforce document-wide hatch
    line and block-instance budgets.
  - GPU & print reliability: D3D9 device-loss classification, render-target resize/recreation recovery and disposed
    worker target guards; Avalonia print preview recovers when the default printer fails or switching printers throws;
    `PrintJobStatusSink` uses an atomic `TaskCompletionSource` to eliminate COM callback disposal races; custom driver
    paper/DPI settings survive preview validation in both hosts; `CadPrintPages.Outward` clamps against 32-bit overflow.
  - CAD core & transforms: centered linear gradients on asymmetric shapes and hatch fills now transform consistently
    under `ROTATE`, `SCALE` and `MIRROR` (including 90-degree quarter-turns); `CreateBlockCommand` and `EXPLODE`
    preserve associative dimensions across block creation and non-zero base points; changing a block base point or
    pasting into a referenced block updates `CadSpatialIndex` immediately; locked/frozen layer checks, collinear
    `Offset`, exact `Trim`, major-arc `Fillet`, fill clearing when `Trim`/`Break` cut a closed curve open, layer-0
    block snapping/hit padding, `MatchProperties`, `SetEntityColorSource`, `Purge`, `SetDimension` and region/spline
    tolerances hardened.
  - Rendering, SVG/PDF & DXF fidelity: `CadText` geometry cache updates reliably on style/height/text edits; transient
    text preview avoids premature clipping; paper-space overlays use paper-space options; dense dashed hatch tiles
    collapse analytically; vector export expands custom line-type dots, guards elongated gradient matrices, `NaN`
    margins, font backslashes, colliding PDF `/Bounds` and all-zero dash arrays; DXF emits a synthetic Layer `0` when
    deleted, forces continuous dimension strokes, writes multi-line `MTEXT` and styled `TEXT` (41/51), preserves
    `370 = 0` line weight, unsigned 32-bit `420` colors, `MTEXT` trailing spaces/Unicode escapes, `ByBlock` on Layer 0,
    coincident-vertex bulges and gradient colours that follow group `470`; `.d2cad` handles renamed default Layer `0`.
  - UI parity, ViewModels, AI/MCP & CI: property panel shows and preserves gradient fills (`FillStyleOptionKind.Gradient`)
    in single and multi-selection; Avalonia preserves multi-line `TextBox` (`AcceptsReturn`/`MinHeight`) and Tunnel
    terminal history navigation with safe clipboard error handling; two-state checkboxes across WPF/Avalonia filters
    and multi-entity properties; direct layout switch from block editing preserves model-space viewport; toggling
    `MirrorKeepSource` prunes locked targets; headless `CadToolDocumentSession` parity; `SessionMcpUserSettingsStore`
    keeps launch-only tokens off disk when changing port/enabled; LM Studio no longer sends two user turns in a row
    after a failed request; `SCRIPT` enforces `CadToolPathPolicy`, localizes errors and tracks `OPEN_RECOVERY_COPY`;
    `DUP`/`_HELP`/relative `DIST`/accurate `ERASE` count; `export to/as png` tool selection; `set_graphic_style_properties`
    reports affected entities and layers; MCP stdio reports `401`/`403` cleanly and skips option values in CLI parsing;
    `publish-windows.ps1 -SkipGpuValidation` skips the physical-GPU offscreen check on hosted runners and smoke PNGs
    stay out of user ZIPs;
    PR CI runs `Test-GeneratedViews.ps1`.
- Code review remediation (Pass 2, Batches A-D):
  - GPU, Direct2D rendering & printing: tracked device generation so `Direct2DImageRenderHost.SetSize` rebinds renderer
    resources and resumes background/visible cache preparation after recoverable device loss; added device-loss recovery
    across cache prep, interaction preview and `RenderCore`; guarded `Direct2DHatchRenderer.DrawDashedLine` against
    sub-threshold/non-advancing dash loops; serialized DXGI keyed-mutex acquisition and deferred cleanup past `EndDraw()`
    in multi-device rendering; fixed squared zoom (`zoom²`) realization scale in parallel batches; keyed block command-list
    cache by effective background color, cleared dependency maps, invalidated negative cacheability on `Fill`/`Visibility`
    edits and skipped replay under shear transforms; preserved rotation/mirroring in `Direct2DOleRenderer`, exact right/bottom
    overhangs in `Direct2DTextServices.TryMeasureTextBounds`, `DrawGripHandles` in layout rendering, safe `Direct2DVectorPage`
    teardown and driver-resolved DPI with bounded `DEVMODE` copies in Avalonia printing.
  - CAD core, geometry, editing & performance: hardened `CadRegionBoolean` pinch-cycle tracing and scale-aware tolerances;
    fixed full-circle `CadArc` closed-curve handling, normalized closed `Trim`, rejected inverted arc `Offset` sweeps and
    selected `Fillet`/`Chamfer` kept sides relative to corner intersections; preserved custom/`ByLayer` `CadDimension`
    line weights and eliminated per-frame preview document allocations; guarded `DeleteLayerCommand` against read-only
    documents, locked layers and locked live entities via indexed lookup; prevented `MatchProperties` from giving
    open curves a `FillStyleId`; fixed closed-spline coincidence, trailing zero-length NURBS spans,
    rotated `CadText`/`CadShapeText` grip editing, `CadDimension` stroke hit-testing, layout paper-space block cleanup,
    block finite/rollback/reference validation and single-pass `Undo` / `ARRAY` scaling.
  - IO, DXF, SVG/PDF export, recovery & EXIF: fixed double-premultiplied semi-transparent `CadImage` pixels in SVG/PDF,
    multi-stop PDF gradient `/Bounds` filtering, sub-precision dash guards and shared `CadImage` XObject deduplication;
    fixed DXF 4-byte UTF-8 boundary sizing, `MTEXT` backslash escaping and single-pass case-insensitive Unicode decoding,
    `$ACADVER` trimming, `TEXT` oblique clamping / long-text `MTEXT` fallback and `ReadHatch` error cleanup; hardened
    `.d2cad` validation and error translation, `CadRecoveryStore` path/flush/lease/retention handling, `CadDocumentSaveSession`
    lifetime synchronization and 8-orientation EXIF import in both WPF and Avalonia.
  - ViewModels, AI/Codex, dual-host UI & scripts: preserved `Snap` and `Grid.SnapSpacingX/Y` in document settings; guarded
    `CadViewport` and `FitViewportBoundsCommand` against `Infinity`/`NaN` overflow; fixed LM Studio per-read idle timeouts
    and avoided fabricating `{}` tool arguments on truncated streams; cleared Avalonia `_retainedDocumentTab` references;
    blocked read-only block edits across UI and headless tools; dispatched WPF dialogs safely and scoped progress-dialog
    closing; qualified AI fill style names with invariant formatting; normalized Codex tool arguments and guarded dispatcher
    shutdown; aligned Avalonia `OpenContainingFolder` with WPF and made `Install-Local.ps1` usable without PowerShell 7.
- Follow-up to the review remediation above, from an independent check of its fixes:
  - Saving: a drawing in which a block insertion had been undone and the opposite one made (B into A undone, then A
    into B) could not be saved, its recovery copies failed, and files in that state no longer opened: erased
    references were counted as a circular reference, by a check a long chain of nested blocks could overflow.
  - Hatches and gradients: a staggered dashed pattern drew about a quarter of its lines solid on screen; SVG and PDF
    leave a hatch out and report it when the export budget runs out, instead of drawing it with fewer lines; DXF hatch
    line angles survive any hatch angle (a 45 degree line of a hatch at 330 came back as -315, and as a second
    pattern); a one-colour DXF gradient keeps the second colour the file stores.
  - Editing: an untrimmed fillet between a full circle and a line is the short arc again, and a fillet longer than
    half a turn is used only where both curves run on smoothly; unticking Closed keeps the fill, which shows again
    when the curve is closed (`Trim` and `Break` still drop it); rotating or mirroring many hatched or gradient-filled
    shapes no longer slows down with their number (40,000 hatched frames: 13 s to 0.14 s), and undoing a polar array
    of a filled shape looks for unused styles once instead of once per copy.
  - Selecting: the properties panel keeps one view per kind of panel and hands it the selected entity instead of
    building a view on every click (WPF and Avalonia), and builds nothing while it is closed; a selected border frame
    cuts only the strips along its edges out of the canvas tiles; changing snap, grid or origin settings no longer
    throws away the canvas tiles, chunks and block recordings.
  - AI and terminal: a question the assistant failed or was stopped on is sent again with the next one, instead of
    being dropped from the conversation while still shown; a reply cut off before a tool's arguments no longer runs
    the tool without them when LM Studio answers in one piece, and cut-off arguments in the history no longer make
    later requests fail; a Codex tool result is shown late rather than not at all when the window is busy;
    `SAVE <path of the open drawing>` saves it again; `SCRIPT` explains a refused path in the UI language; the style
    tools list at most 1,000 affected entity ids, with the count.
  - Recovery copies are filed in the order they were written even after the system clock was set back, so the newest
    is the one offered and it never counts as older than its source.
  - Packaging: `publish-windows.ps1 -HeadlessValidation` checks the GPU path again and `-SkipGpuValidation` (hosted CI
    only) skips it; `verify-package.ps1` no longer accepts a package's own word that it may skip that check;
    `Install-Local.ps1` runs under Windows PowerShell 5.1 and its shortcut starts the shell that installed it.
  - Avalonia print preview shows no paper as selected while a driver's own paper size is in effect, instead of the
    first one in the list.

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

[Unreleased]: https://github.com/yoi102/Direct2dCad/compare/0.2.2...HEAD
[0.2.2]: https://github.com/yoi102/Direct2dCad/compare/0.2.1...0.2.2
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
