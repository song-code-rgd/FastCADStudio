import { cssColor, type FcadModel, type Label } from './fcadLoader';
import { Camera, type ViewState } from './Camera';
import { EndpointIndex } from './EndpointIndex';
import { GlDrawing, MEGA_THRESHOLD } from './GlDrawing';

interface RenderLabel extends Label { rows: string[]; colorCss: string; radius: number }
const LABEL_FONT = '100px "Segoe UI", "Microsoft YaHei", "Noto Sans CJK SC", sans-serif';

export class WebGL2Engine {
  private readonly gl: WebGL2RenderingContext;
  private readonly ink: CanvasRenderingContext2D;
  private drawing: GlDrawing;
  private readonly camera: Camera;
  private readonly visible = new Uint8Array(65536);
  private ratio = 1;
  private frame = 0;
  private geometryDirty = false;
  private needCrisp = false;
  private lastDrawCalls = 0;
  private lastFrame = 0;
  private fps = 0;
  private hudTimer = 0;
  private readoutTimer = 0;
  private labels: RenderLabel[] = [];
  private model?: FcadModel;
  private firstRender?: () => void;
  private endpoints?: EndpointIndex;
  private snap = false;
  private snapped = false;
  private cursorX = 0;
  private cursorY = 0;
  private points = 0;
  private ax = 0;
  private ay = 0;
  private bx = 0;
  private by = 0;
  private debug = false;
  onSettled?: () => void;
  onReadout?: (x: number, y: number, distance: number | null, snapped: boolean, points: number) => void;
  onHud?: (fps: number, drawCalls: number) => void;

  constructor(private readonly canvas: HTMLCanvasElement, private readonly overlay: HTMLCanvasElement) {
    const gl = canvas.getContext('webgl2', { alpha: true, antialias: false });
    const ink = overlay.getContext('2d');
    if (!gl || !ink) throw new Error('当前设备不支持 WebGL2 渲染。');
    this.gl = gl;
    this.ink = ink;
    this.drawing = new GlDrawing(gl, this.visible);
    this.camera = new Camera(canvas, this.invalidate, this.measureClick, () => this.onSettled?.());
    new ResizeObserver(this.resize).observe(canvas);
    window.addEventListener('resize', this.resize);
    canvas.addEventListener('webglcontextlost', event => {
      event.preventDefault();
      cancelAnimationFrame(this.frame);
      this.frame = 0;
    });
    canvas.addEventListener('webglcontextrestored', () => {
      this.drawing = new GlDrawing(gl, this.visible);
      this.drawing.upload(this.model, this.visible);
      this.invalidate();
    });
  }

  setModel(model: FcadModel, state?: ViewState, afterFirstRender?: () => void): void {
    this.model = model;
    this.points = 0;
    this.camera.hovered = false;
    this.firstRender = afterFirstRender;
    this.endpoints = this.snap ? new EndpointIndex(model) : undefined;
    this.visible.fill(0);
    for (const layer of model.layers) this.visible[layer.id] = state ? 1 : Number(layer.visible);
    if (state) for (const id of state.hiddenLayers) this.visible[id] = 0;

    this.labels = model.texts.map(label => {
      const rows = label.text.split('\n');
      let columns = 0;
      for (const row of rows) columns = Math.max(columns, row.length);
      return { ...label, rows, colorCss: cssColor(label.color), radius: Math.hypot(columns, rows.length * 1.2) * label.height };
    });
    this.drawing.upload(model, this.visible);
    if (!this.snap && model.lineCount > 200_000) {
      model.lineBytes = new Uint8Array(0);
      model.lineFloats = new Float32Array(0);
      model.lineWords = new Uint32Array(0);
      model.triangleBytes = new Uint8Array(0);
    }
    this.resize();
    if (state && state.camZoom > 0) this.camera.reset(state.camX, state.camY, state.camZoom);
    else this.camera.fit(model.bbox, false);
  }

  clear(): void {
    this.model = undefined;
    this.firstRender = undefined;
    this.endpoints = undefined;
    this.labels = [];
    this.needCrisp = false;
    this.lastDrawCalls = 0;
    this.camera.width = 0;
    this.camera.height = 0;
    this.camera.reset(0, 0, 1);
    cancelAnimationFrame(this.frame);
    this.frame = 0;
    this.canvas.width = this.canvas.height = 1;
    this.overlay.width = this.overlay.height = 1;
    this.drawing.upload(undefined, this.visible);
  }

  fitToScreen(): void { if (this.model) this.camera.fit(this.model.bbox); }
  getCamera(): { x: number; y: number; zoom: number } { return { x: this.camera.x, y: this.camera.y, zoom: this.camera.zoom }; }
  setCamera(x: number, y: number, zoom: number): void { this.camera.reset(x, y, zoom); }
  getVisibleArray(): Uint8Array { return this.visible; }
  isLayerVisible(id: number): boolean { return this.visible[id] !== 0; }

  setLayerVisible(id: number, visible: boolean): void {
    this.visible[id] = Number(visible);
    this.drawing.setVisible(id, this.visible[id]);
    this.invalidate();
    this.camera.scheduleSettled();
  }

  viewState(): ViewState {
    const hiddenLayers: number[] = [];
    if (this.model) for (const layer of this.model.layers) if (!this.visible[layer.id]) hiddenLayers.push(layer.id);
    return { camX: this.camera.x, camY: this.camera.y, camZoom: this.camera.zoom, hiddenLayers };
  }

  setMeasure(enabled: boolean): void {
    this.camera.measuring = enabled;
    this.points = 0;
    this.canvas.classList.toggle('measuring', enabled);
    this.invalidate(false);
  }

  setSnap(enabled: boolean): void {
    this.snap = enabled;
    if (enabled && this.model && !this.endpoints && this.model.lineFloats.length > 0)
      this.endpoints = new EndpointIndex(this.model);
    else if (!enabled) {
      this.endpoints = undefined;
      this.snapped = false;
    }
    this.invalidate(false);
  }

  setDebug(enabled: boolean): void {
    this.debug = enabled;
    if (enabled) this.reportHud();
  }

  captureThumbnail(): string | null {
    const width = this.canvas.width, height = this.canvas.height;
    const thumb = document.createElement('canvas');
    thumb.width = 320;
    thumb.height = 200;
    const ctx = thumb.getContext('2d');
    if (!ctx || !width || !height) return null;
    ctx.fillStyle = '#141a1e';
    ctx.fillRect(0, 0, 320, 200);
    const scale = Math.min(320 / width, 200 / height);
    const w = width * scale, h = height * scale, x = (320 - w) / 2, y = (200 - h) / 2;
    ctx.drawImage(this.canvas, x, y, w, h);
    ctx.drawImage(this.overlay, x, y, w, h);
    const data = thumb.toDataURL('image/webp', 0.83);
    const prefix = 'data:image/webp;base64,';
    return data.startsWith(prefix) ? data.slice(prefix.length) : null;
  }

  private resize = (): void => {
    const ratio = Math.min(2, window.devicePixelRatio || 1);
    const width = this.canvas.clientWidth, height = this.canvas.clientHeight;
    if (!width || !height || (width === this.camera.width && height === this.camera.height && ratio === this.ratio)) return;
    this.ratio = ratio;
    this.camera.width = width;
    this.camera.height = height;
    this.canvas.width = this.overlay.width = Math.round(width * ratio);
    this.canvas.height = this.overlay.height = Math.round(height * ratio);
    this.invalidate();
  };

  private invalidate = (geometry = true): void => {
    this.geometryDirty ||= geometry;
    if (!this.frame && this.camera.width && this.camera.height && this.model && !this.gl.isContextLost())
      this.frame = requestAnimationFrame(this.tick);
  };

  private tick = (now: number): void => {
    this.frame = 0;
    const model = this.model;
    if (!model) return;
    const elapsed = now - this.lastFrame;
    const changed = this.camera.update(elapsed > 150 ? 16.7 : Math.min(elapsed, 48));
    const interactive = this.camera.dragging || this.camera.moving;
    const isMega = model.lineCount > MEGA_THRESHOLD;

    if (isMega) {
      if (interactive) {
        this.fps = elapsed < 150 ? this.fps * 0.82 + 180 / Math.max(1, elapsed) : 0;
        this.lastFrame = now;
        this.drawing.cancelRefining();
        this.geometryDirty = true;
        if (this.drawing.canSnapshot()) {
          this.drawing.blitSnapshot(this.camera.x, this.camera.y, this.camera.zoom,
            this.canvas.width, this.canvas.height, this.ratio);
          this.lastDrawCalls = 1;
        } else {
          this.lastDrawCalls = this.drawing.beginProgressive(model, this.camera.x, this.camera.y, this.camera.zoom,
            this.canvas.width, this.canvas.height, this.ratio);
        }
      } else if (this.geometryDirty || changed || !this.drawing.canSnapshot()) {
        this.fps = elapsed < 150 ? this.fps * 0.82 + 180 / Math.max(1, elapsed) : 0;
        this.lastFrame = now;
        this.geometryDirty = false;
        this.lastDrawCalls = this.drawing.beginProgressive(model, this.camera.x, this.camera.y, this.camera.zoom,
          this.canvas.width, this.canvas.height, this.ratio);
      } else if (this.drawing.isRefining()) {
        this.fps = elapsed < 150 ? this.fps * 0.82 + 180 / Math.max(1, elapsed) : 0;
        this.lastFrame = now;
        this.lastDrawCalls = this.drawing.stepProgressive(this.camera.x, this.camera.y, this.camera.zoom,
          this.canvas.width, this.canvas.height, this.ratio);
      }
    } else if (this.geometryDirty || changed || (this.needCrisp && !interactive)) {
      this.fps = elapsed < 150 ? this.fps * 0.82 + 180 / Math.max(1, elapsed) : 0;
      this.lastFrame = now;
      this.geometryDirty = false;
      this.needCrisp = interactive;
      this.drawing.render(model, this.camera.x, this.camera.y, this.camera.zoom,
        this.canvas.width, this.canvas.height, this.ratio, interactive ? 1.0 : 0.0);
      this.lastDrawCalls = Number(Boolean(model.lineCount)) + Number(Boolean(model.triVertexCount));
    }

    this.updateCursor();
    this.renderOverlay();

    const first = this.firstRender;
    if (first) {
      this.firstRender = undefined;
      first();
    }
    if (this.onReadout && !this.readoutTimer) this.readoutTimer = window.setTimeout(this.reportCursor, 0);
    if (this.debug && !this.hudTimer) this.hudTimer = window.setTimeout(this.reportHud, 180);
    if (this.camera.moving || (isMega && !interactive && this.drawing.isRefining()) || (!isMega && this.needCrisp && !interactive)) {
      this.invalidate(false);
    }
  };

  private renderOverlay(): void {
    const ctx = this.ink, camera = this.camera;
    const width = camera.width, height = camera.height, cx = width / 2, cy = height / 2, scale = camera.zoom;
    ctx.setTransform(this.ratio, 0, 0, this.ratio, 0, 0);
    ctx.clearRect(0, 0, width, height);
    ctx.font = LABEL_FONT;
    ctx.textBaseline = 'alphabetic';
    ctx.textAlign = 'left';
    for (let i = 0; i < this.labels.length; i++) {
      const label = this.labels[i];
      if (!this.visible[label.layerId]) continue;
      const size = label.height * scale;
      if (size < 1.5) continue;
      const x = cx + (label.x - camera.x) * scale, y = cy - (label.y - camera.y) * scale;
      const radius = label.radius * scale;
      if (x + radius < 0 || x - radius > width || y + radius < 0 || y - radius > height) continue;
      ctx.save();
      ctx.translate(x, y);
      ctx.rotate(-label.rotationRad);
      ctx.scale(size * 0.01, size * 0.01);
      ctx.fillStyle = label.colorCss;
      for (let row = 0; row < label.rows.length; row++) ctx.fillText(label.rows[row], 0, row * 120);
      ctx.restore();
    }

    if (this.points) {
      const ax = cx + (this.ax - camera.x) * scale, ay = cy - (this.ay - camera.y) * scale;
      const x = cx + ((this.points === 2 ? this.bx : this.cursorX) - camera.x) * scale;
      const y = cy - ((this.points === 2 ? this.by : this.cursorY) - camera.y) * scale;
      ctx.strokeStyle = ctx.fillStyle = '#82dccb';
      ctx.lineWidth = 1.5;
      ctx.beginPath(); ctx.moveTo(ax, ay); ctx.lineTo(x, y); ctx.stroke();
      ctx.fillRect(ax - 3, ay - 3, 6, 6);
      if (this.points === 2) ctx.fillRect(x - 3, y - 3, 6, 6);
    }
    if (camera.hovered && this.snapped) {
      const x = cx + (this.cursorX - camera.x) * scale, y = cy - (this.cursorY - camera.y) * scale;
      ctx.strokeStyle = '#ffd199';
      ctx.lineWidth = 1;
      ctx.strokeRect(x - 5, y - 5, 10, 10);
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
    const model = this.model;
    if (!model) return;
    // Subtract local endpoints before restoring the large CAD origin to preserve the distance.
    const distance = this.points ? Math.hypot((this.points === 2 ? this.bx : this.cursorX) - this.ax,
      (this.points === 2 ? this.by : this.cursorY) - this.ay) : null;
    this.onReadout?.(this.cursorX + model.originX, this.cursorY + model.originY, distance, this.snapped, this.points);
  };

  private reportHud = (): void => {
    this.hudTimer = 0;
    if (!this.debug || !this.model) return;
    const elapsed = performance.now() - this.lastFrame;
    const calls = this.lastDrawCalls || (Number(Boolean(this.model.lineCount)) + Number(Boolean(this.model.triVertexCount)));
    this.onHud?.(elapsed < 150 ? this.fps : 0, calls);
    if (elapsed < 150 && (this.camera.moving || this.drawing.isRefining()))
      this.hudTimer = window.setTimeout(this.reportHud, 180);
  };
}
