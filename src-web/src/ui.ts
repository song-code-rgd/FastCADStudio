import type { HistoryItem } from './host';

export function el<T extends HTMLElement = HTMLElement>(id: string): T {
  return document.getElementById(id) as T;
}

export function node<K extends keyof HTMLElementTagNameMap>(tag: K, className = '', text = ''): HTMLElementTagNameMap[K] {
  const element = document.createElement(tag);
  if (className) element.className = className;
  if (text) element.textContent = text;
  return element;
}

export function button(label: string, className: string, action: () => void): HTMLButtonElement {
  const control = node('button', 'button ' + className, label);
  control.type = 'button';
  control.addEventListener('click', action);
  return control;
}

const count = new Intl.NumberFormat('zh-CN');
export const number = (value: number): string => count.format(value);
export function byteSize(value: number): string {
  if (value >= 1024 ** 3) return (value / 1024 ** 3).toFixed(2) + ' GB';
  if (value >= 1024 ** 2) return (value / 1024 ** 2).toFixed(1) + ' MB';
  if (value >= 1024) return (value / 1024).toFixed(1) + ' KB';
  return value + ' B';
}

export function title(item: HistoryItem): string { return item.displayTitle || item.sourceName; }

export function dialog(id: string): Promise<string> {
  const control = el<HTMLDialogElement>(id);
  control.returnValue = 'cancel';
  control.showModal();
  return new Promise(resolve => control.addEventListener('close', () => resolve(control.returnValue), { once: true }));
}

export interface HistoryActions {
  open(item: HistoryItem): void;
  openTiles(item: HistoryItem): void;
  pin(item: HistoryItem): void;
  delete(item: HistoryItem): void;
  note(item: HistoryItem, value: string): void;
  flush(item: HistoryItem): void;
}

export function card(item: HistoryItem, actions: HistoryActions): HTMLElement {
  const wrapper = node('article', 'drawing-card');
  wrapper.dataset.id = item.id;

  const cover = button('', 'card-cover', () => actions.open(item));
  cover.setAttribute('aria-label', '打开图纸 ' + title(item));
  const kind = node('span', 'file-type', item.sourcePath ? item.sourceName.split('.').at(-1)?.toUpperCase() : 'FCAD');
  if (item.thumbUrl) {
    const thumbnail = node('img');
    thumbnail.src = item.thumbUrl + '?v=' + item.updatedAt;
    thumbnail.alt = '';
    thumbnail.loading = 'lazy';
    thumbnail.addEventListener('error', () => thumbnail.remove(), { once: true });
    cover.append(thumbnail);
  }
  cover.append(kind);
  if (item.tileMapUrl) cover.append(node('span', 'tile-badge', '已切片'));

  const content = node('div', 'card-content');
  const heading = node('h3', '', title(item));
  heading.title = title(item);
  const source = node('p', 'card-info', `${item.sourceName} · ${byteSize(item.fcadSize)}${item.tileMapUrl ? ' · 已生成瓦片' : ''}`);
  source.title = item.sourcePath ?? item.sourceName;

  const tags = node('p', 'tags', item.tags);
  tags.hidden = !item.tags;
  const note = node('textarea', 'card-note');
  note.rows = 2;
  note.placeholder = '添加备注（失焦或 Ctrl+Enter 自动保存）…';
  note.value = item.remark;
  note.setAttribute('aria-label', title(item) + ' 的备注');
  note.addEventListener('input', () => actions.note(item, note.value));
  note.addEventListener('blur', () => actions.flush(item));
  note.addEventListener('keydown', event => {
    if (event.ctrlKey && event.key === 'Enter') { event.preventDefault(); note.blur(); }
  });

  const tools = node('div', 'card-actions');
  const open = button('打开', 'secondary', () => actions.open(item));
  const openTiles = button('瓦片', 'quiet', () => actions.openTiles(item));
  openTiles.title = '以金字塔瓦片模式打开';
  const pin = button(item.isPinned ? '取消置顶' : '置顶', 'quiet', () => actions.pin(item));
  pin.setAttribute('aria-pressed', String(item.isPinned));
  const remove = button('删除', 'quiet delete', () => actions.delete(item));
  tools.append(open, openTiles, pin, remove);
  content.append(heading, source, tags, note, tools);
  wrapper.append(cover, content);
  return wrapper;
}
