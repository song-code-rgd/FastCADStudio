export interface Layer { id: number; name: string; color: number; visible: boolean }
export interface Label { x: number; y: number; height: number; rotationRad: number; layerId: number; color: number; text: string }
export interface FcadModel {
  originX: number;
  originY: number;
  bbox: Float32Array;
  lineBytes: Uint8Array;
  lineFloats: Float32Array;
  lineWords: Uint32Array;
  triangleBytes: Uint8Array;
  lineCount: number;
  triVertexCount: number;
  layers: Layer[];
  texts: Label[];
  stats: { entityCount: number; parseMs: number };
}
declare global {
  interface Window {
    __FCAD_EMBEDDED_BASE64__?: string;
    __FCAD_VIEW_MODE__?: 'vector' | 'tiles';
  }
}

export function parseFcad(buffer: ArrayBuffer): FcadModel {
  if (buffer.byteLength < 64) throw new Error('FCAD 文件头不完整。');
  const view = new DataView(buffer);
  if (view.getUint32(0, true) !== 0x44414346 || view.getUint32(4, true) !== 1)
    throw new Error('该文件不是有效的 FCAD v1 图纸。');

  const originX = view.getFloat64(8, true), originY = view.getFloat64(16, true);
  const bbox = new Float32Array(buffer, 24, 4);
  const metaOffset = view.getUint32(40, true), metaLength = view.getUint32(44, true);
  const lineOffset = view.getUint32(48, true), lineCount = view.getUint32(52, true);
  const triOffset = view.getUint32(56, true), triVertexCount = view.getUint32(60, true);
  if (![originX, originY, ...bbox].every(Number.isFinite) || bbox[2] < bbox[0] || bbox[3] < bbox[1]
    || ((metaOffset | lineOffset | triOffset) & 3) !== 0 || metaOffset < 64
    || metaOffset + metaLength > lineOffset || lineOffset + lineCount * 24 > triOffset
    || triVertexCount % 3 !== 0 || triOffset + triVertexCount * 16 > buffer.byteLength)
    throw new Error('FCAD 文件分段或包围盒数据无效。');

  const { layers, texts, stats } = JSON.parse(new TextDecoder('utf-8', { fatal: true })
    .decode(new Uint8Array(buffer, metaOffset, metaLength))) as Pick<FcadModel, 'layers' | 'texts' | 'stats'>;
  if (!Array.isArray(layers) || layers.some(layer => !Number.isInteger(layer.id) || layer.id < 0 || layer.id > 65535)
    || !Array.isArray(texts) || !stats || !Number.isFinite(stats.parseMs) || !Number.isFinite(stats.entityCount))
    throw new Error('FCAD 元数据格式无效。');

  return {
    originX, originY, bbox, lineCount, triVertexCount, layers, texts, stats,
    lineBytes: new Uint8Array(buffer, lineOffset, lineCount * 24),
    lineFloats: new Float32Array(buffer, lineOffset, lineCount * 6),
    lineWords: new Uint32Array(buffer, lineOffset, lineCount * 6),
    triangleBytes: new Uint8Array(buffer, triOffset, triVertexCount * 16)
  };
}

export async function loadFcad(source?: string | File): Promise<FcadModel> {
  if (source instanceof File) return parseFcad(await source.arrayBuffer());
  if (!source && window.__FCAD_EMBEDDED_BASE64__) {
    const base64 = window.__FCAD_EMBEDDED_BASE64__;
    const typedArray = Uint8Array as typeof Uint8Array & { fromBase64?: (text: string) => Uint8Array<ArrayBuffer> };
    if (typedArray.fromBase64) return parseFcad(typedArray.fromBase64(base64).buffer);
    const bytes = atob(base64);
    const buffer = new Uint8Array(bytes.length);
    for (let i = 0; i < bytes.length; i++) buffer[i] = bytes.charCodeAt(i);
    return parseFcad(buffer.buffer);
  }
  const response = await fetch(source ?? './model.fcad', { cache: 'no-store' });
  if (!response.ok) throw new Error(`图纸加载失败（HTTP ${response.status}）。`);
  return parseFcad(await response.arrayBuffer());
}

export function cssColor(color: number): string {
  return `rgba(${color & 255}, ${(color >>> 8) & 255}, ${(color >>> 16) & 255}, ${(color >>> 24) / 255})`;
}
