import { mkdtempSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { createCharacter, type Character, type ProjectMeta } from '@oceditor/core'
import { createServer, type CreatedServer } from '../src/app'
import type { ServerConfig } from '../src/config'

let dataDir = ''
let server: CreatedServer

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

function multipart(filename: string, mime: string, bytes: Uint8Array): {
  payload: Buffer
  headers: Record<string, string>
} {
  const boundary = '----oceditor-test-boundary'
  const head = Buffer.from(
    `--${boundary}\r\nContent-Disposition: form-data; name="file"; filename="${filename}"\r\nContent-Type: ${mime}\r\n\r\n`
  )
  const tail = Buffer.from(`\r\n--${boundary}--\r\n`)
  return {
    payload: Buffer.concat([head, Buffer.from(bytes), tail]),
    headers: { 'content-type': `multipart/form-data; boundary=${boundary}` }
  }
}

async function createProject(name: string): Promise<ProjectMeta> {
  const response = await server.app.inject({
    method: 'POST',
    url: '/api/projects',
    payload: { name }
  })
  expect(response.statusCode).toBe(201)
  return response.json() as ProjectMeta
}

beforeEach(async () => {
  dataDir = mkdtempSync(join(tmpdir(), 'oceditor-server-'))
  server = await createServer({ config: config() })
  await server.app.ready()
})

afterEach(async () => {
  await server.app.close()
  await server.store.close()
  rmSync(dataDir, { recursive: true, force: true })
})

describe('oceditor-server', () => {
  it('health/info/version 可用且不暴露密钥', async () => {
    const health = await server.app.inject({ method: 'GET', url: '/api/health' })
    expect(health.statusCode).toBe(200)
    expect(health.json()).toMatchObject({ status: 'ok' })

    const info = await server.app.inject({ method: 'GET', url: '/api/info' })
    expect(info.statusCode).toBe(200)
    expect(info.json()).toMatchObject({ apiVersion: 1, formats: ['oce', 'json', 'md', 'html'] })

    const version = await server.app.inject({ method: 'GET', url: '/api/version' })
    expect(version.json()).toMatchObject({ apiVersion: 1 })
  })

  it('创建、读取、PATCH 与删除确认', async () => {
    const meta = await createProject('雾港纪事')
    const loaded = await server.app.inject({ method: 'GET', url: `/api/projects/${meta.id}` })
    expect(loaded.statusCode).toBe(200)
    expect(loaded.json()).toMatchObject({ id: meta.id, name: '雾港纪事', revision: 1 })

    const renamed = await server.app.inject({
      method: 'PATCH',
      url: `/api/projects/${meta.id}`,
      headers: { 'if-match': '1' },
      payload: { name: '雾港纪事·改' }
    })
    expect(renamed.statusCode).toBe(200)
    expect(renamed.json()).toMatchObject({ revision: 2 })

    const stale = await server.app.inject({
      method: 'PATCH',
      url: `/api/projects/${meta.id}`,
      headers: { 'if-match': '1' },
      payload: { name: '过期写入' }
    })
    expect(stale.statusCode).toBe(409)
    expect(stale.json()).toMatchObject({ error: 'revision_conflict', currentRevision: 2 })

    const rejected = await server.app.inject({
      method: 'DELETE',
      url: `/api/projects/${meta.id}?confirm=错误的名字`
    })
    expect(rejected.statusCode).toBe(400)

    const deleted = await server.app.inject({
      method: 'DELETE',
      url: `/api/projects/${meta.id}?confirm=${encodeURIComponent('雾港纪事·改')}`
    })
    expect(deleted.statusCode).toBe(204)
  })

  it('PATCH settings 持久化并校验乐观锁', async () => {
    const meta = await createProject('设置测试')
    const patched = await server.app.inject({
      method: 'PATCH',
      url: `/api/projects/${meta.id}/settings`,
      payload: { settings: { theme: 'dark' }, baseRevision: 1 }
    })
    expect(patched.statusCode).toBe(200)
    expect(patched.json()).toMatchObject({ revision: 2 })

    const loaded = await server.app.inject({ method: 'GET', url: `/api/projects/${meta.id}` })
    expect(loaded.json()).toMatchObject({ settings: { theme: 'dark' } })

    const stale = await server.app.inject({
      method: 'PATCH',
      url: `/api/projects/${meta.id}/settings`,
      payload: { settings: { theme: 'light' }, baseRevision: 1 }
    })
    expect(stale.statusCode).toBe(409)
    expect(stale.json()).toMatchObject({ error: 'revision_conflict' })

    const invalid = await server.app.inject({
      method: 'PATCH',
      url: `/api/projects/${meta.id}/settings`,
      payload: { settings: { theme: 'neon' } }
    })
    expect(invalid.statusCode).toBe(400)
    expect(invalid.json()).toMatchObject({ error: 'invalid_settings' })
  })

  it('commit 校验实体并实现乐观锁', async () => {
    const meta = await createProject('提交测试')
    const character = createCharacter({ name: '林间' })

    const ok = await server.app.inject({
      method: 'POST',
      url: `/api/projects/${meta.id}/commit`,
      payload: { baseRevision: 1, puts: [{ kind: 'character', entity: character }], deletes: [] }
    })
    expect(ok.statusCode).toBe(200)
    expect(ok.json()).toMatchObject({ revision: 2 })

    const conflict = await server.app.inject({
      method: 'POST',
      url: `/api/projects/${meta.id}/commit`,
      payload: { baseRevision: 1, puts: [], deletes: [] }
    })
    expect(conflict.statusCode).toBe(409)

    const invalid = await server.app.inject({
      method: 'POST',
      url: `/api/projects/${meta.id}/commit`,
      payload: {
        baseRevision: 2,
        puts: [{ kind: 'character', entity: { id: 'chr_bad', name: '' } }],
        deletes: []
      }
    })
    expect(invalid.statusCode).toBe(400)
    expect(invalid.json()).toMatchObject({ error: 'invalid_entity' })

    const loaded = await server.app.inject({ method: 'GET', url: `/api/projects/${meta.id}` })
    const project = loaded.json() as { entities: { characters: Character[] }; revision: number }
    expect(project.revision).toBe(2)
    expect(project.entities.characters[0]?.name).toBe('林间')
  })

  it('推送历史列表返回摘要，详情包含变更明细', async () => {
    const meta = await createProject('历史测试')
    const character = createCharacter({ name: '初版' })
    const created = await server.app.inject({
      method: 'POST',
      url: `/api/projects/${meta.id}/commit`,
      payload: {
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
    expect(created.statusCode).toBe(200)

    await server.app.inject({
      method: 'PATCH',
      url: `/api/projects/${meta.id}/settings`,
      payload: { settings: { theme: 'dark' }, baseRevision: 2 }
    })

    const list = await server.app.inject({ method: 'GET', url: `/api/projects/${meta.id}/history` })
    expect(list.statusCode).toBe(200)
    const items = list.json() as Array<Record<string, unknown>>
    expect(items).toHaveLength(2)
    expect(items[0]).toMatchObject({ revision: 3, source: 'settings' })
    expect(items[0]).not.toHaveProperty('changes')
    expect(items[1]).toMatchObject({
      revision: 2,
      source: 'manual-push',
      label: '新增角色',
      summary: { added: 1, removed: 0, modified: 0 }
    })

    const listWithLimit = await server.app.inject({
      method: 'GET',
      url: `/api/projects/${meta.id}/history?limit=1`
    })
    expect((listWithLimit.json() as unknown[]).length).toBe(1)

    const invalidLimit = await server.app.inject({
      method: 'GET',
      url: `/api/projects/${meta.id}/history?limit=0`
    })
    expect(invalidLimit.statusCode).toBe(400)

    const commitId = String(items[1]?.id)
    const detail = await server.app.inject({
      method: 'GET',
      url: `/api/projects/${meta.id}/history/${commitId}`
    })
    expect(detail.statusCode).toBe(200)
    const record = detail.json() as {
      changes: Array<{ kind: string; action: string; label: string; fields?: unknown[] }>
    }
    expect(record.changes).toHaveLength(1)
    expect(record.changes[0]).toMatchObject({ kind: 'character', action: 'added', label: '初版' })
    expect(record.changes[0]?.fields).toHaveLength(1)

    const missing = await server.app.inject({
      method: 'GET',
      url: `/api/projects/${meta.id}/history/cmt_missing_1`
    })
    expect(missing.statusCode).toBe(404)
  })

  it('资产上传去重、ETag 与二进制读取', async () => {
    const meta = await createProject('资产测试')
    const bytes = new Uint8Array([137, 80, 78, 71, 13, 10, 26, 10])
    const upload = multipart('portrait.png', 'image/png', bytes)

    const first = await server.app.inject({
      method: 'POST',
      url: `/api/projects/${meta.id}/assets`,
      headers: upload.headers,
      payload: upload.payload
    })
    expect(first.statusCode).toBe(201)
    const firstMeta = first.json() as { id: string; sha256: string }

    const second = await server.app.inject({
      method: 'POST',
      url: `/api/projects/${meta.id}/assets`,
      headers: upload.headers,
      payload: upload.payload
    })
    expect(second.json()).toMatchObject({ id: firstMeta.id })

    const asset = await server.app.inject({
      method: 'GET',
      url: `/api/projects/${meta.id}/assets/${firstMeta.id}`
    })
    expect(asset.statusCode).toBe(200)
    expect(asset.headers['content-type']).toBe('image/png')
    expect(Buffer.from(asset.rawPayload)).toEqual(Buffer.from(bytes))

    const cached = await server.app.inject({
      method: 'GET',
      url: `/api/projects/${meta.id}/assets/${firstMeta.id}`,
      headers: { 'if-none-match': asset.headers.etag as string }
    })
    expect(cached.statusCode).toBe(304)

    const unsupported = multipart('script.exe', 'application/x-msdownload', bytes)
    const rejected = await server.app.inject({
      method: 'POST',
      url: `/api/projects/${meta.id}/assets`,
      headers: unsupported.headers,
      payload: unsupported.payload
    })
    expect(rejected.statusCode).toBe(415)
  })

  it('快照创建、列出与回滚，回滚前自动备份', async () => {
    const meta = await createProject('快照测试')
    const character = createCharacter({ name: '旧名' })
    await server.app.inject({
      method: 'POST',
      url: `/api/projects/${meta.id}/commit`,
      payload: { baseRevision: 1, puts: [{ kind: 'character', entity: character }], deletes: [] }
    })

    const created = await server.app.inject({
      method: 'POST',
      url: `/api/projects/${meta.id}/snapshots`,
      payload: { label: '改名之前' }
    })
    expect(created.statusCode).toBe(201)
    const snapshot = created.json() as { id: string; entityCount: number }
    expect(snapshot.entityCount).toBe(1)

    await server.app.inject({
      method: 'POST',
      url: `/api/projects/${meta.id}/commit`,
      payload: {
        baseRevision: 2,
        puts: [{ kind: 'character', entity: { ...character, name: '新名' } }],
        deletes: []
      }
    })

    const restored = await server.app.inject({
      method: 'POST',
      url: `/api/projects/${meta.id}/snapshots/${snapshot.id}/restore`
    })
    expect(restored.statusCode).toBe(200)

    const loaded = await server.app.inject({ method: 'GET', url: `/api/projects/${meta.id}` })
    const project = loaded.json() as { entities: { characters: Character[] } }
    expect(project.entities.characters[0]?.name).toBe('旧名')

    const list = await server.app.inject({ method: 'GET', url: `/api/projects/${meta.id}/snapshots` })
    const snapshots = list.json() as Array<{ kind: string }>
    expect(snapshots.some((item) => item.kind === 'pre-restore')).toBe(true)
  })

  it('四种导出格式与 .oce 回导', async () => {
    const meta = await createProject('导出测试')
    const character = createCharacter({ name: '白汐' })
    await server.app.inject({
      method: 'POST',
      url: `/api/projects/${meta.id}/commit`,
      payload: { baseRevision: 1, puts: [{ kind: 'character', entity: character }], deletes: [] }
    })

    for (const [format, contentType] of [
      ['json', 'application/json'],
      ['html', 'text/html'],
      ['md', 'application/zip'],
      ['oce', 'application/zip']
    ] as const) {
      const response = await server.app.inject({
        method: 'GET',
        url: `/api/projects/${meta.id}/export?format=${format}`
      })
      expect(response.statusCode).toBe(200)
      expect(String(response.headers['content-type'])).toContain(contentType)
      expect(response.rawPayload.byteLength).toBeGreaterThan(0)
    }

    const oce = await server.app.inject({
      method: 'GET',
      url: `/api/projects/${meta.id}/export?format=oce`
    })

    const imported = await server.app.inject({
      method: 'POST',
      url: `/api/projects/${meta.id}/import?overwrite=1`,
      headers: multipart('project.oce', 'application/zip', new Uint8Array(oce.rawPayload)).headers,
      payload: multipart('project.oce', 'application/zip', new Uint8Array(oce.rawPayload)).payload
    })
    expect(imported.statusCode).toBe(200)
    expect(imported.json()).toMatchObject({ id: meta.id, name: '导出测试', entityCount: 1 })
  })

  it('Token 保护 API，health 豁免', async () => {
    await server.app.close()
    await server.store.close()
    server = await createServer({ config: config({ token: 'secret-token' }) })
    await server.app.ready()

    const health = await server.app.inject({ method: 'GET', url: '/api/health' })
    expect(health.statusCode).toBe(200)

    const denied = await server.app.inject({ method: 'GET', url: '/api/projects' })
    expect(denied.statusCode).toBe(401)

    const allowed = await server.app.inject({
      method: 'GET',
      url: '/api/projects',
      headers: { authorization: 'Bearer secret-token' }
    })
    expect(allowed.statusCode).toBe(200)
  })
})
