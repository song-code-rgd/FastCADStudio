# FastCADStudio Agent Instructions

You are building **FastCADStudio**, a portable, ultra-smooth Windows `.exe` CAD viewer and lightweight converter that compiles `.dwg` and `.dxf` drawings into a GPU-ready binary format (`.fcad`), stores them in a local history library with editable remarks, and exports standalone web-ready packages.

`SPEC.md` is the **single source of truth** for the `.fcad` binary layout, SQLite schema, virtual host mapping, and WebView2 RPC contract. Follow it to the byte.

## Tech Stack
- **Desktop Host (`src-desktop/`)**: C# `.NET 10` (`net10.0-windows`) WinForms application hosting a full-bleed `Microsoft.Web.WebView2.WinForms.WebView2` control.
  - Native DWG/DXF reading via `ACadSharp` NuGet package (with optional configurable `ODAFileConverter.exe` CLI fallback if present).
  - Local history database via `Microsoft.Data.Sqlite`.
  - Unit tests in `src-desktop/FastCADStudio.Tests/` (`net10.0`, xUnit).
- **WebGL2 Renderer & UI (`src-web/`)**: Vite + TypeScript + raw WebGL2 (no heavy React/Vue UI frameworks required; keep bundle tiny and fast, using `vite-plugin-singlefile` for standalone web export builds).

## Portable Data Directory
Store all runtime data relative to `AppContext.BaseDirectory` under `data/`:
- `data/history.db` — SQLite database
- `data/models/<id>.fcad` — Compiled GPU-ready binary drawings
- `data/thumbs/<id>.webp` — Auto-captured 320x200 WebP thumbnails

## Performance Discipline ("极致丝滑")
1. **Zero JSON Geometry IPC**: NEVER transfer CAD vertices, lines, or triangles over JSON `postMessage`. Serve `.fcad` files and `.webp` thumbnails via WebView2 virtual host mapping (`https://data.fcad.local/models/<id>.fcad`, `https://data.fcad.local/thumbs/<id>.webp`) and load them in TypeScript via `fetch(...).then(r => r.arrayBuffer())`.
2. **Double-Precision Origin Normalization**: Backend geometry extraction, bulge tessellation, spline sampling, and `INSERT`/`BLOCK` matrix transforms MUST execute in `double` (`float64`). Compute the global bounding box center `(originX, originY)` and subtract it from every coordinate *before* downcasting to `float32` in `.fcad`. This prevents GPU coordinate jitter on large engineering coordinates.
3. **WebGL2 Instanced Rendering + SDF Antialiasing**:
   - Render lines with `gl.drawArraysInstanced` over a 6-vertex unit quad per line instance.
   - Compute screen-space perpendicular width in the vertex shader and sub-pixel SDF edge antialiasing + dashed/dashdot/dotted patterns in the fragment shader.
   - Support GPU-side 0ms layer visibility (`u_layerVisible` uniform array or data texture) so toggling layers never rebuilds vertex/instance buffers.
4. **Dirty-Flag On-Demand Render Loop**: Do NOT spin `requestAnimationFrame` continuously when the canvas is idle (target 0% GPU when stationary). Render only on camera movement/inertia, resize, layer toggle, hover/measure update, or model load.
5. **Zero Per-Frame Allocations**: Do NOT allocate `Float32Array`, arrays, or temporary objects inside the render tick. Pre-allocate and reuse matrices/buffers.
6. **Debug HUD**: Provide a toggleable Debug HUD overlay displaying `parseMs`, `entityCount`, `lineCount`, `triVertexCount`, `drawCalls`, and `FPS`.

## History & Remarks Discipline
1. Every imported CAD file compiles once into `data/models/<id>.fcad` and registers in `data/history.db`.
2. **SHA-256 Deduplication**: Compute SHA-256 of the source file (`file_hash`).
   - If `file_hash` already exists in `cad_history` (and its `.fcad` file exists on disk), do NOT recompile or duplicate; update `last_opened_at`, preserve `display_title`, `remark`, `tags`, and `is_pinned`, and open immediately from the existing `.fcad`.
   - If `source_path` matches an existing record whose `file_hash` changed, prompt the user in UI to either **Update existing record (preserve remark)** or **Save as new history entry**.
3. **Remarks & Metadata**: Support inline remark editing (debounced auto-save and `Ctrl+Enter`/blur save), instant keyword search across `display_title`, `source_name`, `remark`, and `tags`, pin-to-top toggle, auto-captured 320x200 WebP thumbnail after the first render, saving/restoring camera view state (`last_cam_x`, `last_cam_y`, `last_cam_zoom`) and `hidden_layers`, and synchronized deletion of `.fcad` + `.webp` files when deleting a history record.

## Verification Requirements
Before finishing, ensure all of the following succeed without warnings-as-errors or skipped tests:
1. `src-web`: `npm install && npm run build` (producing both desktop `dist/` and single-file standalone web viewer template).
2. `src-desktop`: `dotnet test` passes all unit tests.
3. `dotnet publish src-desktop/FastCADStudio/FastCADStudio.csproj -c Release -r win-x64 --self-contained false -o dist/FastCADStudio` succeeds and produces `dist/FastCADStudio/FastCADStudio.exe` with bundled web assets.
