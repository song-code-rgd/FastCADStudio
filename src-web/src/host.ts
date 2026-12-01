import type { ViewState } from './Camera';

interface Bridge {
  postMessage(value: unknown): void;
  postMessageWithAdditionalObjects?(value: unknown, files: File[]): void;
  addEventListener(type: 'message', listener: (event: MessageEvent) => void): void;
}
const bridge = (window as Window & { chrome?: { webview?: Bridge } }).chrome?.webview;
export const desktop = Boolean(bridge);

export interface HistoryItem {
  id: string;
  fileHash: string;
  sourceName: string;
  sourcePath: string | null;
  displayTitle: string;
  remark: string;
  tags: string;
  isPinned: boolean;
  sourceSize: number;
  fcadSize: number;
  entityCount: number;
  layerCount: number;
  lastCamX: number | null;
  lastCamY: number | null;
  lastCamZoom: number | null;
  hiddenLayers: number[];
  updatedAt: number;
  lastOpenedAt: number;
  thumbUrl: string | null;
  tileMapUrl?: string | null;
}
export type Meta = Partial<Pick<HistoryItem, 'displayTitle' | 'remark' | 'tags' | 'isPinned'>>;
export interface OpenItem { item: HistoryItem; modelUrl: string }
export type ImportResult = (OpenItem & { status: 'opened'; deduplicated: boolean })
  | { status: 'conflict'; existing: HistoryItem; newFileHash: string; sourcePath: string; sourceName: string };
export interface TilePackageResult { tileMapUrl: string; title: string; folderPath: string }

interface Methods {
  pickAndOpenCadFile: [Record<string, never>, ImportResult | null];
  openCadPath: [{ path: string; conflictAction?: 'updateExisting' | 'saveAsNew' }, ImportResult];
  listHistory: [{ keyword?: string; limit?: number }, { items: HistoryItem[]; totalFcadBytes: number }];
  openHistoryItem: [{ id: string }, OpenItem];
  updateHistoryMeta: [{ id: string } & Meta, HistoryItem];
  saveHistoryThumbnail: [{ id: string; base64Webp: string }, { thumbUrl: string }];
  saveHistoryViewState: [{ id: string } & ViewState, Record<string, never>];
  deleteHistoryItem: [{ id: string }, Record<string, never>];
  exportWebPackage: [{ id: string; mode: 'folder' | 'singleHtml' | 'tiles' }, { outputPath: string; tileCount?: number } | null];
  generateBenchmarkSample: [{ lineCount?: number }, ImportResult];
  generateTiles: [{ id: string; maxZoom?: number }, { tileMapUrl: string; tileCount: number }];
  pickTilePackage: [Record<string, never>, TilePackageResult | null];
  openTilePackagePath: [{ path: string }, TilePackageResult];
}

let sequence = 0;
const pending = new Map<string, { resolve: (value: never) => void; reject: (error: Error) => void }>();
let onOpen: ((path: string) => void) | undefined;
let onOpenTiles: ((path: string) => void) | undefined;
const queuedPaths: string[] = [];
const queuedTilePaths: string[] = [];

bridge?.addEventListener('message', event => {
  const message = event.data;
  if (message?.event === 'openFileRequested' && typeof message.payload?.path === 'string') {
    if (onOpen) onOpen(message.payload.path); else queuedPaths.push(message.payload.path);
    return;
  }
  if (message?.event === 'openTilePackageRequested' && typeof message.payload?.path === 'string') {
    if (onOpenTiles) onOpenTiles(message.payload.path); else queuedTilePaths.push(message.payload.path);
    return;
  }
  const request = pending.get(message?.id);
  if (!request) return;
  pending.delete(message.id);
  if (message.ok) request.resolve(message.result as never);
  else request.reject(new Error(message.error ?? '桌面端操作失败。'));
});

export function onOpenPath(callback: (path: string) => void): void {
  onOpen = callback;
  for (const path of queuedPaths.splice(0)) callback(path);
}

export function onOpenTilePath(callback: (path: string) => void): void {
  onOpenTiles = callback;
  for (const path of queuedTilePaths.splice(0)) callback(path);
}

export function rpc<K extends keyof Methods>(method: K, params: Methods[K][0]): Promise<Methods[K][1]> {
  const host = bridge;
  if (!host) return Promise.reject(new Error('该操作需要在桌面客户端中运行。'));
  const id = `req-${++sequence}`;
  return new Promise((resolve, reject) => {
    pending.set(id, { resolve, reject });
    try { host.postMessage({ id, method, params }); }
    catch (error) { pending.delete(id); reject(error); }
  });
}

export function forwardDroppedFiles(files: FileList): boolean {
  if (!bridge?.postMessageWithAdditionalObjects) return false;
  const drawings = Array.from(files).filter(file => /\.(dwg|dxf)$/i.test(file.name) || /^tilemap\.json$/i.test(file.name));
  if (!drawings.length) return false;
  bridge.postMessageWithAdditionalObjects({ event: 'droppedCadFiles' }, drawings);
  return true;
}
