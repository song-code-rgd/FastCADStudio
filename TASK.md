Build the complete **FastCADStudio** desktop application in `D:\Master\FastCADStudio` following `AGENTS.md` and `SPEC.md` strictly.

Requirements to implement and verify end-to-end:

1. **Scaffold Solution & Projects**
   - `src-desktop/FastCADStudio.sln`
   - `src-desktop/FastCADStudio/FastCADStudio.csproj` (`net10.0-windows`, `UseWindowsForms=true`, `Microsoft.Web.WebView2`, `ACadSharp`, `Microsoft.Data.Sqlite`)
   - `src-desktop/FastCADStudio.Tests/FastCADStudio.Tests.csproj` (`net10.0`, xUnit)
   - `src-web/` (Vite + TypeScript + `vite-plugin-singlefile` for standalone web export build, plus regular `dist/` build for WebView2).

2. **Backend C# Core (`src-desktop/FastCADStudio/`)**
   - **CAD Compiler (`Compiler/`)**:
     - Read `.dwg` and `.dxf` natively via `ACadSharp`, plus optional `ODAFileConverter.exe` CLI fallback if configured via env/settings.
     - Support entities: `Line`, `LwPolyline` (with bulge arc tessellation), `Polyline2D`/`Polyline3D`, `Circle`, `Arc`, `Ellipse`, `Spline`, `Solid`/`Face3D`/`Hatch` (with Earcut polygon triangulation), `Insert`/`Block` (recursive 2D affine transforms with recursion depth guard >= 32 and layer/color ByBlock/ByLayer inheritance), `Text`/`MText` (handling `%%C`, `%%D`, `%%P`, MText formatting codes `\P`, `{\...;...}` stripping, UTF-8/GBK safe).
     - Resolve AutoCAD ACI color index `1..255` and truecolor to RGBA8.
     - Compute all geometry & transforms in `double`, subtract `(originX, originY)` center, compute `bbox`, and serialize `.fcad` v1 exact binary format per `SPEC.md`.
     - Include `BenchmarkGenerator` producing 200,000+ line `.fcad` sample for instant stress testing.
   - **History Repository (`History/`)**:
     - Manage `<AppBase>/data/history.db` (`Microsoft.Data.Sqlite`), `data/models/<id>.fcad`, `data/thumbs/<id>.webp`.
     - Implement SHA-256 deduplication, same-path change conflict handling (`updateExisting` keeping remark vs `saveAsNew`), keyword search across `display_title` / `source_name` / `remark` / `tags`, pin ordering, thumbnail persistence, view-state persistence, total storage size calculation, and synchronized disk cleanup on delete.
   - **WebView2 Host (`Host/`)**:
     - Full-bleed WinForms host with drag-and-drop (`.dwg`/`.dxf` dropped onto window) and CLI file argument support.
     - Virtual host mappings (`https://app.fcad.local/` -> `web/`, `https://data.fcad.local/` -> `data/`).
     - Complete JSON-RPC bridge for all 10 methods in `SPEC.md`.
     - `exportWebPackage` producing either a folder (`index.html` + `model.fcad`) or a single self-contained `.html` file using the compiled standalone web viewer template embedded as a build asset.

3. **Frontend WebGL2 Engine & UI (`src-web/`)**
   - **Binary Loader (`fcadLoader.ts`)**: Zero-copy `DataView` / `Float32Array` / `Uint32Array` slicing of `.fcad` ArrayBuffer. Also supports loading from embedded base64 (`window.__FCAD_EMBEDDED_BASE64__`) or relative `./model.fcad` when running in exported standalone web mode.
   - **WebGL2 Renderer (`WebGL2Engine.ts`)**:
     - Instanced line rendering (`drawArraysInstanced`, 6-vertex unit quad) with screen-space normal expansion, SDF antialiasing, and solid/dashed/dashdot/dotted styles.
     - Triangle fill rendering for `HATCH` / `SOLID`.
     - Crisp screen-space/world-scaled text overlay layer (Canvas2D overlay synchronized with camera transform for sharp CJK/SHX/TTF labels without blurring, or WebGL glyph cache) with viewport culling so it stays fast.
     - GPU-side 0ms layer visibility (`u_layerVisible`) without rebuilding buffers.
     - Dirty-flag on-demand rendering loop with zero per-frame allocations.
     - Cursor-centered smooth wheel zoom, inertial pan, `fitToScreen()`, and camera/layer state restoration.
     - Two-point distance measurement tool adding back `(originX, originY)` for exact CAD coordinates & distance, plus endpoint snap helper.
     - Toggleable Debug HUD (`parseMs`, `entityCount`, `lineCount`, `triVertexCount`, `drawCalls`, `FPS`).
   - **UI (`App.ts` + clean dark CAD CSS)**:
     - **Landing / History View**: Drag-drop zone + "Open DWG/DXF" button + "Generate 200k-Line Benchmark" button + real-time search box + storage usage indicator + History Card Grid showing WebP thumbnail, title, remark preview, tags, pin button, inline remark editing, open button, and delete button.
     - **Conflict Modal**: When re-importing a modified file at the same `source_path`, choose "Update Existing (Keep Remark)" or "Save as New History".
     - **Viewer View**: 95% WebGL2 canvas + floating top toolbar (Back to History, Fit View, Measure, Snap, Debug HUD, Export Web Package) + collapsible Left History Drawer (quick switch drawings without leaving viewer) + collapsible Right Layers & Remarks Drawer (0ms layer checkboxes, inline title/tags/remark editing with 400ms debounced auto-save).
     - Auto-capture a 320x200 WebP thumbnail after first render of a newly opened drawing without a thumbnail, and save view state on zoom/pan settle or drawing switch.

4. **Build, Test, and Publish**
   - Build `src-web` for both desktop (`src-desktop/FastCADStudio/web/`) and standalone single-file HTML template (`src-desktop/FastCADStudio/Templates/viewer-standalone.html`).
   - Write comprehensive unit tests in `src-desktop/FastCADStudio.Tests/` covering:
     1. `.fcad` binary serialization header/alignment/bit-packing round-trip.
     2. `ACadSharp` DXF compilation (including `LwPolyline` bulge, `Insert` block transform, and `double` large-coordinate origin normalization precision).
     3. `HistoryRepository` CRUD, SHA-256 deduplication, conflict update keeping remark, keyword search on remark, and delete removing `.fcad` + `.webp`.
   - Run `npm run build`, `dotnet test`, and `dotnet publish src-desktop/FastCADStudio/FastCADStudio.csproj -c Release -r win-x64 --self-contained false -o dist/FastCADStudio`.
   - Make sure `git status` is clean of temp junk (add proper `.gitignore` for `bin/`, `obj/`, `node_modules/`, `dist/`, `data/`).
