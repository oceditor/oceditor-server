import { createHash } from 'node:crypto'
import { mkdtempSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import WebSocket from 'ws'
import {
  CHUNK_SIZE,
  WS_PATH,
  WS_SUBPROTOCOL,
  createCharacter,
  decodeChunkFrame,
  encodeChunkFrame,
  type Character,
  type OpName,
  type ProjectMeta,
  type RpcError,
  type ServerHello,
  type StreamMeta
} from '@oceditor/core'
import { createServer, type CreatedServer } from '../src/app'
import type { ServerConfig } from '../src/config'

class RpcTestError extends Error {
  constructor(readonly error: RpcError) {
    super(error.message)
    this.name = 'RpcTestError'
  }
}

interface Pending {
  resolve(value: unknown): void
  reject(error: unknown): void
  onUploadReady?: () => void
  stream?: { meta: StreamMeta | null; chunks: Uint8Array[] }
}

class RpcTestClient {
  private socket: WebSocket | null = null
  private counter = 0
  private readonly pending = new Map<string, Pending>()
  private helloResolve: ((hello: ServerHello) => void) | null = null
  private helloReject: ((error: unknown) => void) | null = null

  constructor(
    private readonly url: string,
    private readonly token?: string
  ) {}

  async connect(): Promise<ServerHello> {
    const socket = new WebSocket(this.url, [WS_SUBPROTOCOL])
    this.socket = socket
    await new Promise<void>((resolve, reject) => {
      socket.once('open', () => resolve())
      socket.once('error', (error) => reject(error))
    })
    socket.on('message', (data, isBinary) => {
      if (isBinary) this.onBinary(new Uint8Array(data as Buffer))
      else this.onText(String(data))
    })
    socket.on('close', () => this.onClose())
    const hello = new Promise<ServerHello>((resolve, reject) => {
      this.helloResolve = resolve
      this.helloReject = reject
    })
    this.send({ v: 1, type: 'hello', ...(this.token ? { token: this.token } : {}) })
    return hello
  }

  call<T = unknown>(op: OpName, payload?: unknown): Promise<T> {
    const id = `req_${++this.counter}`
    return new Promise<T>((resolve, reject) => {
      this.pending.set(id, { resolve: resolve as (value: unknown) => void, reject })
      this.send({ v: 1, type: 'req', id, op, payload })
    })
  }

  download(op: OpName, payload?: unknown): Promise<{ meta: StreamMeta; bytes: Uint8Array }> {
    const id = `dl_${++this.counter}`
    return new Promise((resolve, reject) => {
      this.pending.set(id, {
        resolve: resolve as (value: unknown) => void,
        reject,
        stream: { meta: null, chunks: [] }
      })
      this.send({ v: 1, type: 'req', id, op, payload })
    }) as Promise<{ meta: StreamMeta; bytes: Uint8Array }>
  }

  upload<T = unknown>(op: OpName, payload: Record<string, unknown>, bytes: Uint8Array): Promise<T> {
    const id = `up_${++this.counter}`
    const sha256 = createHash('sha256').update(bytes).digest('hex')
    const ready = new Promise<void>((resolve, reject) => {
      this.pending.set(id, { resolve: () => undefined, reject, onUploadReady: resolve })
      this.send({
        v: 1,
        type: 'upload-begin',
        id,
        op: op as 'assets.upload' | 'import.upload',
        payload: { ...payload, size: bytes.byteLength }
      })
    })
    return (async () => {
      try {
        await ready
      } catch (error) {
        this.pending.delete(id)
        throw error
      }
      let seq = 0
      for (let offset = 0; offset < bytes.byteLength; offset += CHUNK_SIZE) {
        const end = Math.min(offset + CHUNK_SIZE, bytes.byteLength)
        this.sendBinary(encodeChunkFrame({ id, seq }, bytes.subarray(offset, end)))
        seq += 1
      }
      return await new Promise<T>((resolve, reject) => {
        this.pending.set(id, { resolve: resolve as (value: unknown) => void, reject })
        this.send({ v: 1, type: 'upload-end', id, size: bytes.byteLength, sha256 })
      })
    })()
  }

  beginUpload(
    op: 'assets.upload' | 'import.upload',
    payload: Record<string, unknown>
  ): { id: string; ready: Promise<void> } {
    const id = `up_${++this.counter}`
    const ready = new Promise<void>((resolve, reject) => {
      this.pending.set(id, { resolve: () => undefined, reject, onUploadReady: resolve })
      this.send({
        v: 1,
        type: 'upload-begin',
        id,
        op,
        payload: { ...payload, size: payload.size ?? 0 }
      })
    })
    return { id, ready }
  }

  sendChunk(id: string, seq: number, bytes: Uint8Array): void {
    this.sendBinary(encodeChunkFrame({ id, seq }, bytes))
  }

  endUpload(id: string, size: number, sha256 = ''): Promise<unknown> {
    return new Promise((resolve, reject) => {
      this.pending.set(id, { resolve, reject })
      this.send({ v: 1, type: 'upload-end', id, size, sha256 })
    })
  }

  abort(id: string): void {
    this.send({ v: 1, type: 'abort', id })
  }

  close(): void {
    this.socket?.close()
    this.socket = null
  }

  private send(frame: unknown): void {
    this.socket?.send(JSON.stringify(frame))
  }

  private sendBinary(bytes: Uint8Array): void {
    this.socket?.send(bytes)
  }

  private onText(text: string): void {
    const frame = JSON.parse(text) as Record<string, unknown> & { type: string; id?: string }
    if (frame.type === 'hello-ack') {
      this.helloResolve?.(frame.server as ServerHello)
      return
    }
    if (frame.type === 'pong') return
    const id = frame.id
    if (typeof id !== 'string') return
    const pending = this.pending.get(id)
    if (!pending) return

    if (frame.type === 'upload-ready') {
      pending.onUploadReady?.()
      return
    }
    if (frame.type === 'res') {
      this.pending.delete(id)
      if (frame.ok === true) pending.resolve(frame.payload)
      else pending.reject(new RpcTestError(frame.error as RpcError))
      return
    }
    if (frame.type === 'stream-begin') {
      if (pending.stream) pending.stream.meta = frame.meta as StreamMeta
      return
    }
    if (frame.type === 'stream-end') {
      this.pending.delete(id)
      if (pending.stream) {
        const total = pending.stream.chunks.reduce((sum, chunk) => sum + chunk.byteLength, 0)
        const merged = new Uint8Array(total)
        let offset = 0
        for (const chunk of pending.stream.chunks) {
          merged.set(chunk, offset)
          offset += chunk.byteLength
        }
        pending.resolve({ meta: pending.stream.meta, bytes: merged })
      } else {
        pending.resolve(null)
      }
    }
  }

  private onBinary(data: Uint8Array): void {
    const decoded = decodeChunkFrame(data)
    if (!decoded) return
    this.pending.get(decoded.header.id)?.stream?.chunks.push(decoded.payload)
  }

  private onClose(): void {
    const error = new RpcTestError({ code: 'network_error', message: '连接已断开' })
    this.helloReject?.(error)
    this.helloReject = null
    for (const pending of this.pending.values()) pending.reject(error)
    this.pending.clear()
  }
}

async function expectFailure(promise: Promise<unknown>): Promise<RpcError> {
  try {
    await promise
  } catch (error) {
    if (error instanceof RpcTestError) return error.error
    throw error
  }
  throw new Error('预期失败，但调用成功')
}

let dataDir = ''
let server: CreatedServer
let client: RpcTestClient

function config(overrides: Partial<ServerConfig> = {}): ServerConfig {
  return {
    host: '127.0.0.1',
    port: 0,
    dataDir,
    allowOrigins: [],
    backup: true,
    backupIntervalHours: 24,
    backupRetain: 7,
    logLevel: 'silent',
    ...overrides
  }
}

function port(): number {
  const address = server.app.server.address()
  if (!address || typeof address === 'string') throw new Error('服务器未监听')
  return address.port
}

function wsUrl(): string {
  return `ws://127.0.0.1:${port()}${WS_PATH}`
}

async function start(token?: string): Promise<void> {
  server = await createServer({ config: config(token ? { token } : {}) })
  await server.app.listen({ port: 0, host: '127.0.0.1' })
}

async function createProject(name: string): Promise<ProjectMeta> {
  return client.call<ProjectMeta>('projects.create', { name })
}

beforeEach(async () => {
  dataDir = mkdtempSync(join(tmpdir(), 'oceditor-server-'))
  await start()
  client = new RpcTestClient(wsUrl())
  await client.connect()
})

afterEach(async () => {
  client?.close()
  try {
    await server.app.close()
  } catch {
    // 用例内可能已关闭
  }
  try {
    await server.store.close()
  } catch {
    // 用例内可能已关闭
  }
  rmSync(dataDir, { recursive: true, force: true })
})

describe('oceditor-server (websocket rpc)', () => {
  it('hello 返回版本、格式与上限，且不暴露密钥', async () => {
    client.close()
    client = new RpcTestClient(wsUrl(), 'wrong')
    const hello = await client.connect()
    expect(hello).toMatchObject({
      status: 'ok',
      apiVersion: 1,
      formats: ['oce', 'json', 'md', 'html'],
      maxAssetBytes: 25 * 1024 * 1024,
      wsPath: WS_PATH
    })
    expect(JSON.stringify(hello)).not.toContain('token')
  })

  it('创建、读取、重命名与删除确认', async () => {
    const meta = await createProject('雾港纪事')
    const loaded = await client.call<{ id: string; name: string; revision: number }>(
      'projects.get',
      { id: meta.id }
    )
    expect(loaded).toMatchObject({ id: meta.id, name: '雾港纪事', revision: 1 })

    const renamed = await client.call<{ revision: number }>('projects.rename', {
      id: meta.id,
      name: '雾港纪事·改',
      baseRevision: 1
    })
    expect(renamed.revision).toBe(2)

    const stale = await expectFailure(
      client.call('projects.rename', { id: meta.id, name: '过期写入', baseRevision: 1 })
    )
    expect(stale.code).toBe('revision_conflict')
    expect(stale.details).toMatchObject({ currentRevision: 2 })

    const rejected = await expectFailure(
      client.call('projects.delete', { id: meta.id, confirm: '错误的名字' })
    )
    expect(rejected.code).toBe('confirm_required')

    await expect(client.call('projects.delete', { id: meta.id, confirm: '雾港纪事·改' })).resolves.toBeNull()
  })

  it('settings 持久化并校验乐观锁', async () => {
    const meta = await createProject('设置测试')
    const patched = await client.call<{ revision: number }>('settings.update', {
      id: meta.id,
      settings: { theme: 'dark' },
      baseRevision: 1
    })
    expect(patched.revision).toBe(2)

    const loaded = await client.call<{ settings: { theme: string } }>('projects.get', { id: meta.id })
    expect(loaded.settings.theme).toBe('dark')

    const stale = await expectFailure(
      client.call('settings.update', {
        id: meta.id,
        settings: { theme: 'light' },
        baseRevision: 1
      })
    )
    expect(stale.code).toBe('revision_conflict')

    const invalid = await expectFailure(
      client.call('settings.update', { id: meta.id, settings: { theme: 'neon' } })
    )
    expect(invalid.code).toBe('invalid_settings')
  })

  it('commit 校验实体并实现乐观锁', async () => {
    const meta = await createProject('提交测试')
    const character = createCharacter({ name: '林间' })

    const ok = await client.call<{ revision: number }>('commit.create', {
      id: meta.id,
      batch: { baseRevision: 1, puts: [{ kind: 'character', entity: character }], deletes: [] }
    })
    expect(ok.revision).toBe(2)

    const conflict = await expectFailure(
      client.call('commit.create', {
        id: meta.id,
        batch: { baseRevision: 1, puts: [], deletes: [] }
      })
    )
    expect(conflict.code).toBe('revision_conflict')

    const invalid = await expectFailure(
      client.call('commit.create', {
        id: meta.id,
        batch: {
          baseRevision: 2,
          puts: [{ kind: 'character', entity: { id: 'chr_bad', name: '' } }],
          deletes: []
        }
      })
    )
    expect(invalid.code).toBe('invalid_entity')

    const project = await client.call<{ entities: { characters: Character[] }; revision: number }>(
      'projects.get',
      { id: meta.id }
    )
    expect(project.revision).toBe(2)
    expect(project.entities.characters[0]?.name).toBe('林间')
  })

  it('推送历史列表返回摘要，详情包含变更明细', async () => {
    const meta = await createProject('历史测试')
    const character = createCharacter({ name: '初版' })
    await client.call('commit.create', {
      id: meta.id,
      batch: {
        baseRevision: 1,
        puts: [{ kind: 'character', entity: character }],
        deletes: [],
        commit: {
          source: 'manual-push',
          label: '新增角色',
          changes: [
            {
              kind: 'character',
              id: character.id,
              label: character.name,
              action: 'added',
              fields: [{ path: 'name', after: character.name }]
            }
          ]
        }
      }
    })

    await client.call('settings.update', {
      id: meta.id,
      settings: { theme: 'dark' },
      baseRevision: 2
    })

    const items = await client.call<Array<Record<string, unknown>>>('history.list', { id: meta.id })
    expect(items).toHaveLength(2)
    expect(items[0]).toMatchObject({ revision: 3, source: 'settings' })
    expect(items[0]).not.toHaveProperty('changes')
    expect(items[1]).toMatchObject({
      revision: 2,
      source: 'manual-push',
      label: '新增角色',
      summary: { added: 1, removed: 0, modified: 0 }
    })

    const limited = await client.call<unknown[]>('history.list', { id: meta.id, limit: 1 })
    expect(limited).toHaveLength(1)

    const invalidLimit = await expectFailure(client.call('history.list', { id: meta.id, limit: 0 }))
    expect(invalidLimit.code).toBe('invalid_request')

    const commitId = String(items[1]?.id)
    const record = await client.call<{
      changes: Array<{ kind: string; action: string; label: string; fields?: unknown[] }>
    }>('history.get', { id: meta.id, commitId })
    expect(record.changes).toHaveLength(1)
    expect(record.changes[0]).toMatchObject({ kind: 'character', action: 'added', label: '初版' })
    expect(record.changes[0]?.fields).toHaveLength(1)

    const missing = await expectFailure(
      client.call('history.get', { id: meta.id, commitId: 'cmt_missing_1' })
    )
    expect(missing.code).toBe('not_found')
  })

  it('资产上传去重与二进制往返', async () => {
    const meta = await createProject('资产测试')
    const bytes = new Uint8Array([137, 80, 78, 71, 13, 10, 26, 10])

    const first = await client.upload<{ id: string; sha256: string }>(
      'assets.upload',
      { projectId: meta.id, name: 'portrait.png', mime: 'image/png' },
      bytes
    )
    const second = await client.upload<{ id: string }>(
      'assets.upload',
      { projectId: meta.id, name: 'portrait.png', mime: 'image/png' },
      bytes
    )
    expect(second.id).toBe(first.id)

    const asset = await client.download('assets.download', {
      projectId: meta.id,
      assetId: first.id
    })
    expect(asset.meta.mime).toBe('image/png')
    expect(asset.meta.filename).toBe('portrait.png')
    expect(Buffer.from(asset.bytes)).toEqual(Buffer.from(bytes))

    const unsupported = await expectFailure(
      client.upload(
        'assets.upload',
        { projectId: meta.id, name: 'script.exe', mime: 'application/x-msdownload' },
        bytes
      )
    )
    expect(unsupported.code).toBe('unsupported_media_type')
  })

  it('资产上传校验 sha256、大小上限与中断回收', async () => {
    const meta = await createProject('资产校验')
    const bytes = new Uint8Array([1, 2, 3, 4])

    const bad = client.beginUpload('assets.upload', {
      projectId: meta.id,
      name: 'b.png',
      mime: 'image/png',
      size: bytes.byteLength
    })
    await bad.ready
    client.sendChunk(bad.id, 0, bytes)
    const badSha = await expectFailure(client.endUpload(bad.id, bytes.byteLength, 'deadbeef'))
    expect(badSha.code).toBe('invalid_upload')

    const tooLarge = client.beginUpload('assets.upload', {
      projectId: meta.id,
      name: 'huge.png',
      mime: 'image/png',
      size: 26 * 1024 * 1024
    })
    const rejected = await expectFailure(tooLarge.ready)
    expect(rejected.code).toBe('payload_too_large')

    const aborted = client.beginUpload('assets.upload', {
      projectId: meta.id,
      name: 'c.png',
      mime: 'image/png',
      size: bytes.byteLength
    })
    await aborted.ready
    client.sendChunk(aborted.id, 0, bytes)
    client.abort(aborted.id)
    const afterAbort = await expectFailure(client.endUpload(aborted.id, bytes.byteLength, ''))
    expect(afterAbort.code).toBe('invalid_upload')
  })

  it('快照创建、列出与回滚，回滚前自动备份', async () => {
    const meta = await createProject('快照测试')
    const character = createCharacter({ name: '旧名' })
    await client.call('commit.create', {
      id: meta.id,
      batch: { baseRevision: 1, puts: [{ kind: 'character', entity: character }], deletes: [] }
    })

    const snapshot = await client.call<{ id: string; entityCount: number }>('snapshots.create', {
      id: meta.id,
      label: '改名之前'
    })
    expect(snapshot.entityCount).toBe(1)

    await client.call('commit.create', {
      id: meta.id,
      batch: {
        baseRevision: 2,
        puts: [{ kind: 'character', entity: { ...character, name: '新名' } }],
        deletes: []
      }
    })

    await client.call('snapshots.restore', { id: meta.id, snapshotId: snapshot.id })

    const project = await client.call<{ entities: { characters: Character[] } }>('projects.get', {
      id: meta.id
    })
    expect(project.entities.characters[0]?.name).toBe('旧名')

    const snapshots = await client.call<Array<{ kind: string }>>('snapshots.list', { id: meta.id })
    expect(snapshots.some((item) => item.kind === 'pre-restore')).toBe(true)
  })

  it('四种导出格式与 .oce 回导', async () => {
    const meta = await createProject('导出测试')
    const character = createCharacter({ name: '白汐' })
    await client.call('commit.create', {
      id: meta.id,
      batch: { baseRevision: 1, puts: [{ kind: 'character', entity: character }], deletes: [] }
    })

    const formats = [
      ['json', 'application/json', '.json'],
      ['html', 'text/html', '.html'],
      ['md', 'application/zip', '-markdown.zip'],
      ['oce', 'application/zip', '.oce']
    ] as const

    let oceBytes: Uint8Array | null = null
    for (const [format, mime, suffix] of formats) {
      const exported = await client.download('export.download', { projectId: meta.id, format })
      expect(exported.meta.mime).toContain(mime)
      expect(exported.meta.filename.endsWith(suffix)).toBe(true)
      expect(exported.meta.size).toBe(exported.bytes.byteLength)
      expect(exported.bytes.byteLength).toBeGreaterThan(0)
      if (format === 'oce') oceBytes = exported.bytes
    }

    const imported = await client.upload<{ id: string; name: string; entityCount: number }>(
      'import.upload',
      { projectId: meta.id, overwrite: true },
      oceBytes as Uint8Array
    )
    expect(imported).toMatchObject({ id: meta.id, name: '导出测试', entityCount: 1 })
  })

  it('HTML 导出内联资产为 data URL', async () => {
    const meta = await createProject('内联资产')
    const bytes = new Uint8Array([137, 80, 78, 71, 13, 10, 26, 10])
    const asset = await client.upload<{ id: string }>(
      'assets.upload',
      { projectId: meta.id, name: 'cover.png', mime: 'image/png' },
      bytes
    )
    const character = { ...createCharacter({ name: '有图角色' }), avatarAssetId: asset.id }
    await client.call('commit.create', {
      id: meta.id,
      batch: { baseRevision: 1, puts: [{ kind: 'character', entity: character }], deletes: [] }
    })
    const html = await client.download('export.download', { projectId: meta.id, format: 'html' })
    const text = new TextDecoder().decode(html.bytes)
    expect(text).toContain('data:image/png;base64,')
    expect(text).not.toContain('/api/')
  })

  it('Token 保护连接', async () => {
    client.close()
    await server.app.close()
    await server.store.close()
    await start('secret-token')

    const anonymous = new RpcTestClient(wsUrl())
    await expect(anonymous.connect()).rejects.toBeInstanceOf(RpcTestError)
    anonymous.close()

    const wrong = new RpcTestClient(wsUrl(), 'wrong-token')
    await expect(wrong.connect()).rejects.toBeInstanceOf(RpcTestError)
    wrong.close()

    client = new RpcTestClient(wsUrl(), 'secret-token')
    await client.connect()
    const projects = await client.call<ProjectMeta[]>('projects.list', {})
    expect(projects).toEqual([])
  })

  it('同一连接并发请求按 id 正确配对', async () => {
    const meta = await createProject('并发测试')
    const results = await Promise.all(
      Array.from({ length: 10 }, (_, index) =>
        client.call<{ id: string }>('projects.get', { id: meta.id, index })
      )
    )
    expect(results.every((item) => item.id === meta.id)).toBe(true)
  })
})
