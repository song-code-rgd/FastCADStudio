# FastCADStudio Specification (v1)

This specification defines the `.fcad` binary format, SQLite history schema, WebView2 virtual host routing, and JSON-RPC contract.

---

## 1. `.fcad` v1 Binary Format

All multi-byte integers and IEEE-754 floats are **Little-Endian**. Every section offset MUST be **4-byte aligned**.

### 1.1 Fixed 64-Byte Header

| Byte Range | Type | Field | Description |
| :--- | :--- | :--- | :--- |
| `0..4` | `char[4]` | `magic` | ASCII `"FCAD"` (`0x46, 0x43, 0x41, 0x44`) |
| `4..8` | `uint32` | `version` | `1` |
| `8..16` | `float64` | `originX` | Global center X subtracted from all `float32` coordinates |
| `16..24` | `float64` | `originY` | Global center Y subtracted from all `float32` coordinates |
| `24..40` | `float32[4]` | `bbox` | `[minX, minY, maxX, maxY]` relative to `(originX, originY)` |
| `40..44` | `uint32` | `metaOffset` | Byte offset of UTF-8 JSON metadata (`>= 64`, 4-byte aligned) |
| `44..48` | `uint32` | `metaLength` | Byte length of UTF-8 JSON metadata (excluding padding) |
| `48..52` | `uint32` | `lineOffset` | Byte offset of `LineInstances` (4-byte aligned) |
| `52..56` | `uint32` | `lineCount` | Number of 24-byte `LineInstance` records |
| `56..60` | `uint32` | `triOffset` | Byte offset of `TriangleVerts` (4-byte aligned) |
| `60..64` | `uint32` | `triVertexCount` | Number of 16-byte `TriangleVert` records (multiple of 3) |

### 1.2 MetaJSON Section (`metaOffset`, `metaLength`)

UTF-8 encoded JSON object:

```json
{
  "layers": [
    { "id": 0, "name": "0", "color": 4294967295, "visible": true }
  ],
  "texts": [
    {
      "x": 12.5,
      "y": -4.0,
      "height": 2.5,
      "rotationRad": 0.0,
      "layerId": 0,
      "color": 4294967295,
      "text": "Sample Label"
    }
  ],
  "stats": {
    "entityCount": 1234,
    "parseMs": 42.5
  }
}
```

- `color` is packed `uint32` RGBA (`R | (G << 8) | (B << 16) | (A << 24)`).
- Pad with `0x00` bytes after `metaOffset + metaLength` up to the next 4-byte boundary before `lineOffset`.

### 1.3 `LineInstances` Section (`lineOffset`, `lineCount * 24` bytes)

Each instance is **24 bytes** (`6 * 4` bytes):

| Offset | Type | Field | Description |
| :--- | :--- | :--- | :--- |
| `+0..4` | `float32` | `x1` | Start X relative to `originX` |
| `+4..8` | `float32` | `y1` | Start Y relative to `originY` |
| `+8..12` | `float32` | `x2` | End X relative to `originX` |
| `+12..16` | `float32` | `y2` | End Y relative to `originY` |
| `+16..20` | `uint32` | `rgba` | Packed RGBA8: `R | (G << 8) | (B << 16) | (A << 24)` |
| `+20..24` | `uint32` | `flags` | Packed attributes (see below) |

`flags` bit layout:
- Bits `0..15` (`flags & 0xFFFF`): `layerId` (`0..65535`, renderer supports at least `0..1023` in GPU visibility array)
- Bits `16..23` (`(flags >>> 16) & 0xFF`): `weightPx10` (pixel line width * 10, clamped `5..255`, default `12` = `1.2px`)
- Bits `24..31` (`(flags >>> 24) & 0xFF`): `style` (`0 = solid`, `1 = dashed`, `2 = dashdot`, `3 = dotted`)

### 1.4 `TriangleVerts` Section (`triOffset`, `triVertexCount * 16` bytes)

Each vertex is **16 bytes** (`4 * 4` bytes), grouped in triples (`triVertexCount % 3 == 0`):

| Offset | Type | Field | Description |
| :--- | :--- | :--- | :--- |
| `+0..4` | `float32` | `x` | Vertex X relative to `originX` |
| `+4..8` | `float32` | `y` | Vertex Y relative to `originY` |
| `+8..12` | `uint32` | `rgba` | Packed RGBA8 |
| `+12..16` | `uint32` | `layerId` | Layer index (`0..65535`) |

---

## 2. SQLite History Schema (`data/history.db`)

```sql
CREATE TABLE IF NOT EXISTS cad_history (
    id              TEXT PRIMARY KEY,
    file_hash       TEXT NOT NULL,
    source_name     TEXT NOT NULL,
    source_path     TEXT,
    display_title   TEXT NOT NULL,
    remark          TEXT NOT NULL DEFAULT '',
    tags            TEXT NOT NULL DEFAULT '',
    is_pinned       INTEGER NOT NULL DEFAULT 0,
    source_size     INTEGER NOT NULL DEFAULT 0,
    fcad_size       INTEGER NOT NULL DEFAULT 0,
    entity_count    INTEGER NOT NULL DEFAULT 0,
    layer_count     INTEGER NOT NULL DEFAULT 0,
    last_cam_x      REAL,
    last_cam_y      REAL,
    last_cam_zoom   REAL,
    hidden_layers   TEXT NOT NULL DEFAULT '[]',
    created_at      INTEGER NOT NULL,
    updated_at      INTEGER NOT NULL,
    last_opened_at  INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_history_hash ON cad_history(file_hash);
CREATE INDEX IF NOT EXISTS idx_history_last_opened ON cad_history(is_pinned DESC, last_opened_at DESC);
```

---

## 3. WebView2 Virtual Hosts & RPC Contract

### 3.1 Virtual Hosts
- `https://app.fcad.local/` -> mapped to bundled `web/` (built `src-web/dist`).
- `https://data.fcad.local/` -> mapped to `<AppBase>/data/`.
  - Models: `https://data.fcad.local/models/<id>.fcad`
  - Thumbnails: `https://data.fcad.local/thumbs/<id>.webp`

### 3.2 JSON-RPC Protocol (`chrome.webview.postMessage`)

Request envelope (TypeScript -> C#):
```json
{ "id": "req-1", "method": "<methodName>", "params": { ... } }
```

Response envelope (C# -> TypeScript):
```json
{ "id": "req-1", "ok": true, "result": { ... }, "error": null }
```

Host push event (C# -> TypeScript, `id` omitted):
```json
{ "event": "openFileRequested", "payload": { "path": "C:\\...\\drawing.dwg" } }
```

Required RPC Methods:
1. `pickAndOpenCadFile({})` -> Opens WinForms `OpenFileDialog` (`*.dwg;*.dxf`), imports/deduplicates, returns `OpenCadResult`.
2. `openCadPath({ path, conflictAction? })` -> `conflictAction`: `null | "updateExisting" | "saveAsNew"`. If `source_path` matches an existing row with a different `file_hash` and `conflictAction` is omitted, return `{ status: "conflict", existing: HistorySummary, newFileHash, sourcePath, sourceName }`. Otherwise return `{ status: "opened", item: HistoryDetail, modelUrl, deduplicated: boolean }`.
3. `listHistory({ keyword?, limit? })` -> Returns `{ items: HistorySummary[], totalFcadBytes: number }`.
4. `openHistoryItem({ id })` -> Updates `last_opened_at`, returns `{ item: HistoryDetail, modelUrl }`.
5. `updateHistoryMeta({ id, displayTitle?, remark?, tags?, isPinned? })` -> Updates fields and `updated_at`, returns updated `HistoryDetail`.
6. `saveHistoryThumbnail({ id, base64Webp })` -> Writes `data/thumbs/<id>.webp`, returns `{ thumbUrl }`.
7. `saveHistoryViewState({ id, camX, camY, camZoom, hiddenLayers })` -> Persists `last_cam_x`, `last_cam_y`, `last_cam_zoom`, `hidden_layers`.
8. `deleteHistoryItem({ id })` -> Deletes SQLite row and removes `data/models/<id>.fcad` and `data/thumbs/<id>.webp`.
9. `exportWebPackage({ id, mode })` -> `mode`: `"folder" | "singleHtml"`. Prompts `SaveFileDialog` / `FolderBrowserDialog`, exports standalone ultra-smooth HTML viewer (either `index.html` + `model.fcad` or self-contained single `.html` with embedded base64 `.fcad`), returns `{ outputPath }`.
10. `generateBenchmarkSample({ lineCount? })` -> Generates a synthetic `.fcad` benchmark (default `200000` lines across multiple layers/styles) and registers it in history so performance can be verified immediately without external CAD files.
