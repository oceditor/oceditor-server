import { basename } from 'node:path'
import { strToU8, zipSync } from 'fflate'
import {
  BranchInputSchema,
  BranchPatchSchema,
  CommitInputSchema,
  ENTITY_KIND_TO_COLLECTION,
  SearchCacheRecordSchema,
  SettingsSchema,
  StoreNotFoundError,
  fromOce,
  inspectProject,
  markdownAssets,
  repairProject,
  safeFileName,
  toHtml,
  toMarkdown,
  toOce,
  validateProject,
  type BinaryOpName,
  type CommitBatch,
  type Entity,
  type EntityDelete,
  type EntityKind,
  type EntityPut,
  type Project,
  type RequestOpName,
  type StreamMeta,
  type UploadOpName
} from '@oceditor/core'
import { ALLOWED_ASSET_MIME, MAX_ASSET_BYTES, MAX_IMPORT_BYTES } from '../constants'
import type { ServerContext } from '../context'
import { parseEntityKind, validateEntity } from '../validation'
import { openDatabase } from '../db/open'
import { fail } from './errors'

export interface BinaryResult {
  meta: StreamMeta
  bytes: Uint8Array
}

export interface OpHandlers {
  call(op: RequestOpName, payload: unknown): Promise<unknown>
  binary(op: BinaryOpName, payload: unknown): Promise<BinaryResult>
  upload(op: UploadOpName, payload: unknown, bytes: Uint8Array): Promise<unknown>
  maxBytesFor(op: UploadOpName): number
}

function asRecord(value: unknown): Record<string, unknown> {
  if (!value || typeof value !== 'object' || Array.isArray(value)) {
    fail('invalid_request', '请求参数必须是对象')
  }
  return value as Record<string, unknown>
}

function requireString(value: unknown, field: string): string {
  if (typeof value !== 'string' || value.length === 0) {
    fail('invalid_request', `${field} 必须是非空字符串`)
  }
  return value
}

function optionalString(value: unknown, field: string): string | undefined {
  if (value === undefined) return undefined
  if (typeof value !== 'string') fail('invalid_request', `${field} 必须是字符串`)
  return value
}

function optionalBoolean(value: unknown): boolean | undefined {
  return typeof value === 'boolean' ? value : undefined
}

function entityPuts(project: Project): Array<{ kind: EntityKind; entity: Entity }> {
  const puts: Array<{ kind: EntityKind; entity: Entity }> = []
  for (const [kind, collection] of Object.entries(ENTITY_KIND_TO_COLLECTION) as Array<
    [EntityKind, keyof Project['entities']]
  >) {
    for (const entity of project.entities[collection] as Entity[]) {
      puts.push({ kind, entity })
    }
  }
  return puts
}

function buildCommitBatch(raw: Record<string, unknown>): CommitBatch {
  if (typeof raw.baseRevision !== 'number' || !Number.isInteger(raw.baseRevision)) {
    fail('invalid_request', 'baseRevision 必须是整数')
  }
  if (!Array.isArray(raw.puts) || !Array.isArray(raw.deletes)) {
    fail('invalid_request', 'puts 与 deletes 必须是数组')
  }

  const puts: EntityPut[] = []
  for (const item of raw.puts) {
    const record = asRecord(item)
    const kind = parseEntityKind(record.kind)
    if (!kind) {
      fail('invalid_kind', '未知的实体类型', { kind: record.kind })
    }
    const parsed = validateEntity(kind, record.entity)
    if (!parsed.ok) {
      fail('invalid_entity', '实体校验失败', { issues: parsed.issues })
    }
    puts.push({ kind, entity: parsed.entity as EntityPut['entity'] })
  }

  const deletes: EntityDelete[] = []
  for (const item of raw.deletes) {
    const record = asRecord(item)
    const kind = parseEntityKind(record.kind)
    if (!kind || typeof record.id !== 'string') {
      fail('invalid_delete', '删除项缺少合法的 kind 或 id', {
        kind: record.kind,
        id: record.id
      })
    }
    deletes.push({ kind, id: record.id })
  }

  const batch: CommitBatch = { baseRevision: raw.baseRevision, puts, deletes }

  if (raw.settings !== undefined) {
    const parsed = SettingsSchema.partial().safeParse(raw.settings)
    if (!parsed.success) {
      fail('invalid_settings', '设置校验失败', { issues: parsed.error.issues })
    }
    batch.settings = parsed.data
  }

  if (raw.project !== undefined) {
    const patch = asRecord(raw.project)
    if (patch.name !== undefined && typeof patch.name !== 'string') {
      fail('invalid_project', 'name 必须是字符串')
    }
    if (patch.description !== undefined && typeof patch.description !== 'string') {
      fail('invalid_project', 'description 必须是字符串')
    }
    if (
      patch.coverAssetId !== undefined &&
      patch.coverAssetId !== null &&
      typeof patch.coverAssetId !== 'string'
    ) {
      fail('invalid_project', 'coverAssetId 必须是字符串或 null')
    }
    batch.project = {
      ...(patch.name !== undefined ? { name: patch.name as string } : {}),
      ...(patch.description !== undefined ? { description: patch.description as string } : {}),
      ...(patch.coverAssetId !== undefined
        ? { coverAssetId: patch.coverAssetId as string | null }
        : {})
    }
  }

  if (raw.commit !== undefined) {
    const parsed = CommitInputSchema.safeParse(raw.commit)
    if (!parsed.success) {
      fail('invalid_commit_meta', '提交元信息校验失败', { issues: parsed.error.issues })
    }
    batch.commit = parsed.data
    if (parsed.data.branchId) batch.branchId = parsed.data.branchId
  }
  if (typeof raw.branchId === 'string' && raw.branchId) batch.branchId = raw.branchId

  return batch
}

function exportFile(
  ctx: ServerContext,
  project: Project,
  format: string
): BinaryResult {
  const baseName = safeFileName(project.name, 'oceditor-project')

  if (format === 'json') {
    return {
      meta: {
        mime: 'application/json; charset=utf-8',
        filename: `${baseName}.json`,
        size: 0
      },
      bytes: strToU8(JSON.stringify(project, null, 2))
    }
  }

  if (format === 'html') {
    const fileById = new Map(ctx.store.listAssetFiles(project.id).map((item) => [item.meta.id, item]))
    const assetUrls: Record<string, string> = {}
    for (const asset of project.assetIndex) {
      const file = fileById.get(asset.id)
      assetUrls[asset.id] = file
        ? `data:${asset.mime};base64,${Buffer.from(file.bytes).toString('base64')}`
        : 'data:,'
    }
    return {
      meta: { mime: 'text/html; charset=utf-8', filename: `${baseName}.html`, size: 0 },
      bytes: strToU8(toHtml(project, { assetUrls }))
    }
  }

  if (format === 'md') {
    const files: Record<string, Uint8Array> = {}
    for (const [path, content] of Object.entries(toMarkdown(project))) {
      files[path] = strToU8(content)
    }
    for (const asset of markdownAssets(project, ctx.store.listAssetFiles(project.id))) {
      files[asset.path] = asset.bytes
    }
    return {
      meta: { mime: 'application/zip', filename: `${baseName}-markdown.zip`, size: 0 },
      bytes: zipSync(files, { level: 6 })
    }
  }

  const assets = ctx.store
    .listAssetFiles(project.id)
    .map((asset) => ({ path: `assets/${safeFileName(asset.meta.name, 'asset')}`, bytes: asset.bytes }))
  return {
    meta: { mime: 'application/zip', filename: `${baseName}.oce`, size: 0 },
    bytes: toOce(project, assets)
  }
}

export function createOpHandlers(ctx: ServerContext): OpHandlers {
  const store = ctx.store

  const calls: Record<RequestOpName, (payload: unknown) => Promise<unknown>> = {
    'projects.list': async (payload) => {
      const p = asRecord(payload ?? {})
      return p.trash === true ? store.listTrashedProjects() : store.listProjects()
    },

    'projects.create': async (payload) => {
      const p = asRecord(payload ?? {})
      if (p.project !== undefined) {
        const result = validateProject(p.project)
        if (!result.ok || !result.project) {
          fail('invalid_project', '工程数据校验失败', { issues: result.issues })
        }
        try {
          await store.loadProject(result.project.id)
          fail('project_exists', '工程已存在', { id: result.project.id })
        } catch (error) {
          if (!(error instanceof StoreNotFoundError)) throw error
        }
        return store.importProject(result.project, [], false)
      }
      if (typeof p.name !== 'string' || p.name.trim().length === 0) {
        fail('invalid_request', 'name 不能为空')
      }
      return store.createProject({
        name: p.name.trim(),
        ...(typeof p.description === 'string' ? { description: p.description } : {})
      })
    },

    'projects.get': async (payload) => store.loadProject(requireString(asRecord(payload).id, 'id')),

    'projects.rename': async (payload) => {
      const p = asRecord(payload)
      const id = requireString(p.id, 'id')
      const baseRevision = Number(p.baseRevision)
      if (!Number.isInteger(baseRevision) || baseRevision < 0) {
        fail('invalid_request', 'baseRevision 必须是整数')
      }
      return store.patchProject(
        id,
        {
          ...(typeof p.name === 'string' && p.name.trim() ? { name: p.name.trim() } : {}),
          ...(typeof p.description === 'string' ? { description: p.description } : {}),
          ...(typeof p.coverAssetId === 'string' || p.coverAssetId === null
            ? { coverAssetId: p.coverAssetId }
            : {})
        },
        baseRevision
      )
    },

    'projects.delete': async (payload) => {
      const p = asRecord(payload)
      const id = requireString(p.id, 'id')
      const project = await store.loadProject(id)
      if (typeof p.confirm !== 'string' || p.confirm !== project.name) {
        fail(
          'confirm_required',
          `请使用 confirm=<工程名> 确认删除，当前工程名为「${project.name}」`
        )
      }
      if (p.purge === true) await store.purgeProject(id)
      else await store.deleteProject(id)
      return null
    },

    'projects.restore': async (payload) => {
      await store.restoreProject(requireString(asRecord(payload).id, 'id'))
      return null
    },

    'settings.update': async (payload) => {
      const p = asRecord(payload)
      const id = requireString(p.id, 'id')
      const parsed = SettingsSchema.partial().safeParse(p.settings)
      if (!parsed.success) {
        fail('invalid_settings', '设置校验失败', { issues: parsed.error.issues })
      }
      const baseRevision =
        p.baseRevision === undefined || p.baseRevision === null ? undefined : Number(p.baseRevision)
      if (baseRevision !== undefined && (!Number.isInteger(baseRevision) || baseRevision < 0)) {
        fail('invalid_request', 'baseRevision 必须是整数')
      }
      return store.updateSettings(id, parsed.data, baseRevision)
    },

    'commit.create': async (payload) => {
      const p = asRecord(payload)
      const id = requireString(p.id, 'id')
      return store.commit(id, buildCommitBatch(asRecord(p.batch)))
    },

    'history.list': async (payload) => {
      const p = asRecord(payload)
      const id = requireString(p.id, 'id')
      let limit = 50
      if (p.limit !== undefined) {
        const parsed = Number(p.limit)
        if (!Number.isInteger(parsed) || parsed <= 0) {
          fail('invalid_request', 'limit 必须是正整数')
        }
        limit = Math.min(parsed, 200)
      }
      const before = typeof p.before === 'string' && p.before ? p.before : undefined
      const branchId = typeof p.branchId === 'string' && p.branchId ? p.branchId : undefined
      const records = await store.listCommits(id, {
        limit,
        before,
        ...(branchId ? { branchId } : {})
      })
      return records.map(({ changes: _changes, ...rest }) => rest)
    },

    'history.get': async (payload) => {
      const p = asRecord(payload)
      return store.readCommit(requireString(p.id, 'id'), requireString(p.commitId, 'commitId'))
    },

    'branches.list': async (payload) =>
      store.listBranches(requireString(asRecord(payload).id, 'id')),

    'branches.create': async (payload) => {
      const p = asRecord(payload)
      const id = requireString(p.id, 'id')
      const parsed = BranchInputSchema.safeParse(p.input)
      if (!parsed.success) {
        fail('invalid_branch', '分支校验失败', { issues: parsed.error.issues })
      }
      return store.createBranch(id, parsed.data)
    },

    'branches.update': async (payload) => {
      const p = asRecord(payload)
      const id = requireString(p.id, 'id')
      const branchId = requireString(p.branchId, 'branchId')
      const parsed = BranchPatchSchema.safeParse(p.patch)
      if (!parsed.success) {
        fail('invalid_branch', '分支校验失败', { issues: parsed.error.issues })
      }
      return store.updateBranch(id, branchId, parsed.data)
    },

    'branches.delete': async (payload) => {
      const p = asRecord(payload)
      await store.deleteBranch(requireString(p.id, 'id'), requireString(p.branchId, 'branchId'))
      return null
    },

    'branches.switch': async (payload) => {
      const p = asRecord(payload)
      return store.switchBranch(requireString(p.id, 'id'), requireString(p.branchId, 'branchId'))
    },

    'searchCache.read': async (payload) => {
      const record = await store.readSearchCache(requireString(asRecord(payload).id, 'id'))
      return record ?? null
    },

    'searchCache.write': async (payload) => {
      const p = asRecord(payload)
      const parsed = SearchCacheRecordSchema.safeParse(p.record)
      if (!parsed.success) {
        fail('invalid_search_cache', '搜索缓存校验失败', { issues: parsed.error.issues })
      }
      await store.writeSearchCache(parsed.data)
      return null
    },

    'backups.list': async () => ({
      enabled: ctx.config.backup,
      intervalHours: ctx.config.backupIntervalHours,
      retain: ctx.config.backupRetain,
      backups: ctx.backups.list()
    }),

    'backups.create': async (payload) => {
      const p = asRecord(payload ?? {})
      const label = typeof p.label === 'string' ? p.label.trim() : ''
      return ctx.backups.create(label || 'manual')
    },

    'backups.delete': async (payload) => {
      const id = requireString(asRecord(payload).id, 'id')
      if (!/^[A-Za-z0-9._-]+$/.test(id)) fail('invalid_request', '非法的备份 ID')
      ctx.backups.delete(id)
      return null
    },

    'backups.restore': async (payload) => {
      const id = requireString(asRecord(payload).id, 'id')
      let closed = false
      try {
        const preRestore = ctx.backups.create('pre-restore')
        await store.close()
        closed = true
        ctx.backups.applyRestore(id)
        return { restored: id, preRestore: preRestore.id }
      } catch (error) {
        fail('restore_failed', error instanceof Error ? error.message : String(error))
      } finally {
        if (closed) {
          try {
            store.reopen(openDatabase(ctx.config.dataDir))
          } catch (error) {
            process.stderr.write(
              `[oceditor-server] 备份还原后重开数据库失败：${
                error instanceof Error ? error.message : String(error)
              }\n`
            )
          }
        }
      }
    },

    'snapshots.list': async (payload) =>
      store.listSnapshots(requireString(asRecord(payload).id, 'id')),

    'snapshots.create': async (payload) => {
      const p = asRecord(payload)
      const id = requireString(p.id, 'id')
      const label =
        typeof p.label === 'string' && p.label.trim() ? p.label.trim() : undefined
      return store.createSnapshot(id, label)
    },

    'snapshots.get': async (payload) => {
      const p = asRecord(payload)
      return store.readSnapshot(requireString(p.id, 'id'), requireString(p.snapshotId, 'snapshotId'))
    },

    'snapshots.restore': async (payload) => {
      const p = asRecord(payload)
      return store.restoreSnapshot(
        requireString(p.id, 'id'),
        requireString(p.snapshotId, 'snapshotId')
      )
    },

    'assets.delete': async (payload) => {
      const p = asRecord(payload)
      await store.deleteAsset(requireString(p.projectId, 'projectId'), requireString(p.assetId, 'assetId'))
      return null
    },

    'maintenance.report': async (payload) => {
      const p = asRecord(payload ?? {})
      const projectId = typeof p.projectId === 'string' && p.projectId ? p.projectId : undefined
      if (projectId) {
        const project = await store.loadProject(projectId)
        return { projectId, ...inspectProject(project) }
      }
      const projects = await store.listProjects()
      const reports = []
      for (const meta of projects) {
        const project = await store.loadProject(meta.id)
        reports.push({ projectId: meta.id, name: meta.name, ...inspectProject(project) })
      }
      const issueCount = reports.reduce((sum, item) => sum + item.issues.length, 0)
      return { issueCount, reports }
    },

    'maintenance.repair': async (payload) => {
      const p = asRecord(payload)
      const projectId = requireString(p.projectId, 'projectId')
      const safeOnly = optionalBoolean(p.safeOnly) ?? true
      const project = await store.loadProject(projectId)
      const result = repairProject(project, safeOnly)
      let revision = project.revision
      if (result.fixed > 0) {
        const commit = await store.commit(projectId, {
          baseRevision: project.revision,
          puts: entityPuts(result.project),
          deletes: [],
          commit: { source: 'repair', changes: [] }
        })
        revision = commit.revision
      }
      return {
        projectId,
        fixed: result.fixed,
        remaining: result.remaining,
        revision,
        report: result.report
      }
    }
  }

  return {
    async call(op, payload) {
      const handler = calls[op]
      if (!handler) fail('unknown_op', `未知操作：${op}`)
      return handler(payload)
    },

    async binary(op, payload) {
      const p = asRecord(payload)
      if (op === 'assets.download') {
        const found = store.getAssetFile(
          requireString(p.projectId, 'projectId'),
          requireString(p.assetId, 'assetId')
        )
        if (!found) fail('not_found', '资产不存在')
        return {
          meta: {
            mime: found.meta.mime,
            filename: safeFileName(found.meta.name, 'asset'),
            size: found.bytes.byteLength
          },
          bytes: found.bytes
        }
      }

      const format = optionalString(p.format, 'format') ?? 'json'
      if (!['oce', 'json', 'md', 'html'].includes(format)) {
        fail('invalid_format', '不支持的导出格式', { formats: ['oce', 'json', 'md', 'html'] })
      }
      const project = await store.loadProject(requireString(p.projectId, 'projectId'))
      const result = exportFile(ctx, project, format)
      return { ...result, meta: { ...result.meta, size: result.bytes.byteLength } }
    },

    async upload(op, payload, bytes) {
      const p = asRecord(payload)
      if (op === 'assets.upload') {
        const projectId = requireString(p.projectId, 'projectId')
        const mime = requireString(p.mime, 'mime')
        if (!ALLOWED_ASSET_MIME.has(mime)) {
          fail('unsupported_media_type', `不支持的资产类型：${mime}`, { mime })
        }
        if (bytes.byteLength > MAX_ASSET_BYTES) {
          fail('asset_too_large', '资产超过大小上限', { maxBytes: MAX_ASSET_BYTES })
        }
        if (typeof p.size === 'number' && p.size !== bytes.byteLength) {
          fail('invalid_upload', '声明大小与实际内容不一致')
        }
        const name = typeof p.name === 'string' && p.name.trim() ? p.name.trim() : 'asset'
        return store.putAsset(projectId, { name, mime, bytes })
      }

      const projectId = requireString(p.projectId, 'projectId')
      const overwrite = p.overwrite === true
      if (bytes.byteLength > MAX_IMPORT_BYTES) {
        fail('payload_too_large', '工程包超过大小上限', { maxBytes: MAX_IMPORT_BYTES })
      }
      let imported: ReturnType<typeof fromOce>
      try {
        imported = fromOce(bytes)
      } catch (error) {
        fail(
          'invalid_package',
          error instanceof Error ? error.message : '无法解析工程包'
        )
      }
      const project = overwrite ? { ...imported.project, id: projectId } : imported.project
      const checked = validateProject(project)
      if (!checked.ok || !checked.project) {
        fail('invalid_project', '工程数据校验失败', { issues: checked.issues })
      }
      const assets = imported.project.assetIndex
        .map((meta) => {
          const wanted = safeFileName(meta.name, 'asset')
          const matched = imported.assets.find((asset) => {
            const name = basename(asset.path)
            return name === wanted || name.startsWith(`${wanted}.`)
          })
          return matched ? { meta, bytes: matched.bytes } : undefined
        })
        .filter(
          (item): item is { meta: (typeof imported.project.assetIndex)[number]; bytes: Uint8Array } =>
            item !== undefined
        )
      return store.importProject(checked.project, assets, overwrite)
    },

    maxBytesFor(op) {
      return op === 'assets.upload' ? MAX_ASSET_BYTES : MAX_IMPORT_BYTES
    }
  }
}
