import { defineConfig } from 'tsup'

export default defineConfig({
  entry: { main: 'src/main.ts', index: 'src/index.ts' },
  format: ['cjs'],
  platform: 'node',
  target: 'node22',
  dts: false,
  clean: true,
  sourcemap: true,
  splitting: false,
  noExternal: [/.*/],
  external: ['bufferutil', 'utf-8-validate'],
  outExtension: () => ({ js: '.cjs' }),
  banner: { js: '#!/usr/bin/env node' }
})
