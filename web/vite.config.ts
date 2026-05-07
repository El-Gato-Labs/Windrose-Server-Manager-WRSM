import { defineConfig } from 'vitest/config';

export default defineConfig({
  base: '/wrsm/',
  build: {
    outDir: 'dist',
    emptyOutDir: true
  },
  test: {
    environment: 'jsdom',
    include: ['src/**/*.test.ts']
  }
});
