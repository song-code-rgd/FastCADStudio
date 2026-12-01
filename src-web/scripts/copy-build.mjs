import { cp, mkdir, rm } from 'node:fs/promises';

const from = new URL('../dist/', import.meta.url);
const desktop = new URL('../../src-desktop/FastCADStudio/', import.meta.url);
const web = new URL('web/', desktop);
const templates = new URL('Templates/', desktop);

await rm(web, { recursive: true, force: true });
await mkdir(web, { recursive: true });
await mkdir(templates, { recursive: true });
await cp(new URL('index.html', from), new URL('index.html', web));
await cp(new URL('assets/', from), new URL('assets/', web), { recursive: true });
await cp(new URL('standalone/index.html', from), new URL('viewer-standalone.html', templates));
