import { loadFcad, cssColor, type FcadModel } from './fcadLoader';
import {
  desktop,
  forwardDroppedFiles,
  onOpenPath,
  onOpenTilePath,
  rpc,
  type HistoryItem,
  type ImportResult,
  type Meta,
  type OpenItem
} from './host';
import { TileEngine, type TileMapManifest } from './TileEngine';
import { WebGL2Engine } from './WebGL2Engine';
import { button, byteSize, card, dialog, el, node, number, title } from './ui';
import type { ViewState } from './Camera';

interface MetadataEdit { values: Meta; timer: number; sending: Promise<void> }
const coords = new Intl.NumberFormat('zh-CN', { useGrouping: false, maximumFractionDigits: 8 });
const coord = (value: number): string => Math.abs(value) >= 1e16 ? value.toPrecision(16) : coords.format(value);

export class App {
  private engine?: WebGL2Engine;
  private tileEngine?: TileEngine;
  private current?: HistoryItem;
  private model?: FcadModel;
  private pendingModelUrl?: string;
  private tileMode = false;
  private staticTileOnly = false;
  private tileLayerMode: 'static' | 'dynamic' = 'dynamic';

  private queue = Promise.resolve();
  private viewSave = Promise.resolve();
  private thumbSave = Promise.resolve();
  private readonly edits = new Map<string, MetadataEdit>();
  private historyRequest = 0;
  private drawerRequest = 0;
  private searchTimer = 0;
  private toastTimer = 0;
  private lastView = '';
  private busy = false;

  start(): void {
    this.bindViewer();
    for (const id of ['open-file', 'open-top']) el(id).addEventListener('click', this.pick);
    el('open-tiles').addEventListener('click', this.pickTiles);
    el('benchmark').addEventListener('click', () => this.run('正在生成 20 万线基准图纸…', async () => {
      await this.saveCurrent();
      await this.handleImport(await rpc('generateBenchmarkSample', {}));
    }));
    el('search').addEventListener('input', () => {
      clearTimeout(this.searchTimer);
      this.searchTimer = window.setTimeout(() => { void this.refreshHistory(); }, 80);
    });
    el('drawer-search').addEventListener('input', () => { void this.refreshDrawer(); });

    window.addEventListener('keydown', event => {
      if (desktop && event.ctrlKey && event.key.toLowerCase() === 'o') {
        event.preventDefault();
        if (!document.querySelector('dialog[open]')) this.pick();
      }
      if (!el('viewer').hidden && event.key.toLowerCase() === 'f' && !event.ctrlKey && !event.altKey && !event.metaKey
        && !(event.target instanceof HTMLInputElement || event.target instanceof HTMLTextAreaElement || document.querySelector('dialog[open]'))) {
        event.preventDefault();
        this.fitActive();
      }
    });

    if (desktop) {
      onOpenPath(path => this.run('正在编译并打开图纸…', async () => {
        await this.saveCurrent();
        await this.handleImport(await rpc('openCadPath', { path }));
      }));
      onOpenTilePath(path => this.run('正在加载金字塔瓦片包…', async () => {
        await this.saveCurrent();
        const pkg = await rpc('openTilePackagePath', { path });
        await this.openExternalTilePackage(pkg.tileMapUrl, pkg.title, pkg.folderPath);
      }));
      void this.refreshHistory();
    } else {
      document.querySelectorAll<HTMLElement>('[data-desktop]').forEach(item => { item.hidden = true; });
      this.showViewer();
      if (window.__FCAD_VIEW_MODE__ === 'tiles') {
        el('choose-tile-folder').hidden = false;
        this.openStandaloneTiles();
      } else {
        el('choose-model').hidden = false;
        this.openStandalone();
      }
    }

    window.addEventListener('dragover', event => {
      if (!event.dataTransfer?.types.includes('Files')) return;
      event.preventDefault();
      el('drop-zone').classList.add('over');
    });
    window.addEventListener('dragleave', event => {
      if (!event.relatedTarget) el('drop-zone').classList.remove('over');
    });
    window.addEventListener('drop', event => {
      event.preventDefault();
      el('drop-zone').classList.remove('over');
      const files = event.dataTransfer?.files;
      if (!files?.length) return;
      if (!desktop) {
        if (window.__FCAD_VIEW_MODE__ === 'tiles') this.openStandaloneTiles(files);
        else this.openStandalone(files[0]);
      } else {
        try {
          if (!forwardDroppedFiles(files)) this.notify('请拖入 DWG、DXF 图纸或 tilemap.json 瓦片清单文件。', true);
        } catch (error) { this.report(error); }
      }
    });
  }

  private bindViewer(): void {
    el('fit').addEventListener('click', () => this.fitActive());

    this.toggle('tile-mode', active => {
      void this.run(active ? '正在切换到瓦片模式…' : '正在切换到矢量模式…', async () => {
        await this.switchTileMode(active);
      });
    });

    this.toggle('tile-grid', active => {
      this.tileEngine?.setShowGrid(active);
    });

    el('build-tiles').addEventListener('click', () => this.run('正在生成金字塔 PNG 瓦片（首次切片请稍候）…', async () => {
      if (!this.current) return;
      const item = this.current;
      const result = await rpc('generateTiles', { id: item.id });
      item.tileMapUrl = result.tileMapUrl;
      this.updateBuildTilesButton();
      const cam = this.activeCamera();
      await this.switchTileMode(true, cam);
      this.notify(`已生成 ${number(result.tileCount)} 张金字塔瓦片，当前已切换至静态瓦片高速浏览。`);
    }));

    this.toggle('measure', active => {
      this.engine?.setMeasure(active);
      this.tileEngine?.setMeasure(active);
      el('view-hint').textContent = active ? '请点击图纸确定测量起点' : '左键拖拽平移 · 滚轮缩放';
      el('readout').textContent = '';
    });
    this.toggle('snap', active => {
      this.engine?.setSnap(active);
      this.tileEngine?.setSnap(active);
    });
    this.toggle('debug', active => {
      el('hud').hidden = !active;
      this.engine?.setDebug(active);
      this.tileEngine?.setDebug(active);
    });

    el('back').addEventListener('click', () => this.run('正在返回历史库…', async () => {
      await this.saveCurrent();
      this.current = undefined;
      this.model = undefined;
      this.pendingModelUrl = undefined;
      this.staticTileOnly = false;
      this.tileMode = false;
      this.engine?.clear();
      this.tileEngine?.clear();
      this.syncCanvasVisibility();
      el('viewer').hidden = true;
      el('library').hidden = false;
      await this.refreshHistory();
      el('open-file').focus();
    }));

    el('history-toggle').addEventListener('click', () => {
      const open = el('history-drawer').hidden;
      this.showDrawer('history', open);
      if (open) void this.refreshDrawer();
    });
    el('history-close').addEventListener('click', () => this.showDrawer('history', false, true));
    el('layer-toggle').addEventListener('click', () => this.showDrawer('layer', el('layer-drawer').hidden));
    el('layers-close').addEventListener('click', () => this.showDrawer('layer', false, true));

    el('choose-model').addEventListener('click', () => el<HTMLInputElement>('standalone-file').click());
    el<HTMLInputElement>('standalone-file').addEventListener('change', event => {
      const input = event.currentTarget as HTMLInputElement;
      const file = input.files?.[0];
      input.value = '';
      if (file) this.openStandalone(file);
    });

    el('choose-tile-folder').addEventListener('click', () => el<HTMLInputElement>('standalone-tile-folder').click());
    el<HTMLInputElement>('standalone-tile-folder').addEventListener('change', event => {
      const input = event.currentTarget as HTMLInputElement;
      const files = input.files;
      if (files?.length) this.openStandaloneTiles(files);
      input.value = '';
    });

    el('export').addEventListener('click', () => this.run('正在导出网页轻量化包…', async () => {
      if (!this.current) return;
      await this.flushEdit(this.current.id);
      const mode = await dialog('export-dialog');
      if (mode !== 'folder' && mode !== 'singleHtml' && mode !== 'tiles') return;
      const result = await rpc('exportWebPackage', { id: this.current.id, mode });
      if (result) {
        this.notify(mode === 'tiles' && result.tileCount !== undefined
          ? `已导出金字塔瓦片网页包（共 ${number(result.tileCount)} 张瓦片）到：${result.outputPath}`
          : `已导出到：${result.outputPath}`);
      }
    }));

    this.bindMetaField('meta-title', 'displayTitle');
    this.bindMetaField('meta-tags', 'tags');
    this.bindMetaField('meta-remark', 'remark');
  }

  private getEngine(): WebGL2Engine {
    if (this.engine) return this.engine;
    const engine = new WebGL2Engine(el('drawing'), el('overlay'));
    engine.onSettled = () => { void this.saveView(); };
    engine.onReadout = this.handleReadout;
    engine.onHud = (fps, calls) => {
      if (this.tileMode) return;
      const model = this.model;
      if (!model) return;
      el('hud').textContent =
`渲染模式        WebGL2 矢量实例化
编译耗时        ${model.stats.parseMs.toFixed(1)} ms
图元数量        ${number(model.stats.entityCount)}
线段数量        ${number(model.lineCount)}
三角顶点        ${number(model.triVertexCount)}
Draw Calls      ${calls}
实时帧率        ${fps.toFixed(1)} FPS${this.heapLine()}`;
    };
    this.syncToolToggles(engine);
    return this.engine = engine;
  }

  private getTileEngine(): TileEngine {
    if (this.tileEngine) return this.tileEngine;
    const tileEngine = new TileEngine(el<HTMLCanvasElement>('tile-canvas'));
    tileEngine.onSettled = () => { void this.saveView(); };
    tileEngine.onReadout = this.handleReadout;
    tileEngine.onHud = info => {
      if (!this.tileMode) return;
      el('hud').textContent =
`渲染模式        ${info.sourceLabel}
当前瓦片层级    Z${info.zoomLevel}
可视瓦片数      ${number(info.visibleTiles)}
缓存瓦片数      ${number(info.cachedTiles)}
实时帧率        ${info.fps.toFixed(1)} FPS${this.heapLine()}`;
    };
    this.syncToolToggles(tileEngine);
    tileEngine.setShowGrid(el('tile-grid').getAttribute('aria-pressed') === 'true');
    return this.tileEngine = tileEngine;
  }

  private syncToolToggles(target: { setMeasure(v: boolean): void; setSnap(v: boolean): void; setDebug(v: boolean): void }): void {
    target.setMeasure(el('measure').getAttribute('aria-pressed') === 'true');
    target.setSnap(el('snap').getAttribute('aria-pressed') === 'true');
    target.setDebug(el('debug').getAttribute('aria-pressed') === 'true');
  }

  private handleReadout = (x: number, y: number, distance: number | null, snapped: boolean, points: number): void => {
    const measure = el('measure').getAttribute('aria-pressed') === 'true';
    el('view-hint').textContent = measure
      ? (points === 2 ? '点击可开始新一轮测距' : points === 1 ? '请点击确定测量终点' : '请点击确定测量起点')
      : '左键拖拽平移 · 滚轮缩放';
    el('readout').textContent = `${snapped ? '端点 · ' : ''}X ${coord(x)}  Y ${coord(y)}${distance === null ? '' : '  ·  距离 ' + coord(distance)}`;
  };

  private toggle(id: string, change: (enabled: boolean) => void): void {
    const control = el(id);
    control.addEventListener('click', () => {
      const enabled = control.getAttribute('aria-pressed') !== 'true';
      control.setAttribute('aria-pressed', String(enabled));
      change(enabled);
    });
  }

  private showDrawer(name: 'history' | 'layer', open: boolean, focus = false): void {
    el(name + '-drawer').hidden = !open;
    const toggle = el(name + '-toggle');
    toggle.setAttribute('aria-expanded', String(open));
    if (focus) toggle.focus();
  }

  private showViewer(): void {
    el('library').hidden = true;
    el('viewer').hidden = false;
  }

  private syncCanvasVisibility(): void {
    el('drawing').hidden = this.tileMode;
    el('overlay').hidden = this.tileMode;
    el('tile-canvas').hidden = !this.tileMode;
    el('tile-mode').setAttribute('aria-pressed', String(this.tileMode));
    el('tile-grid').hidden = !this.tileMode;
    el('tile-mode').hidden = false;
    (el<HTMLButtonElement>('tile-mode')).disabled = this.staticTileOnly;
    this.updateBuildTilesButton();
  }

  private updateBuildTilesButton(): void {
    const btn = el<HTMLButtonElement>('build-tiles');
    if (!desktop || !this.current || this.staticTileOnly) {
      btn.hidden = true;
      return;
    }
    btn.hidden = false;
    btn.textContent = this.current.tileMapUrl ? '重新生成静态瓦片' : '生成静态瓦片';
  }

  private fitActive(): void {
    if (this.tileMode) this.tileEngine?.fitToScreen();
    else this.engine?.fitToScreen();
  }

  private activeCamera(): { x: number; y: number; zoom: number } | undefined {
    if (this.tileMode) return this.tileEngine?.getCamera();
    return this.engine?.getCamera();
  }

  private hasCustomizedLayers(): boolean {
    if (!this.model || !this.engine) return false;
    for (const layer of this.model.layers) {
      if (this.engine.isLayerVisible(layer.id) !== layer.visible) return true;
    }
    return false;
  }

  private async switchTileMode(enabled: boolean, preserveCamera?: { x: number; y: number; zoom: number }): Promise<void> {
    if (this.staticTileOnly && !enabled) {
      el('tile-mode').setAttribute('aria-pressed', 'true');
      this.notify('当前打开的是纯静态瓦片包，不包含矢量源数据。', true);
      return;
    }
    if (this.tileMode === enabled && !preserveCamera) {
      this.syncCanvasVisibility();
      return;
    }

    const cam = preserveCamera ?? this.activeCamera();
    this.tileMode = enabled;
    this.syncCanvasVisibility();

    if (enabled) {
      const tileEngine = this.getTileEngine();
      const titleText = this.current ? title(this.current) : el('drawing-title').textContent || 'CAD 瓦片视图';
      const camState = cam && cam.zoom > 0
        ? { camX: cam.x, camY: cam.y, camZoom: cam.zoom, hiddenLayers: this.engine?.viewState().hiddenLayers ?? [] }
        : undefined;

      if (this.current?.tileMapUrl && !this.hasCustomizedLayers()) {
        this.tileLayerMode = 'static';
        if (this.pendingModelUrl) {
          this.engine?.clear();
          this.model = undefined;
        }
        await tileEngine.setTileMapUrl(this.current.tileMapUrl, camState);
      } else {
        await this.ensureModelLoaded();
        if (!this.model) return;
        this.tileLayerMode = 'dynamic';
        tileEngine.setDynamicModel(this.model, this.getEngine().getVisibleArray(), titleText, camState);
      }
      if (cam && cam.zoom > 0) tileEngine.setCamera(cam.x, cam.y, cam.zoom);
      tileEngine.setDebug(el('debug').getAttribute('aria-pressed') === 'true');
      return;
    }

    this.tileEngine?.clear();
    await this.ensureModelLoaded();
    if (this.model && cam && cam.zoom > 0) {
      this.getEngine().setCamera(cam.x, cam.y, cam.zoom);
    }
    this.engine?.setDebug(el('debug').getAttribute('aria-pressed') === 'true');
  }

  private heapLine(): string {
    const used = (performance as Performance & { memory?: { usedJSHeapSize: number } }).memory?.usedJSHeapSize;
    return used ? `\nJS 堆内存       ${(used / 1048576).toFixed(1)} MB` : '';
  }

  private async ensureModelLoaded(): Promise<void> {
    if (this.model || !this.pendingModelUrl) return;
    const model = await loadFcad(this.pendingModelUrl);
    this.setupVectorModel(model, this.current, this.current?.sourceName ?? 'CAD 图纸');
  }

  private openStandalone(file?: File): void {
    this.run('正在加载图纸…', async () => {
      try {
        const model = await loadFcad(file);
        this.staticTileOnly = false;
        this.tileMode = false;
        this.setupVectorModel(model, undefined, file?.name ?? 'CAD 图纸');
        this.syncCanvasVisibility();
      } catch (error) {
        if (this.model) throw error;
        el('viewer-message').hidden = false;
        el('viewer-message').textContent = !file && location.protocol === 'file:' && !window.__FCAD_EMBEDDED_BASE64__
          ? '受浏览器本地文件安全策略限制，请点击右上角「选择 FCAD 文件」并选择当前目录中的 model.fcad。'
          : error instanceof Error ? error.message : String(error);
      }
    });
  }

  private openStandaloneTiles(files?: FileList): void {
    this.run('正在加载金字塔瓦片…', async () => {
      try {
        this.staticTileOnly = true;
        this.tileMode = true;
        this.tileLayerMode = 'static';
        this.syncCanvasVisibility();
        const tileEngine = this.getTileEngine();
        const manifest = files
          ? await tileEngine.setTileFolderFiles(files)
          : await tileEngine.setTileMapUrl('./tilemap.json');
        this.applyStaticTileManifest(manifest);
      } catch (error) {
        el('viewer-message').hidden = false;
        el('viewer-message').textContent = !files && location.protocol === 'file:'
          ? '受浏览器本地 file:// 协议限制，请点击右上角「选择瓦片文件夹」并选中当前导出目录（包含 tilemap.json 和 tiles 文件夹）。'
          : error instanceof Error ? error.message : String(error);
      }
    });
  }

  private async openExternalTilePackage(tileMapUrl: string, pkgTitle: string, folderPath: string): Promise<void> {
    this.showViewer();
    this.current = undefined;
    this.model = undefined;
    this.pendingModelUrl = undefined;
    this.staticTileOnly = true;
    this.tileMode = true;
    this.tileLayerMode = 'static';
    this.lastView = '';
    this.engine?.clear();
    this.syncCanvasVisibility();
    el('export').hidden = true;
    el('meta-fields').hidden = true;
    const tileEngine = this.getTileEngine();
    const manifest = await tileEngine.setTileMapUrl(tileMapUrl);
    this.applyStaticTileManifest(manifest, pkgTitle, folderPath);
  }

  private applyStaticTileManifest(manifest: TileMapManifest, fallbackTitle?: string, sourceHint?: string): void {
    el('viewer-message').hidden = true;
    el('readout').textContent = '';
    const display = manifest.title || fallbackTitle || '金字塔瓦片图';
    el('drawing-title').textContent = display;
    el('drawing-title').title = sourceHint ?? display;
    el('layer-count').textContent = '静态瓦片';
    el('layers').replaceChildren(node('p', 'empty', '静态瓦片模式直接加载预渲染切片（共 ' + number(manifest.tileCount) + ' 张），不支持动态开关单图层。'));
  }

  private pick = (): void => this.run('正在打开图纸…', async () => {
    await this.saveCurrent();
    const result = await rpc('pickAndOpenCadFile', {});
    if (result) await this.handleImport(result);
  });

  private pickTiles = (): void => this.run('正在打开瓦片包…', async () => {
    await this.saveCurrent();
    const pkg = await rpc('pickTilePackage', {});
    if (pkg) await this.openExternalTilePackage(pkg.tileMapUrl, pkg.title, pkg.folderPath);
  });

  private async handleImport(result: ImportResult): Promise<void> {
    while (result.status === 'conflict') {
      el('conflict-copy').textContent = `磁盘上的「${result.sourceName}」内容已变更。请选择更新现有历史记录「${title(result.existing)}」（保留原备注），还是另存为一条新记录。`;
      const choice = await dialog('conflict');
      if (choice !== 'updateExisting' && choice !== 'saveAsNew') return;
      await this.flushEdit(result.existing.id);
      result = await rpc('openCadPath', { path: result.sourcePath, conflictAction: choice });
    }
    await this.loadHistoryItem(result, false);
  }

  private open = (item: HistoryItem, preferTileMode = false): void => this.run('正在打开图纸…', async () => {
    if (this.current?.id === item.id && this.tileMode === preferTileMode) return;
    await this.saveCurrent();
    await this.loadHistoryItem(await rpc('openHistoryItem', { id: item.id }), preferTileMode);
  });

  private async loadHistoryItem(opened: OpenItem, preferTileMode: boolean): Promise<void> {
    this.staticTileOnly = false;
    el('export').hidden = false;
    el('meta-fields').hidden = false;
    this.pendingModelUrl = opened.modelUrl;

    if (preferTileMode && opened.item.tileMapUrl) {
      this.showViewer();
      this.current = opened.item;
      this.model = undefined;
      this.lastView = '';
      this.tileMode = true;
      this.tileLayerMode = 'static';
      this.fillMeta(opened.item);
      this.syncCanvasVisibility();
      el('viewer-message').hidden = true;
      el('readout').textContent = '';
      el('drawing-title').textContent = title(opened.item);
      el('drawing-title').title = opened.item.sourcePath ?? opened.item.sourceName;
      const state: ViewState | undefined = opened.item.lastCamX != null && opened.item.lastCamY != null && opened.item.lastCamZoom != null
        ? { camX: opened.item.lastCamX, camY: opened.item.lastCamY, camZoom: opened.item.lastCamZoom, hiddenLayers: opened.item.hiddenLayers }
        : undefined;
      const manifest = await this.getTileEngine().setTileMapUrl(opened.item.tileMapUrl, state);
      el('layer-count').textContent = `${number(opened.item.layerCount)}（切片）`;
      el('layers').replaceChildren(node('p', 'empty', `当前正在高速浏览预生成的静态金字塔瓦片（共 ${number(manifest.tileCount)} 张）。如需开关单个图层，可点击顶部「瓦片模式」切换回矢量模式。`));
    } else {
      const model = await loadFcad(opened.modelUrl);
      this.setupVectorModel(model, opened.item, opened.item.sourceName);
      if (preferTileMode) {
        await this.switchTileMode(true);
      } else {
        this.tileMode = false;
        this.syncCanvasVisibility();
      }
    }

    if (!el('history-drawer').hidden) await this.refreshDrawer();
  }

  private setupVectorModel(model: FcadModel, item: HistoryItem | undefined, name: string): void {
    const engine = this.getEngine();
    this.showViewer();
    this.model = model;
    this.current = item;
    this.lastView = '';
    el('viewer-message').hidden = true;
    el('readout').textContent = '';
    el('drawing-title').textContent = item ? title(item) : name;
    el('drawing-title').title = item?.sourcePath ?? name;
    const state = item?.lastCamX != null && item.lastCamY != null && item.lastCamZoom != null ? {
      camX: item.lastCamX, camY: item.lastCamY, camZoom: item.lastCamZoom, hiddenLayers: item.hiddenLayers
    } : undefined;
    engine.setModel(model, state, item && !item.thumbUrl ? () => this.capture(item, engine) : undefined);
    if (item) this.fillMeta(item);

    el('layer-count').textContent = number(model.layers.length);
    const fragment = document.createDocumentFragment();
    for (const layer of model.layers) {
      const row = node('label', 'layer-row');
      const check = node('input');
      check.type = 'checkbox';
      check.checked = engine.isLayerVisible(layer.id);
      check.addEventListener('change', () => {
        engine.setLayerVisible(layer.id, check.checked);
        if (this.tileMode) {
          if (this.tileLayerMode === 'static' && this.model) {
            this.tileLayerMode = 'dynamic';
            const cam = this.tileEngine?.getCamera();
            const camState = cam && cam.zoom > 0
              ? { camX: cam.x, camY: cam.y, camZoom: cam.zoom, hiddenLayers: engine.viewState().hiddenLayers }
              : undefined;
            this.getTileEngine().setDynamicModel(this.model, engine.getVisibleArray(), title(this.current!), camState);
          } else {
            this.tileEngine?.setLayerVisible(layer.id, check.checked);
          }
        }
      });
      const swatch = node('span', 'swatch');
      swatch.style.background = cssColor(layer.color);
      row.append(check, swatch, node('span', 'layer-name', layer.name));
      fragment.append(row);
    }
    el('layers').replaceChildren(fragment);
  }

  private capture(item: HistoryItem, engine: WebGL2Engine): void {
    const base64Webp = engine.captureThumbnail();
    if (!base64Webp) return;
    this.thumbSave = rpc('saveHistoryThumbnail', { id: item.id, base64Webp }).then(({ thumbUrl }) => {
      if (this.current?.id === item.id) this.current.thumbUrl = thumbUrl;
    }).catch(error => this.report(error));
  }

  private saveView(): Promise<void> {
    if (!this.current) return this.viewSave;
    const cam = this.activeCamera();
    if (!cam || cam.zoom <= 0) return this.viewSave;
    const id = this.current.id;
    const hiddenLayers = this.model && this.engine ? this.engine.viewState().hiddenLayers : this.current.hiddenLayers;
    const state = { camX: cam.x, camY: cam.y, camZoom: cam.zoom, hiddenLayers };
    const key = JSON.stringify({ id, ...state });
    if (this.lastView === key) return this.viewSave;
    this.lastView = key;
    this.viewSave = this.viewSave.then(async () => {
      try { await rpc('saveHistoryViewState', { id, ...state }); }
      catch (error) {
        if (this.lastView === key) this.lastView = '';
        this.report(error);
      }
    });
    return this.viewSave;
  }

  private async saveCurrent(): Promise<void> {
    if (this.current) await this.flushEdit(this.current.id);
    await this.saveView();
    await this.thumbSave;
  }

  private fillMeta(item: HistoryItem): void {
    el<HTMLInputElement>('meta-title').value = item.displayTitle;
    el<HTMLInputElement>('meta-tags').value = item.tags;
    el<HTMLTextAreaElement>('meta-remark').value = item.remark;
    el('meta-status').textContent = '';
  }

  private bindMetaField(id: string, key: 'displayTitle' | 'tags' | 'remark'): void {
    const input = el<HTMLInputElement | HTMLTextAreaElement>(id);
    input.addEventListener('input', () => {
      if (this.current) this.edit(this.current.id, { [key]: input.value });
    });
    input.addEventListener('blur', () => { if (this.current) void this.flushEdit(this.current.id); });
    input.addEventListener('keydown', raw => {
      const event = raw as KeyboardEvent;
      if (event.ctrlKey && event.key === 'Enter') { event.preventDefault(); input.blur(); }
    });
  }

  private edit(id: string, values: Meta): void {
    let edit = this.edits.get(id);
    if (!edit) {
      edit = { values: {}, timer: 0, sending: Promise.resolve() };
      this.edits.set(id, edit);
    }
    Object.assign(edit.values, values);
    if (this.current?.id === id) el('meta-status').textContent = '正在保存…';
    clearTimeout(edit.timer);
    edit.timer = window.setTimeout(() => { void this.flushEdit(id); }, 400);
  }

  private flushEdit(id: string): Promise<void> {
    const edit = this.edits.get(id);
    if (!edit) return Promise.resolve();
    clearTimeout(edit.timer);
    if (!Object.keys(edit.values).length) return edit.sending;
    const values = edit.values;
    edit.values = {};
    edit.sending = edit.sending.then(async () => {
      try {
        const updated = await rpc('updateHistoryMeta', { id, ...values });
        if (this.current?.id === id) {
          this.current = updated;
          el('drawing-title').textContent = title(updated);
          if (!Object.keys(edit.values).length) el('meta-status').textContent = '已自动保存';
        }
      } catch (error) {
        edit.values = { ...values, ...edit.values };
        if (this.current?.id === id) el('meta-status').textContent = '保存失败';
        this.report(error);
      }
    });
    return edit.sending;
  }

  private async refreshHistory(): Promise<void> {
    const sequence = ++this.historyRequest;
    const keyword = el<HTMLInputElement>('search').value;
    const grid = el('history-grid');
    try {
      const listing = await rpc('listHistory', { keyword });
      if (sequence !== this.historyRequest) return;
      el('storage').textContent = `共 ${number(listing.items.length)} 张图纸 · 已编译模型占用 ${byteSize(listing.totalFcadBytes)}`;
      const empty = el('history-empty');
      empty.hidden = listing.items.length !== 0;
      empty.textContent = keyword ? '没有匹配该关键字或备注的历史图纸。' : '导入过的 CAD 图纸与基准示例会保存在这里，随时秒开并修改备注。';
      const fragment = document.createDocumentFragment();
      for (const item of listing.items) {
        const draft = this.edits.get(item.id)?.values.remark;
        if (draft !== undefined) item.remark = draft;
        fragment.append(card(item, {
          open: row => this.open(row, false),
          openTiles: row => this.open(row, true),
          pin: row => this.run('', async () => {
            await this.flushEdit(row.id);
            await rpc('updateHistoryMeta', { id: row.id, isPinned: !row.isPinned });
            await this.refreshHistory();
          }),
          delete: row => this.remove(row),
          note: (row, remark) => this.edit(row.id, { remark }),
          flush: row => { void this.flushEdit(row.id); }
        }));
      }
      grid.replaceChildren(fragment);
    } catch (error) {
      if (sequence === this.historyRequest) {
        el('history-empty').textContent = '历史图纸库加载失败。';
        this.report(error);
      }
    } finally {
      if (sequence === this.historyRequest) grid.setAttribute('aria-busy', 'false');
    }
  }

  private async refreshDrawer(): Promise<void> {
    const sequence = ++this.drawerRequest;
    try {
      const { items } = await rpc('listHistory', { keyword: el<HTMLInputElement>('drawer-search').value });
      if (sequence !== this.drawerRequest) return;
      const fragment = document.createDocumentFragment();
      for (const item of items) {
        const action = button('', 'drawer-item', () => this.open(item, this.tileMode));
        if (item.id === this.current?.id) action.setAttribute('aria-current', 'true');
        action.append(node('strong', '', title(item)), node('span', '', item.sourceName));
        fragment.append(action);
      }
      if (!items.length) fragment.append(node('p', 'empty', '未找到匹配图纸。'));
      el('drawer-items').replaceChildren(fragment);
    } catch (error) { this.report(error); }
  }

  private remove(item: HistoryItem): void {
    this.run('', async () => {
      el('delete-copy').textContent = `确认删除“${title(item)}”及其已编译模型、缩略图、瓦片缓存和所有备注吗？`;
      if (await dialog('delete-dialog') !== 'delete') return;
      await this.flushEdit(item.id);
      await rpc('deleteHistoryItem', { id: item.id });
      this.edits.delete(item.id);
      await this.refreshHistory();
      this.notify('已从历史库中删除并清理本地缓存文件。');
    });
  }

  private run(label: string, operation: () => Promise<void>): void {
    this.queue = this.queue.then(async () => {
      this.busy = true;
      const controls = ['open-file', 'open-top', 'open-tiles', 'benchmark', 'export', 'build-tiles'];
      for (const id of controls) el<HTMLButtonElement>(id).disabled = true;
      if (label) this.notify(label, false, true);
      try { await operation(); }
      catch (error) { this.report(error); }
      finally {
        this.busy = false;
        for (const id of controls) el<HTMLButtonElement>(id).disabled = false;
        if (el('notice').dataset.progress === 'true') el('notice').hidden = true;
      }
    });
  }

  private report(error: unknown): void { this.notify(error instanceof Error ? error.message : String(error), true); }

  private notify(message: string, error = false, progress = false): void {
    clearTimeout(this.toastTimer);
    const notice = el('notice');
    notice.hidden = false;
    notice.dataset.progress = String(progress);
    notice.classList.toggle('error', error);
    notice.textContent = message;
    if (!progress) this.toastTimer = window.setTimeout(() => { if (!this.busy || notice.dataset.progress === 'false') notice.hidden = true; }, error ? 8000 : 4400);
  }
}
