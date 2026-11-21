import { fileURLToPath } from 'node:url'
import { defineConfig } from 'vitest/config'

const coreEntry = fileURLToPath(new URL('../oceditor-core/src/index.ts', import.meta.url))
const coreBrowserEntry = fileURLToPath(
  new URL('../oceditor-core/src/browser/index.ts', import.meta.url)
)

export default defineConfig({
  resolve: {
    alias: [
      { find: /^@oceditor\/core\/browser$/, replacement: coreBrowserEntry },
      { find: /^@oceditor\/core$/, replacement: coreEntry }
    ]
  },
  test: {
    environment: 'node',
    include: ['tests/**/*.test.ts'],
    testTimeout: 20000
  }
})
