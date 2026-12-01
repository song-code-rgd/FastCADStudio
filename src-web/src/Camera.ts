const MIN_ZOOM = 1e-25;
const MAX_ZOOM = 1e12;
const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)');

export interface ViewState { camX: number; camY: number; camZoom: number; hiddenLayers: number[] }

export class Camera {
  width = 0;
  height = 0;
  x = 0;
  y = 0;
  zoom = 1;
  pointerX = 0;
  pointerY = 0;
  hovered = false;
  moving = false;
  measuring = false;
  dragging = false;
  private target = 1;
  private anchorX = 0;
  private anchorY = 0;
  private vx = 0;
  private vy = 0;
  private pointerId = -1;
  private moved = false;
  private prevX = 0;
  private prevY = 0;
  private prevTime = 0;
  private settleTimer = 0;

  constructor(private readonly canvas: HTMLCanvasElement, private readonly redraw: (geometry?: boolean) => void,
    private readonly click: () => void, private readonly settled: () => void) {
    canvas.addEventListener('wheel', this.wheel, { passive: false });
    canvas.addEventListener('pointerdown', this.down);
    canvas.addEventListener('pointermove', this.move);
    canvas.addEventListener('pointerup', this.up);
    canvas.addEventListener('pointercancel', this.cancel);
    canvas.addEventListener('lostpointercapture', this.cancel);
    canvas.addEventListener('pointerleave', () => { this.hovered = false; this.redraw(false); });
  }

  fit(bounds: Float32Array, save = true): void {
    const w = bounds[2] - bounds[0], h = bounds[3] - bounds[1];
    const fit = Math.min(w ? this.width / w : Infinity, h ? this.height / h : Infinity);
    this.reset((bounds[0] + bounds[2]) / 2, (bounds[1] + bounds[3]) / 2, Number.isFinite(fit) ? fit * 0.83 : 1);
    if (save) this.scheduleSettled();
  }

  reset(x: number, y: number, zoom: number): void {
    clearTimeout(this.settleTimer);
    this.x = x;
    this.y = y;
    this.zoom = this.target = Math.max(MIN_ZOOM, Math.min(zoom, MAX_ZOOM));
    this.vx = this.vy = 0;
    this.moving = false;
    this.redraw();
  }

  update(dt: number): boolean {
    this.moving = false;
    let changed = false;
    if (this.zoom !== this.target) {
      const remaining = this.target / this.zoom;
      this.zoomAt(Math.abs(1 - remaining) < 0.001 ? this.target
        : this.zoom * Math.pow(remaining, 1 - Math.exp(-dt / 48)));
      this.moving = this.target !== this.zoom;
      changed = true;
    }
    if (this.pointerId < 0 && (this.vx || this.vy)) {
      this.x -= this.vx * dt / this.zoom;
      this.y += this.vy * dt / this.zoom;
      const friction = Math.exp(-dt / 62);
      this.vx *= friction;
      this.vy *= friction;
      if (Math.hypot(this.vx, this.vy) < 0.016) this.vx = this.vy = 0;
      this.moving ||= this.vx !== 0 || this.vy !== 0;
      changed = true;
    }
    return changed;
  }

  private zoomAt(zoom: number): void {
    this.x += (this.anchorX - this.width / 2) * (1 / this.zoom - 1 / zoom);
    this.y -= (this.anchorY - this.height / 2) * (1 / this.zoom - 1 / zoom);
    this.zoom = zoom;
  }

  private wheel = (event: WheelEvent): void => {
    event.preventDefault();
    const multiplier = event.deltaMode === 1 ? 16 : event.deltaMode === 2 ? 120 : 1;
    this.anchorX = this.pointerX = event.offsetX;
    this.anchorY = this.pointerY = event.offsetY;
    this.hovered = true;
    this.target = Math.max(MIN_ZOOM, Math.min(MAX_ZOOM,
      this.target * Math.exp(-Math.max(-480, Math.min(480, event.deltaY * multiplier)) * 0.0018)));
    this.vx = this.vy = 0;
    if (reducedMotion.matches) this.zoomAt(this.target);
    this.redraw();
    this.scheduleSettled();
  };

  private down = (event: PointerEvent): void => {
    if (this.pointerId >= 0 || (event.button !== 0 && event.button !== 1)) return;
    event.preventDefault();
    this.canvas.setPointerCapture(event.pointerId);
    this.pointerId = event.pointerId;
    this.dragging = true;
    this.moved = event.button === 1;
    this.prevX = this.pointerX = event.offsetX;
    this.prevY = this.pointerY = event.offsetY;
    this.prevTime = event.timeStamp;
    this.hovered = true;
    this.vx = this.vy = 0;
    this.target = this.zoom;
    this.redraw(false);
  };

  private move = (event: PointerEvent): void => {
    this.pointerX = event.offsetX;
    this.pointerY = event.offsetY;
    this.hovered = true;
    let changed = false;
    if (this.pointerId === event.pointerId) {
      const dx = this.pointerX - this.prevX, dy = this.pointerY - this.prevY;
      if (!this.measuring || this.moved || Math.hypot(dx, dy) > 3) {
        this.moved = true;
        this.canvas.classList.add('panning');
        this.x -= dx / this.zoom;
        this.y += dy / this.zoom;
        const elapsed = Math.max(8, event.timeStamp - this.prevTime);
        this.vx = Math.max(-3, Math.min(3, dx / elapsed));
        this.vy = Math.max(-3, Math.min(3, dy / elapsed));
        this.prevX = this.pointerX;
        this.prevY = this.pointerY;
        this.prevTime = event.timeStamp;
        changed = true;
      }
    }
    this.redraw(changed);
  };

  private up = (event: PointerEvent): void => {
    if (this.pointerId !== event.pointerId) return;
    this.pointerId = -1;
    this.dragging = false;
    this.canvas.classList.remove('panning');
    this.pointerX = event.offsetX;
    this.pointerY = event.offsetY;
    if (this.measuring && !this.moved) this.click();
    if (event.timeStamp - this.prevTime > 75 || reducedMotion.matches) this.vx = this.vy = 0;
    if (this.moved) this.scheduleSettled();
    this.redraw(false);
  };

  private cancel = (event: PointerEvent): void => {
    if (event.pointerId !== this.pointerId) return;
    this.pointerId = -1;
    this.dragging = false;
    this.vx = this.vy = 0;
    this.canvas.classList.remove('panning');
    this.scheduleSettled();
    this.redraw(false);
  };

  scheduleSettled(): void {
    clearTimeout(this.settleTimer);
    this.settleTimer = window.setTimeout(this.reportSettled, 240);
  }

  private reportSettled = (): void => {
    if (this.dragging || this.moving || this.target !== this.zoom) this.scheduleSettled();
    else this.settled();
  };
}
