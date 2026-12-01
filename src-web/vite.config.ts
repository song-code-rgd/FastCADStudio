import { defineConfig } from 'vite';
import { viteSingleFile } from 'vite-plugin-singlefile';

export default defineConfig(({ mode }) => ({
  base: './',
  plugins: mode === 'standalone' ? [viteSingleFile()] : [],
  build: {
    outDir: mode === 'standalone' ? 'dist/standalone' : 'dist',
    emptyOutDir: true
  }
}));
