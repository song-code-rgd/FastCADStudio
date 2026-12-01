import { Camera, type ViewState } from './Camera';
import { EndpointIndex } from './EndpointIndex';
import { GlDrawing } from './GlDrawing';
import { cssColor, type FcadModel, type Label } from './fcadLoader';

export interface TileMapManifest {
  version: number;
  title: string;
  tileSize: number;
  renderSize: number;
  minZoom: number;
  maxZoom: number;
  originX: number;
  originY: number;
  bbox: [number, number, number, number];
  worldMinX: number;
  worldMaxY: number;
  worldSize: number;
  format: string;
  background: string;
  tileCount: number;
  tiles: string[];
}

interface RenderLabel extends Label {
  rows: string[];
  colorCss: string;
  radius: number;
}

interface CachedTile {
  image: CanvasImageSource;
  width: number;
  height: number;
  close?: () => void;
}

interface PendingTile {
  key: string;
  z: number;
  x: number;
  y: number;
}

const MAX_CACHE = 48;
const MAX_CONCURRENT = 6;
const LABEL_FONT = '100px "Microsoft YaHei UI", "Segoe UI", "Noto Sans CJK SC", sans-serif';

export class TileEngine {
  private readonly ctx: CanvasRenderingContext2D;
  private readonly camera: Camera;
  private readonly visible = new Uint8Array(65536);
  private readonly cache = new Map<string, CachedTile>();
  private readonly inflight = new Set<string>();
  private readonly failed = new Set<string>();
  private readonly queue: PendingTile[] = [];
  private readonly objectUrls: string[] = [];

  private ratio = 1;
  private frame = 0;
  private lastFrame = 0;
  private fps = 0;
  private hudTimer = 0;
  private readoutTimer = 0;
  private activeLoads = 0;

  private manifest?: TileMapManifest;
  private tileBaseUrl = '';
  private availableTiles?: Set<string>;
  private folderFiles?: Map<string, File>;
  private dynamicModel?: FcadModel;
  private dynamicLabels: RenderLabel[] = [];
  private endpoints?: EndpointIndex;

  private offGlCanvas?: HTMLCanvasElement;
  private offGl?: WebGL2RenderingContext;
  private offDrawing?: GlDrawing;

  private showGrid = false;
  private debug = false;
  private snap = false;
  private snapped = false;
  private cursorX = 0;
  private cursorY = 0;
  private points = 0;
  private ax = 0;
  private ay = 0;
  private bx = 0;
  private by = 0;
  private sourceLabel = '静态金字塔瓦片';
  private lastZoomLevel = 0;
  private lastVisibleTiles = 0;

  onSettled?: () => void;
  onReadout?: (x: number, y: number, distance: number | null, snapped: boolean, points: number) => void;
  onHud?: (info: { zoomLevel: number; visibleTiles: number; cachedTiles: number; sourceLabel: string; fps: number }) => void;

  constructor(private readonly canvas: HTMLCanvasElement) {
    const ctx = canvas.getContext('2d');
    if (!ctx) throw new Error('当前设备不支持 2D Canvas 瓦片渲染。');
    this.ctx = ctx;
    this.camera = new Camera(canvas, this.invalidate, this.measureClick, () => this.onSettled?.());
    new ResizeObserver(this.resize).observe(canvas);
    window.addEventListener('resize', this.resize);
  }

  async setTileMapUrl(url: string, state?: ViewState): Promise<TileMapManifest> {
    const response = await fetch(url, { cache: 'no-store' });
    if (!response.ok) throw new Error(`无法加载瓦片清单（HTTP ${response.status}）。`);
    const manifest = (await response.json()) as TileMapManifest;
    this.validateManifest(manifest);

    this.resetResources();
    const cleanUrl = url.split('#')[0].split('?')[0];
    this.tileBaseUrl = cleanUrl.slice(0, cleanUrl.lastIndexOf('/') + 1);
    this.manifest = manifest;
    this.availableTiles = new Set(manifest.tiles);
    this.sourceLabel = '静态金字塔瓦片';
    this.applyViewState(manifest, state);
    return manifest;
  }

  async setTileFolderFiles(files: FileList, state?: ViewState): Promise<TileMapManifest> {
    const byPath = new Map<string, File>();
    let manifestFile: File | undefined;
    for (const file of Array.from(files)) {
      const rel = (file.webkitRelativePath || file.name).replace(/\\/g, '/');
      const idx = rel.indexOf('/tiles/');
      if (idx >= 0) {
        byPath.set(rel.slice(idx + 1), file);
      } else if (rel.startsWith('tiles/')) {
        byPath.set(rel, file);
      } else if (file.name.toLowerCase() === 'tilemap.json') {
        manifestFile = file;
      }
    }
    if (!manifestFile) throw new Error('所选文件夹中未找到 tilemap.json 瓦片清单文件。');

    const manifest = JSON.parse(await manifestFile.text()) as TileMapManifest;
    this.validateManifest(manifest);

    this.resetResources();
    this.manifest = manifest;
    this.availableTiles = new Set(manifest.tiles);
    this.folderFiles = byPath;
    this.sourceLabel = '本地目录瓦片';
    this.applyViewState(manifest, state);
    return manifest;
  }

  setDynamicModel(model: FcadModel, visibleLayers: Uint8Array, title: string, state?: ViewState): void {
    this.resetResources();
    this.visible.set(visibleLayers);
    this.dynamicModel = model;
    this.endpoints = this.snap ? new EndpointIndex(model) : undefined;
    this.dynamicLabels = model.texts.map(label => {
      const rows = label.text.split('\n');
      let columns = 0;
      for (const row of rows) columns = Math.max(columns, row.length);
      return {
        ...label,
        rows,
        colorCss: cssColor(label.color),
        radius: Math.hypot(columns, rows.length * 1.2) * label.height
      };
    });

    const minX = model.bbox[0], minY = model.bbox[1], maxX = model.bbox[2], maxY = model.bbox[3];
    const spanX = Math.max(1e-3, maxX - minX);
    const spanY = Math.max(1e-3, maxY - minY);
    const worldSize = Math.max(spanX, spanY) * 1.08;
    const cx = (minX + maxX) * 0.5;
    const cy = (minY + maxY) * 0.5;

    const manifest: TileMapManifest = {
      version: 1,
      title,
      tileSize: 256,
      renderSize: 512,
      minZoom: 0,
      maxZoom: 7,
      originX: model.originX,
      originY: model.originY,
      bbox: [minX, minY, maxX, maxY],
      worldMinX: cx - worldSize * 0.5,
      worldMaxY: cy + worldSize * 0.5,
      worldSize,
      format: 'dynamic',
      background: '#111619',
      tileCount: 0,
      tiles: []
    };

    this.ensureDynamicBaker(model);
    this.manifest = manifest;
    this.sourceLabel = '动态实时瓦片';
    this.applyViewState(manifest, state);
  }

  clear(): void {
    this.resetResources();
    this.camera.width = 0;
    this.camera.height = 0;
    this.camera.reset(0, 0, 1);
    cancelAnimationFrame(this.frame);
    this.frame = 0;
    this.canvas.width = 1;
    this.canvas.height = 1;
    this.ctx.setTransform(1, 0, 0, 1, 0, 0);
    this.ctx.clearRect(0, 0, 1, 1);
  }

  fitToScreen(): void {
    if (!this.manifest) return;
    this.camera.fit(new Float32Array(this.manifest.bbox));
  }

  getCamera(): { x: number; y: number; zoom: number } {
    return { x: this.camera.x, y: this.camera.y, zoom: this.camera.zoom };
  }

  setCamera(x: number, y: number, zoom: number): void {
    this.camera.reset(x, y, zoom);
  }

  setLayerVisible(id: number, visible: boolean): void {
    this.visible[id] = Number(visible);
    if (!this.dynamicModel) return;
    this.offDrawing?.setVisible(id, this.visible[id]);
    this.clearCache();
    this.queue.length = 0;
    this.inflight.clear();
    this.invalidate();
  }

  setShowGrid(enabled: boolean): void {
    this.showGrid = enabled;
    this.invalidate();
  }

  setMeasure(enabled: boolean): void {
    this.camera.measuring = enabled;
    this.points = 0;
    this.canvas.classList.toggle('measuring', enabled);
    this.invalidate();
  }

  setSnap(enabled: boolean): void {
    this.snap = enabled;
    if (enabled && this.dynamicModel && !this.endpoints) this.endpoints = new EndpointIndex(this.dynamicModel);
    else if (!enabled) {
      this.endpoints = undefined;
      this.snapped = false;
    }
    this.invalidate();
  }

  setDebug(enabled: boolean): void {
    this.debug = enabled;
    if (enabled) this.reportHud();
  }

  private validateManifest(manifest: TileMapManifest): void {
    if (!manifest || manifest.version !== 1 || !Number.isFinite(manifest.worldSize) || manifest.worldSize <= 0
      || !Array.isArray(manifest.bbox) || manifest.bbox.length !== 4)
      throw new Error('tilemap.json 格式无效。');
  }

  private applyViewState(manifest: TileMapManifest, state?: ViewState): void {
    this.resize();
    if (state && state.camZoom > 0) this.camera.reset(state.camX, state.camY, state.camZoom);
    else this.camera.fit(new Float32Array(manifest.bbox), false);
    this.invalidate();
  }

  private ensureDynamicBaker(model: FcadModel): void {
    if (!this.offGlCanvas) {
      this.offGlCanvas = document.createElement('canvas');
      this.offGlCanvas.width = 512;
      this.offGlCanvas.height = 512;
      const gl = this.offGlCanvas.getContext('webgl2', { alpha: true, antialias: false, preserveDrawingBuffer: true });
      if (!gl) throw new Error('WebGL2 不可用，无法实时生成动态瓦片。');
      this.offGl = gl;
      this.offDrawing = new GlDrawing(gl, this.visible);
    }
    this.offDrawing?.upload(model, this.visible);
  }

  private resetResources(): void {
    this.manifest = undefined;
    this.tileBaseUrl = '';
    this.availableTiles = undefined;
    this.folderFiles = undefined;
    this.dynamicModel = undefined;
    this.dynamicLabels = [];
    this.endpoints = undefined;
    this.points = 0;
    this.queue.length = 0;
    this.inflight.clear();
    this.failed.clear();
    this.clearCache();
    while (this.objectUrls.length) URL.revokeObjectURL(this.objectUrls.pop()!);
    if (this.offGl) {
      this.offDrawing?.upload(undefined, this.visible);
      this.offGl.getExtension('WEBGL_lose_context')?.loseContext();
    }
    this.offGlCanvas = undefined;
    this.offGl = undefined;
    this.offDrawing = undefined;
  }

  private clearCache(): void {
    for (const tile of this.cache.values()) tile.close?.();
    this.cache.clear();
  }

  private resize = (): void => {
    const ratio = Math.min(2, window.devicePixelRatio || 1);
    const width = this.canvas.clientWidth;
    const height = this.canvas.clientHeight;
    if (!width || !height || (width === this.camera.width && height === this.camera.height && ratio === this.ratio)) return;
    this.ratio = ratio;
    this.camera.width = width;
    this.camera.height = height;
    this.canvas.width = Math.round(width * ratio);
    this.canvas.height = Math.round(height * ratio);
    this.invalidate();
  };

  private invalidate = (): void => {
    if (!this.frame && this.camera.width && this.camera.height && this.manifest)
      this.frame = requestAnimationFrame(this.tick);
  };

  private tick = (now: number): void => {
    this.frame = 0;
    const manifest = this.manifest;
    if (!manifest) return;

    const elapsed = now - this.lastFrame;
    this.camera.update(elapsed > 150 ? 16.7 : Math.min(elapsed, 48));
    if (elapsed < 150) this.fps = this.fps * 0.82 + 180 / Math.max(1, elapsed);
    else this.fps = 0;
    this.lastFrame = now;

    this.updateCursor();
    this.render();

    if (this.onReadout && !this.readoutTimer) this.readoutTimer = window.setTimeout(this.reportCursor, 0);
    if (this.debug && !this.hudTimer) this.hudTimer = window.setTimeout(this.reportHud, 180);
    if (this.camera.moving) this.invalidate();
  };

  private render(): void {
    const manifest = this.manifest;
    if (!manifest) return;

    const ctx = this.ctx;
    const camera = this.camera;
    const width = camera.width;
    const height = camera.height;
    const cx = width * 0.5;
    const cy = height * 0.5;
    const scale = camera.zoom;

    ctx.setTransform(this.ratio, 0, 0, this.ratio, 0, 0);
    ctx.fillStyle = manifest.background || '#111619';
    ctx.fillRect(0, 0, width, height);

    const targetScale = (manifest.worldSize * scale * Math.min(2, this.ratio)) / manifest.renderSize;
    const rawZoom = Number.isFinite(targetScale) && targetScale > 0 ? Math.ceil(Math.log2(targetScale)) : manifest.minZoom;
    const z = Math.max(manifest.minZoom, Math.min(manifest.maxZoom, rawZoom));
    const grid = 1 << z;
    const tileWorld = manifest.worldSize / grid;

    const viewMinX = camera.x - cx / scale;
    const viewMaxX = camera.x + cx / scale;
    const viewMinY = camera.y - cy / scale;
    const viewMaxY = camera.y + cy / scale;

    const tx0 = Math.max(0, Math.floor((viewMinX - manifest.worldMinX) / tileWorld));
    const tx1 = Math.min(grid - 1, Math.floor((viewMaxX - manifest.worldMinX) / tileWorld));
    const ty0 = Math.max(0, Math.floor((manifest.worldMaxY - viewMaxY) / tileWorld));
    const ty1 = Math.min(grid - 1, Math.floor((manifest.worldMaxY - viewMinY) / tileWorld));

    this.queue.length = 0;
    let visibleCount = 0;
    let dynamicBakedNow = 0;

    for (let ty = ty0; ty <= ty1; ty++) {
      for (let tx = tx0; tx <= tx1; tx++) {
        const key = `${z}/${tx}/${ty}`;
        if (this.availableTiles && !this.availableTiles.has(key)) {
          // Even if leaf tile is empty, ancestor might have content at boundary; check fallback silently.
          this.drawFallback(z, tx, ty, manifest, cx, cy, scale, tileWorld);
          continue;
        }
        visibleCount++;
        const tileMinX = manifest.worldMinX + tx * tileWorld;
        const tileMaxY = manifest.worldMaxY - ty * tileWorld;
        const sx = cx + (tileMinX - camera.x) * scale;
        const sy = cy - (tileMaxY - camera.y) * scale;
        const sw = tileWorld * scale;

        let cached = this.touchCache(key);
        if (!cached && this.dynamicModel && dynamicBakedNow < 4) {
          cached = this.bakeDynamicTile(z, tx, ty, key);
          if (cached) dynamicBakedNow++;
        }

        if (cached) {
          ctx.drawImage(cached.image, sx, sy, sw, sw);
        } else {
          this.drawFallback(z, tx, ty, manifest, cx, cy, scale, tileWorld);
          if (!this.inflight.has(key) && !this.failed.has(key)) {
            this.queue.push({ key, z, x: tx, y: ty });
          }
        }

        if (this.showGrid) {
          ctx.strokeStyle = 'rgba(168, 223, 202, 0.28)';
          ctx.lineWidth = 1;
          ctx.strokeRect(sx, sy, sw, sw);
          if (sw >= 64) {
            ctx.fillStyle = 'rgba(209, 244, 229, 0.72)';
            ctx.font = '11px Consolas, monospace';
            ctx.fillText(key, sx + 6, sy + 15);
          }
        }
      }
    }

    if (this.dynamicModel && this.queue.length > 0) {
      // Schedule remaining unbaked dynamic tiles in next animation frame without dropping current FPS.
      this.invalidate();
    } else {
      this.pumpStaticQueue();
    }

    this.lastZoomLevel = z;
    this.lastVisibleTiles = visibleCount;

    if (this.points) {
      const ax = cx + (this.ax - camera.x) * scale;
      const ay = cy - (this.ay - camera.y) * scale;
      const x = cx + ((this.points === 2 ? this.bx : this.cursorX) - camera.x) * scale;
      const y = cy - ((this.points === 2 ? this.by : this.cursorY) - camera.y) * scale;
      ctx.strokeStyle = ctx.fillStyle = '#82dccb';
      ctx.lineWidth = 1.5;
      ctx.beginPath();
      ctx.moveTo(ax, ay);
      ctx.lineTo(x, y);
      ctx.stroke();
      ctx.fillRect(ax - 3, ay - 3, 6, 6);
      if (this.points === 2) ctx.fillRect(x - 3, y - 3, 6, 6);
    }
    if (camera.hovered && this.snapped) {
      const x = cx + (this.cursorX - camera.x) * scale;
      const y = cy - (this.cursorY - camera.y) * scale;
      ctx.strokeStyle = '#ffd199';
      ctx.lineWidth = 1;
      ctx.strokeRect(x - 5, y - 5, 10, 10);
    }
  }

  private drawFallback(
    z: number, tx: number, ty: number, manifest: TileMapManifest,
    cx: number, cy: number, scale: number, tileWorld: number
  ): void {
    const tileMinX = manifest.worldMinX + tx * tileWorld;
    const tileMaxY = manifest.worldMaxY - ty * tileWorld;
    const sx = cx + (tileMinX - this.camera.x) * scale;
    const sy = cy - (tileMaxY - this.camera.y) * scale;
    const sw = tileWorld * scale;

    for (let az = z - 1; az >= manifest.minZoom; az--) {
      const shift = z - az;
      const ax = tx >> shift;
      const ay = ty >> shift;
      const aKey = `${az}/${ax}/${ay}`;
      const ancestor = this.cache.get(aKey);
      if (!ancestor) continue;

      const subCount = 1 << shift;
      const srcW = ancestor.width / subCount;
      const srcH = ancestor.height / subCount;
      const subX = tx & (subCount - 1);
      const subY = ty & (subCount - 1);
      this.ctx.drawImage(ancestor.image, subX * srcW, subY * srcH, srcW, srcH, sx, sy, sw, sw);
      return;
    }
  }

  private pumpStaticQueue(): void {
    if (!this.manifest || this.dynamicModel) return;
    while (this.activeLoads < MAX_CONCURRENT && this.queue.length > 0) {
      const next = this.queue.shift()!;
      if (this.cache.has(next.key) || this.inflight.has(next.key) || this.failed.has(next.key)) continue;
      this.loadStaticTile(next);
    }
  }

  private async loadStaticTile(item: PendingTile): Promise<void> {
    const manifest = this.manifest;
    if (!manifest) return;
    this.inflight.add(item.key);
    this.activeLoads++;
    try {
      const rel = `tiles/${item.z}/${item.x}/${item.y}.${manifest.format || 'png'}`;
      let blob: Blob;
      if (this.folderFiles) {
        const file = this.folderFiles.get(rel);
        if (!file) {
          this.failed.add(item.key);
          return;
        }
        blob = file;
      } else {
        const response = await fetch(this.tileBaseUrl + rel, { cache: 'force-cache' });
        if (!response.ok) {
          this.failed.add(item.key);
          return;
        }
        blob = await response.blob();
      }

      const bitmap = await createImageBitmap(blob);
      if (!this.manifest) {
        bitmap.close();
        return;
      }
      this.putCache(item.key, {
        image: bitmap,
        width: bitmap.width || manifest.renderSize,
        height: bitmap.height || manifest.renderSize,
        close: () => bitmap.close()
      });
      this.invalidate();
    } catch {
      this.failed.add(item.key);
    } finally {
      this.inflight.delete(item.key);
      this.activeLoads--;
      if (this.queue.length > 0) this.pumpStaticQueue();
    }
  }

  private bakeDynamicTile(z: number, tx: number, ty: number, key: string): CachedTile | undefined {
    const manifest = this.manifest;
    const model = this.dynamicModel;
    const gl = this.offGl;
    const drawing = this.offDrawing;
    const glCanvas = this.offGlCanvas;
    if (!manifest || !model || !gl || !drawing || !glCanvas) return undefined;

    const size = manifest.renderSize;
    const grid = 1 << z;
    const tileWorld = manifest.worldSize / grid;
    const tileCenterX = manifest.worldMinX + (tx + 0.5) * tileWorld;
    const tileCenterY = manifest.worldMaxY - (ty + 0.5) * tileWorld;
    const zoom = (size / tileWorld) * 0.5;

    drawing.render(model, tileCenterX, tileCenterY, zoom, size, size, 2);

    const tileCanvas = document.createElement('canvas');
    tileCanvas.width = size;
    tileCanvas.height = size;
    const tctx = tileCanvas.getContext('2d');
    if (!tctx) return undefined;
    tctx.fillStyle = manifest.background;
    tctx.fillRect(0, 0, size, size);
    tctx.drawImage(glCanvas, 0, 0);

    if (this.dynamicLabels.length > 0) {
      const half = size * 0.5;
      const labelZoom = size / tileWorld;
      tctx.save();
      tctx.font = LABEL_FONT;
      tctx.textBaseline = 'alphabetic';
      tctx.textAlign = 'left';
      for (let i = 0; i < this.dynamicLabels.length; i++) {
        const label = this.dynamicLabels[i];
        if (!this.visible[label.layerId]) continue;
        const labelPx = label.height * labelZoom;
        if (labelPx < 2.2) continue;
        const px = half + (label.x - tileCenterX) * labelZoom;
        const py = half - (label.y - tileCenterY) * labelZoom;
        const radius = label.radius * labelZoom;
        if (px + radius < 0 || px - radius > size || py + radius < 0 || py - radius > size) continue;
        tctx.save();
        tctx.translate(px, py);
        tctx.rotate(-label.rotationRad);
        tctx.scale(labelPx * 0.01, labelPx * 0.01);
        tctx.fillStyle = label.colorCss;
        for (let r = 0; r < label.rows.length; r++) tctx.fillText(label.rows[r], 0, r * 120);
        tctx.restore();
      }
      tctx.restore();
    }

    const entry: CachedTile = { image: tileCanvas, width: size, height: size };
    this.putCache(key, entry);
    return entry;
  }

  private touchCache(key: string): CachedTile | undefined {
    const entry = this.cache.get(key);
    if (!entry) return undefined;
    this.cache.delete(key);
    this.cache.set(key, entry);
    return entry;
  }

  private putCache(key: string, entry: CachedTile): void {
    if (this.cache.has(key)) this.cache.delete(key);
    this.cache.set(key, entry);
    while (this.cache.size > MAX_CACHE) {
      const oldest = this.cache.keys().next().value;
      if (oldest === undefined) break;
      const old = this.cache.get(oldest);
      this.cache.delete(oldest);
      old?.close?.();
    }
  }

  private updateCursor(): void {
    const camera = this.camera;
    this.snapped = false;
    if (!camera.hovered) return;
    const x = camera.x + (camera.pointerX - camera.width / 2) / camera.zoom;
    const y = camera.y - (camera.pointerY - camera.height / 2) / camera.zoom;
    this.cursorX = x;
    this.cursorY = y;
    if (this.snap && !camera.dragging && this.endpoints?.find(x, y, 10 / camera.zoom, this.visible)) {
      this.snapped = true;
      this.cursorX = this.endpoints.x;
      this.cursorY = this.endpoints.y;
    }
  }

  private measureClick = (): void => {
    this.updateCursor();
    if (this.points === 1) {
      this.bx = this.cursorX;
      this.by = this.cursorY;
      this.points = 2;
    } else {
      this.ax = this.cursorX;
      this.ay = this.cursorY;
      this.points = 1;
    }
  };

  private reportCursor = (): void => {
    this.readoutTimer = 0;
    const manifest = this.manifest;
    if (!manifest) return;
    const distance = this.points
      ? Math.hypot((this.points === 2 ? this.bx : this.cursorX) - this.ax,
        (this.points === 2 ? this.by : this.cursorY) - this.ay)
      : null;
    this.onReadout?.(this.cursorX + manifest.originX, this.cursorY + manifest.originY, distance, this.snapped, this.points);
  };

  private reportHud = (): void => {
    this.hudTimer = 0;
    if (!this.debug || !this.manifest) return;
    const elapsed = performance.now() - this.lastFrame;
    this.onHud?.({
      zoomLevel: this.lastZoomLevel,
      visibleTiles: this.lastVisibleTiles,
      cachedTiles: this.cache.size,
      sourceLabel: this.sourceLabel,
      fps: elapsed < 150 ? this.fps : 0
    });
    if (elapsed < 150 && this.camera.moving) this.hudTimer = window.setTimeout(this.reportHud, 180);
  };
}
