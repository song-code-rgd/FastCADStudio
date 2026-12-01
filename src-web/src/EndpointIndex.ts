import type { FcadModel } from './fcadLoader';

const SIZE = 96;

export class EndpointIndex {
  private readonly heads = new Int32Array(SIZE * SIZE).fill(-1);
  private readonly links: Int32Array;
  private readonly left: number;
  private readonly bottom: number;
  private readonly scaleX: number;
  private readonly scaleY: number;
  x = 0;
  y = 0;

  constructor(private readonly model: FcadModel) {
    const [left, bottom, right, top] = model.bbox;
    this.left = left;
    this.bottom = bottom;
    this.scaleX = right > left ? SIZE / (right - left) : 0;
    this.scaleY = top > bottom ? SIZE / (top - bottom) : 0;
    this.links = new Int32Array(model.lineCount * 2);
    for (let i = 0; i < this.links.length; i++) {
      const offset = Math.floor(i / 2) * 6 + (i & 1) * 2;
      const cell = this.col(model.lineFloats[offset]) + this.row(model.lineFloats[offset + 1]) * SIZE;
      this.links[i] = this.heads[cell];
      this.heads[cell] = i;
    }
  }

  find(x: number, y: number, radius: number, visible: Uint8Array): boolean {
    const right = this.col(x + radius), top = this.row(y + radius);
    const left = this.col(x - radius), bottom = this.row(y - radius);
    let nearest = radius * radius;
    let found = false;
    for (let row = bottom; row <= top; row++) for (let col = left; col <= right; col++) {
      for (let i = this.heads[row * SIZE + col]; i >= 0; i = this.links[i]) {
        const start = Math.floor(i / 2) * 6;
        if (!visible[this.model.lineWords[start + 5] & 65535]) continue;
        const offset = start + (i & 1) * 2;
        const sx = this.model.lineFloats[offset], sy = this.model.lineFloats[offset + 1];
        const dx = sx - x, dy = sy - y;
        const distance = dx * dx + dy * dy;
        if (distance >= nearest) continue;
        nearest = distance;
        found = true;
        this.x = sx;
        this.y = sy;
      }
    }
    return found;
  }

  private col(x: number): number { return Math.max(0, Math.min(SIZE - 1, Math.floor((x - this.left) * this.scaleX))); }
  private row(y: number): number { return Math.max(0, Math.min(SIZE - 1, Math.floor((y - this.bottom) * this.scaleY))); }
}
