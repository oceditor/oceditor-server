#!/usr/bin/env node
/**
 * 将 dist/main.cjs 打包为 Node SEA 单文件可执行程序。
 * 依赖：先执行 `pnpm --filter @oceditor/server build`。
 */
import { execFileSync } from 'node:child_process'
import { copyFileSync, existsSync, mkdirSync, writeFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = join(dirname(fileURLToPath(import.meta.url)), '..')
const dist = join(root, 'dist')
const bundle = join(dist, 'main.cjs')

function fail(message) {
  process.stderr.write(`${message}\n`)
  process.exit(1)
}

if (!existsSync(bundle)) fail('未找到 dist/main.cjs，请先运行：pnpm --filter @oceditor/server build')

const release = join(root, 'release')
mkdirSync(release, { recursive: true })
const blob = join(dist, 'sea-prep.blob')
const configPath = join(dist, 'sea-config.json')

writeFileSync(
  configPath,
  JSON.stringify(
    { main: bundle, output: blob, disableExperimentalSEAWarning: true, useSnapshot: false, useCodeCache: false },
    null,
    2
  )
)

execFileSync(process.execPath, ['--experimental-sea-config', configPath], { stdio: 'inherit' })

const exeName = process.platform === 'win32' ? 'oceditor-server.exe' : 'oceditor-server'
const out = join(release, exeName)
copyFileSync(process.execPath, out)

try {
  execFileSync(
    process.platform === 'win32' ? 'npx.cmd' : 'npx',
    [
      '--yes',
      'postject',
      out,
      'NODE_SEA_BLOB',
      blob,
      '--sentinel-fuse',
      'NODE_SEA_FUSE_fce680ab2cc467b6e072b8b5df1996b2'
    ],
    { stdio: 'inherit' }
  )
  process.stdout.write(`已生成：${out}\n`)
} catch {
  process.stderr.write(
    `SEA blob 已生成，但注入可执行文件失败。请手动执行：\n` +
      `npx postject "${out}" NODE_SEA_BLOB "${blob}" --sentinel-fuse NODE_SEA_FUSE_fce680ab2cc467b6e072b8b5df1996b2\n`
  )
}
