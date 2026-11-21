import { existsSync, mkdirSync, readFileSync, unlinkSync, writeFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import type { DatabaseSync } from 'node:sqlite'
import type {
  AssetMeta,
  BranchInput,
  BranchPatch,
  CommitRecord,
  Entity,
  EntityKind,
  HistoryBranch,
  Project,
  ProjectMeta,
  SearchCacheRecord,
  SnapshotKind,
  SnapshotMeta
} from '@oceditor/core'
import {
  DEFAULT_BRANCH_NAME,
  ENTITY_KIND_TO_COLLECTION,
  ProjectSchema,
  branchColor,
  buildCommitRecord,
  collectAssetReferences,
  countEntities,
  createProject,
  diffProject,
  ensureDefaultBranch,
  HISTORY_LIMIT,
  migrateProject,
  newId,
  nowIso,
  sha256Hex,
  AssetInUseError,
  RevisionConflictError,
  StoreNotFoundError
} from '@oceditor/core'
import { gunzipSync, gzipSync } from 'fflate'
import type {
  CommitBatch,
  CommitListOptions,
  CommitResult,
  ProjectStore,
  PutAssetInput,
  StoreKind
} from '@oceditor/core'
import { deriveText } from '../db/text'

interface ProjectRow {
  id: string
  name: string
  description: string
  cover_asset_id: string | null
  format_version: number
  revision: number
  settings_json: string
  created_at: string
  updated_at: string
  deleted_at: string | null
}

interface EntityRow {
  kind: string
  data_json: string
}

interface AssetRow {
  id: string
  project_id: string
  name: string
  mime: string
  size: number
  sha256: string
  width: number | null
  height: number | null
  rel_path: string
  created_at: string
}

interface SnapshotRow {
  id: string
  project_id: string
  kind: string
  label: string | null
  created_at: string
  revision: number
  size_bytes: number
  entity_count: number
  asset_hashes_json: string
  payload: Uint8Array
}

interface SnapshotPayloadRow {
  project_id: string
  payload: Uint8Array
}

interface CommitRow {
  id: string
  project_id: string
  revision: number
  source: string
  label: string | null
  branch_id: string | null
  created_at: string
  summary_json: string
  changes_json: string
  truncated: number
}

interface BranchRow {
  id: string
  project_id: string
  name: string
  color: string
  head_revision: number
  head_snapshot_id: string | null
  base_revision: number
  created_at: string
  updated_at: string
  deleted_at: string | null
}

interface SearchCacheRow {
  project_id: string
  revision: number
  doc_count: number
  payload: string
  updated_at: string
}

const encoder = new TextEncoder()
const decoder = new TextDecoder()

function toAssetMeta(row: AssetRow): AssetMeta {
  return {
    id: row.id,
    projectId: row.project_id,
    name: row.name,
    mime: row.mime,
    size: row.size,
    sha256: row.sha256,
    ...(row.width ? { width: row.width } : {}),
    ...(row.height ? { height: row.height } : {}),
    createdAt: row.created_at
  }
}

function toSnapshotMeta(row: SnapshotRow): SnapshotMeta {
  return {
    id: row.id,
    projectId: row.project_id,
    kind: row.kind as SnapshotKind,
    ...(row.label ? { label: row.label } : {}),
    createdAt: row.created_at,
    revision: row.revision,
    sizeBytes: row.size_bytes,
    entityCount: row.entity_count,
    assetHashes: JSON.parse(row.asset_hashes_json) as string[]
  }
}

function toCommitRecord(row: CommitRow): CommitRecord {
  return {
    id: row.id,
    projectId: row.project_id,
    revision: row.revision,
    source: row.source as CommitRecord['source'],
    ...(row.label ? { label: row.label } : {}),
    ...(row.branch_id ? { branchId: row.branch_id } : {}),
    createdAt: row.created_at,
    summary: JSON.parse(row.summary_json) as CommitRecord['summary'],
    changes: JSON.parse(row.changes_json) as CommitRecord['changes'],
    truncated: row.truncated === 1
  }
}

function toBranch(row: BranchRow): HistoryBranch {
  return {
    id: row.id,
    projectId: row.project_id,
    name: row.name,
    color: row.color,
    headRevision: row.head_revision,
    ...(row.head_snapshot_id ? { headSnapshotId: row.head_snapshot_id } : {}),
    baseRevision: row.base_revision,
    createdAt: row.created_at,
    updatedAt: row.updated_at,
    ...(row.deleted_at ? { deletedAt: row.deleted_at } : {})
  }
}

function toSearchCache(row: SearchCacheRow): SearchCacheRecord {
  return {
    projectId: row.project_id,
    revision: row.revision,
    docCount: row.doc_count,
    payload: row.payload,
    updatedAt: row.updated_at
  }
}

/** SQLite 适配器：与 MemoryStore/IndexedDbStore 共享同一套 ProjectStore 语义。 */
export class SqliteStore implements ProjectStore {
  readonly kind: StoreKind = 'remote'
  readonly dataDir: string
  private readonly assetDir: string

  constructor(
    private db: DatabaseSync,
    dataDir: string
  ) {
    this.dataDir = dataDir
    this.assetDir = join(dataDir, 'assets')
    mkdirSync(this.assetDir, { recursive: true })
  }

  private transaction<T>(fn: () => T): T {
    this.db.exec('BEGIN IMMEDIATE')
    try {
      const result = fn()
      this.db.exec('COMMIT')
      return result
    } catch (error) {
      try {
        this.db.exec('ROLLBACK')
      } catch {
        // 忽略回滚失败，保留原始错误
      }
      throw error
    }
  }

  private projectRow(id: string): ProjectRow | undefined {
    return this.db.prepare('SELECT * FROM projects WHERE id = ?').get(id) as
      | ProjectRow
      | undefined
  }

  private assetFilePath(relPath: string): string {
    return join(this.assetDir, relPath)
  }

  private relativeAssetPath(sha256: string): string {
    return join(sha256.slice(0, 2), sha256)
  }

  private insertProject(project: Project): void {
    this.db
      .prepare(
        `INSERT INTO projects
         (id, name, description, cover_asset_id, format_version, revision, settings_json, created_at, updated_at, deleted_at)
         VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`
      )
      .run(
        project.id,
        project.name,
        project.description,
        project.coverAssetId ?? null,
        project.formatVersion,
        project.revision,
        JSON.stringify(project.settings),
        project.createdAt,
        project.updatedAt,
        project.deletedAt ?? null
      )
    for (const [kind, collection] of Object.entries(ENTITY_KIND_TO_COLLECTION)) {
      const list = project.entities[collection] as Array<{ id: string; revision: number; updatedAt: string }>
      for (const entity of list) {
        this.db
          .prepare(
            `INSERT INTO entities (project_id, kind, id, data_json, text_blob, revision, updated_at)
             VALUES (?, ?, ?, ?, ?, ?, ?)`
          )
          .run(
            project.id,
            kind,
            entity.id,
            JSON.stringify(entity),
            deriveText(kind as EntityKind, entity as Entity),
            entity.revision,
            entity.updatedAt
          )
      }
    }
  }

  private deleteProjectRows(id: string): void {
    this.db.prepare('DELETE FROM entities WHERE project_id = ?').run(id)
    this.db.prepare('DELETE FROM assets WHERE project_id = ?').run(id)
    this.db.prepare('DELETE FROM snapshots WHERE project_id = ?').run(id)
    this.db.prepare('DELETE FROM commits WHERE project_id = ?').run(id)
    this.db.prepare('DELETE FROM branches WHERE project_id = ?').run(id)
    this.db.prepare('DELETE FROM search_caches WHERE project_id = ?').run(id)
    this.db.prepare('DELETE FROM projects WHERE id = ?').run(id)
  }

  private insertCommit(record: CommitRecord): void {
    this.db
      .prepare(
        `INSERT INTO commits
         (id, project_id, revision, source, label, branch_id, created_at, summary_json, changes_json, truncated)
         VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`
      )
      .run(
        record.id,
        record.projectId,
        record.revision,
        record.source,
        record.label ?? null,
        record.branchId ?? null,
        record.createdAt,
        JSON.stringify(record.summary),
        JSON.stringify(record.changes),
        record.truncated ? 1 : 0
      )
    this.db
      .prepare(
        `DELETE FROM commits WHERE project_id = ? AND id NOT IN (
           SELECT id FROM commits WHERE project_id = ? ORDER BY created_at DESC, id DESC LIMIT ?
         )`
      )
      .run(record.projectId, record.projectId, HISTORY_LIMIT)
  }

  private cleanupAssetFile(relPath: string): void {
    const stillUsed = this.db
      .prepare('SELECT COUNT(*) AS count FROM assets WHERE rel_path = ?')
      .get(relPath) as { count: number } | undefined
    if (stillUsed && stillUsed.count > 0) return
    const file = this.assetFilePath(relPath)
    if (existsSync(file)) {
      try {
        unlinkSync(file)
      } catch {
        // 文件被占用时留给后续清理
      }
    }
  }

  async listProjects(): Promise<ProjectMeta[]> {
    const rows = this.db
      .prepare(
        `SELECT p.*, (SELECT COUNT(*) FROM entities e WHERE e.project_id = p.id) AS entity_count
         FROM projects p WHERE p.deleted_at IS NULL ORDER BY p.updated_at DESC`
      )
      .all() as unknown as Array<ProjectRow & { entity_count: number }>
    return rows.map((row) => ({
      id: row.id,
      name: row.name,
      description: row.description,
      ...(row.cover_asset_id ? { coverAssetId: row.cover_asset_id } : {}),
      formatVersion: 1,
      revision: row.revision,
      createdAt: row.created_at,
      updatedAt: row.updated_at,
      entityCount: row.entity_count
    }))
  }

  async listTrashedProjects(): Promise<ProjectMeta[]> {
    const rows = this.db
      .prepare(
        `SELECT p.*, (SELECT COUNT(*) FROM entities e WHERE e.project_id = p.id) AS entity_count
         FROM projects p WHERE p.deleted_at IS NOT NULL ORDER BY p.deleted_at DESC`
      )
      .all() as unknown as Array<ProjectRow & { entity_count: number }>
    return rows.map((row) => ({
      id: row.id,
      name: row.name,
      description: row.description,
      ...(row.cover_asset_id ? { coverAssetId: row.cover_asset_id } : {}),
      formatVersion: 1,
      revision: row.revision,
      createdAt: row.created_at,
      updatedAt: row.updated_at,
      entityCount: row.entity_count,
      ...(row.deleted_at ? { deletedAt: row.deleted_at } : {})
    }))
  }

  async createProject(input: { name: string; description?: string }): Promise<ProjectMeta> {
    const project = createProject(input)
    this.transaction(() => this.insertProject(project))
    return {
      id: project.id,
      name: project.name,
      description: project.description,
      formatVersion: 1,
      revision: project.revision,
      createdAt: project.createdAt,
      updatedAt: project.updatedAt,
      entityCount: 0
    }
  }

  async renameProject(id: string, name: string, description?: string): Promise<void> {
    this.patchProject(id, {
      ...(name.trim() ? { name: name.trim() } : {}),
      ...(typeof description === 'string' ? { description } : {})
    })
  }

  async updateSettings(
    projectId: string,
    settings: Partial<Project['settings']>,
    baseRevision?: number
  ): Promise<CommitResult> {
    const row = this.projectRow(projectId)
    if (!row) throw new StoreNotFoundError('工程', projectId)
    return this.commit(projectId, {
      baseRevision: baseRevision ?? row.revision,
      puts: [],
      deletes: [],
      settings,
      commit: { source: 'settings' }
    })
  }

  /** PATCH 语义：可带 baseRevision 做乐观锁校验。 */
  patchProject(
    id: string,
    patch: { name?: string; description?: string; coverAssetId?: string | null },
    baseRevision?: number
  ): { revision: number; updatedAt: string } {
    return this.transaction(() => {
      const row = this.projectRow(id)
      if (!row) throw new StoreNotFoundError('工程', id)
      if (baseRevision !== undefined && row.revision !== baseRevision) {
        throw new RevisionConflictError(baseRevision, row.revision)
      }
      const revision = row.revision + 1
      const updatedAt = nowIso()
      this.db
        .prepare(
          `UPDATE projects SET name = ?, description = ?, cover_asset_id = ?, revision = ?, updated_at = ?
           WHERE id = ?`
        )
        .run(
          patch.name ?? row.name,
          patch.description ?? row.description,
          patch.coverAssetId === undefined ? row.cover_asset_id : patch.coverAssetId,
          revision,
          updatedAt,
          id
        )
      return { revision, updatedAt }
    })
  }

  async deleteProject(id: string): Promise<void> {
    const row = this.projectRow(id)
    if (!row) throw new StoreNotFoundError('工程', id)
    const deletedAt = nowIso()
    this.db
      .prepare('UPDATE projects SET deleted_at = ?, updated_at = ?, revision = ? WHERE id = ?')
      .run(deletedAt, deletedAt, row.revision + 1, id)
  }

  async restoreProject(id: string): Promise<void> {
    const row = this.projectRow(id)
    if (!row) throw new StoreNotFoundError('工程', id)
    const updatedAt = nowIso()
    this.db
      .prepare('UPDATE projects SET deleted_at = NULL, updated_at = ?, revision = ? WHERE id = ?')
      .run(updatedAt, row.revision + 1, id)
  }

  async purgeProject(id: string): Promise<void> {
    const assets = this.db
      .prepare('SELECT rel_path FROM assets WHERE project_id = ?')
      .all(id) as Array<{ rel_path: string }>
    this.transaction(() => this.deleteProjectRows(id))
    for (const asset of assets) this.cleanupAssetFile(asset.rel_path)
  }

  async loadProject(id: string): Promise<Project> {
    const row = this.projectRow(id)
    if (!row) throw new StoreNotFoundError('工程', id)
    const entityRows = this.db
      .prepare('SELECT kind, data_json FROM entities WHERE project_id = ? ORDER BY rowid')
      .all(id) as unknown as EntityRow[]
    const assetRows = this.db
      .prepare('SELECT * FROM assets WHERE project_id = ? ORDER BY created_at')
      .all(id) as unknown as AssetRow[]

    const entities: Project['entities'] = {
      characters: [],
      worldEntries: [],
      relations: [],
      events: [],
      maps: [],
      documents: []
    }
    for (const entityRow of entityRows) {
      const collection = ENTITY_KIND_TO_COLLECTION[entityRow.kind as EntityKind]
      if (collection) {
        ;(entities[collection] as unknown as unknown[]).push(JSON.parse(entityRow.data_json))
      }
    }

    return {
      formatVersion: 1,
      id: row.id,
      name: row.name,
      description: row.description,
      ...(row.cover_asset_id ? { coverAssetId: row.cover_asset_id } : {}),
      settings: JSON.parse(row.settings_json),
      entities,
      assetIndex: assetRows.map(toAssetMeta),
      createdAt: row.created_at,
      updatedAt: row.updated_at,
      revision: row.revision,
      ...(row.deleted_at ? { deletedAt: row.deleted_at } : {})
    }
  }

  async commit(projectId: string, batch: CommitBatch): Promise<CommitResult> {
    return this.transaction(() => {
      const row = this.projectRow(projectId)
      if (!row) throw new StoreNotFoundError('工程', projectId)
      if (row.revision !== batch.baseRevision) {
        throw new RevisionConflictError(batch.baseRevision, row.revision)
      }
      const revision = row.revision + 1
      const committedAt = nowIso()
      const upsert = this.db.prepare(
        `INSERT INTO entities (project_id, kind, id, data_json, text_blob, revision, updated_at)
         VALUES (?, ?, ?, ?, ?, ?, ?)
         ON CONFLICT(project_id, kind, id) DO UPDATE SET
           data_json = excluded.data_json,
           text_blob = excluded.text_blob,
           revision = excluded.revision,
           updated_at = excluded.updated_at`
      )
      for (const put of batch.puts) {
        const entity = { ...put.entity, revision, updatedAt: committedAt }
        upsert.run(
          projectId,
          put.kind,
          put.entity.id,
          JSON.stringify(entity),
          deriveText(put.kind, entity as Entity),
          revision,
          committedAt
        )
      }
      const remove = this.db.prepare('DELETE FROM entities WHERE project_id = ? AND kind = ? AND id = ?')
      for (const del of batch.deletes) remove.run(projectId, del.kind, del.id)
      const settings = batch.settings
        ? { ...(JSON.parse(row.settings_json) as Project['settings']), ...batch.settings }
        : JSON.parse(row.settings_json)
      const name = batch.project?.name?.trim() || row.name
      const description = batch.project?.description ?? row.description
      const coverAssetId =
        batch.project?.coverAssetId === undefined ? row.cover_asset_id : batch.project.coverAssetId
      this.db
        .prepare(
          `UPDATE projects SET name = ?, description = ?, cover_asset_id = ?, settings_json = ?,
             revision = ?, updated_at = ? WHERE id = ?`
        )
        .run(name, description, coverAssetId, JSON.stringify(settings), revision, committedAt, projectId)
      this.insertCommit(
        buildCommitRecord({ projectId, revision, createdAt: committedAt, batch })
      )
      this.touchBranch(projectId, batch.branchId, revision, row.revision)
      return { revision, committedAt }
    })
  }

  private touchBranch(
    projectId: string,
    branchId: string | undefined,
    revision: number,
    previousRevision: number
  ): void {
    let target: BranchRow | undefined
    if (branchId) {
      target = this.db
        .prepare('SELECT * FROM branches WHERE id = ? AND project_id = ?')
        .get(branchId, projectId) as BranchRow | undefined
    }
    if (!target) {
      target = this.db
        .prepare(
          `SELECT * FROM branches WHERE project_id = ? AND deleted_at IS NULL AND head_revision = ?
           ORDER BY created_at LIMIT 1`
        )
        .get(projectId, previousRevision) as BranchRow | undefined
    }
    if (!target) {
      target = this.db
        .prepare(
          'SELECT * FROM branches WHERE project_id = ? AND deleted_at IS NULL AND name = ?'
        )
        .get(projectId, DEFAULT_BRANCH_NAME) as BranchRow | undefined
    }
    if (!target) {
      const project = this.projectRow(projectId)
      const branch = ensureDefaultBranch(projectId, revision)
      if (project) {
        this.db
          .prepare(
            `INSERT INTO branches
             (id, project_id, name, color, head_revision, head_snapshot_id, base_revision, created_at, updated_at, deleted_at)
             VALUES (?, ?, ?, ?, ?, NULL, ?, ?, ?, NULL)`
          )
          .run(
            branch.id,
            projectId,
            branch.name,
            branch.color,
            revision,
            branch.baseRevision,
            branch.createdAt,
            branch.updatedAt
          )
      }
      return
    }
    this.db
      .prepare('UPDATE branches SET head_revision = ?, updated_at = ? WHERE id = ?')
      .run(revision, nowIso(), target.id)
  }

  async listCommits(projectId: string, options: CommitListOptions = {}): Promise<CommitRecord[]> {
    if (!this.projectRow(projectId)) throw new StoreNotFoundError('工程', projectId)
    const limit = Math.max(0, options.limit ?? HISTORY_LIMIT)
    const branchClause = options.branchId ? ' AND branch_id = ?' : ''
    const branchArg = options.branchId ? [options.branchId] : []
    if (!options.before) {
      const rows = this.db
        .prepare(
          `SELECT * FROM commits WHERE project_id = ?${branchClause}
           ORDER BY created_at DESC, id DESC LIMIT ?`
        )
        .all(projectId, ...branchArg, limit) as unknown as CommitRow[]
      return rows.map(toCommitRecord)
    }
    const cursor = this.db
      .prepare('SELECT created_at, id FROM commits WHERE id = ? AND project_id = ?')
      .get(options.before, projectId) as { created_at: string; id: string } | undefined
    if (!cursor) return []
    const rows = this.db
      .prepare(
        `SELECT * FROM commits WHERE project_id = ?${branchClause}
           AND (created_at < ? OR (created_at = ? AND id < ?))
         ORDER BY created_at DESC, id DESC LIMIT ?`
      )
      .all(
        projectId,
        ...branchArg,
        cursor.created_at,
        cursor.created_at,
        cursor.id,
        limit
      ) as unknown as CommitRow[]
    return rows.map(toCommitRecord)
  }

  async readCommit(projectId: string, commitId: string): Promise<CommitRecord> {
    const row = this.db
      .prepare('SELECT * FROM commits WHERE id = ? AND project_id = ?')
      .get(commitId, projectId) as CommitRow | undefined
    if (!row) throw new StoreNotFoundError('推送记录', commitId)
    return toCommitRecord(row)
  }

  private ensureBranchRows(projectId: string): BranchRow[] {
    let rows = this.db
      .prepare('SELECT * FROM branches WHERE project_id = ? AND deleted_at IS NULL ORDER BY created_at')
      .all(projectId) as unknown as BranchRow[]
    if (rows.length > 0) return rows
    const project = this.projectRow(projectId)
    if (!project) throw new StoreNotFoundError('工程', projectId)
    const branch = ensureDefaultBranch(projectId, project.revision)
    this.db
      .prepare(
        `INSERT INTO branches
         (id, project_id, name, color, head_revision, head_snapshot_id, base_revision, created_at, updated_at, deleted_at)
         VALUES (?, ?, ?, ?, ?, NULL, ?, ?, ?, NULL)`
      )
      .run(
        branch.id,
        projectId,
        branch.name,
        branch.color,
        branch.headRevision,
        branch.baseRevision,
        branch.createdAt,
        branch.updatedAt
      )
    rows = this.db
      .prepare('SELECT * FROM branches WHERE project_id = ? AND deleted_at IS NULL ORDER BY created_at')
      .all(projectId) as unknown as BranchRow[]
    return rows
  }

  async listBranches(projectId: string): Promise<HistoryBranch[]> {
    return this.ensureBranchRows(projectId).map(toBranch)
  }

  async createBranch(projectId: string, input: BranchInput): Promise<HistoryBranch> {
    const project = this.projectRow(projectId)
    if (!project) throw new StoreNotFoundError('工程', projectId)
    const rows = this.ensureBranchRows(projectId)
    const name = input.name.trim()
    if (!name) throw new Error('分支名称不能为空')
    if (rows.some((branch) => branch.name === name)) throw new Error(`分支「${name}」已存在`)
    const snapshot = await this.createSnapshot(projectId, `分支 ${name} 起点`, 'branch-base')
    const now = nowIso()
    const branch: HistoryBranch = {
      id: newId('brc'),
      projectId,
      name,
      color: input.color ?? branchColor(name),
      headRevision: project.revision,
      headSnapshotId: snapshot.id,
      baseRevision: project.revision,
      createdAt: now,
      updatedAt: now
    }
    this.db
      .prepare(
        `INSERT INTO branches
         (id, project_id, name, color, head_revision, head_snapshot_id, base_revision, created_at, updated_at, deleted_at)
         VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, NULL)`
      )
      .run(
        branch.id,
        projectId,
        branch.name,
        branch.color,
        branch.headRevision,
        branch.headSnapshotId ?? null,
        branch.baseRevision,
        branch.createdAt,
        branch.updatedAt
      )
    return branch
  }

  async updateBranch(projectId: string, branchId: string, patch: BranchPatch): Promise<HistoryBranch> {
    const rows = this.ensureBranchRows(projectId)
    const branch = rows.find((item) => item.id === branchId)
    if (!branch) throw new StoreNotFoundError('分支', branchId)
    const name = patch.name?.trim() ?? branch.name
    if (!name) throw new Error('分支名称不能为空')
    if (rows.some((item) => item.id !== branchId && item.name === name)) {
      throw new Error(`分支「${name}」已存在`)
    }
    const color = patch.color ?? branch.color
    const updatedAt = nowIso()
    this.db
      .prepare('UPDATE branches SET name = ?, color = ?, updated_at = ? WHERE id = ?')
      .run(name, color, updatedAt, branchId)
    return toBranch({ ...branch, name, color, updated_at: updatedAt })
  }

  async deleteBranch(projectId: string, branchId: string): Promise<void> {
    const rows = this.ensureBranchRows(projectId)
    const branch = rows.find((item) => item.id === branchId)
    if (!branch) throw new StoreNotFoundError('分支', branchId)
    if (branch.name === DEFAULT_BRANCH_NAME) throw new Error('默认分支不可删除')
    if (rows.length <= 1) throw new Error('至少保留一个分支')
    const deletedAt = nowIso()
    this.db
      .prepare('UPDATE branches SET deleted_at = ?, updated_at = ? WHERE id = ?')
      .run(deletedAt, deletedAt, branchId)
  }

  async switchBranch(projectId: string, branchId: string): Promise<CommitResult> {
    const project = await this.loadProject(projectId)
    const row = this.projectRow(projectId)
    if (!row) throw new StoreNotFoundError('工程', projectId)
    const rows = this.ensureBranchRows(projectId)
    const target = rows.find((branch) => branch.id === branchId)
    if (!target) throw new StoreNotFoundError('分支', branchId)
    const current =
      rows.find((branch) => branch.head_revision === project.revision) ??
      rows.find((branch) => branch.name === DEFAULT_BRANCH_NAME) ??
      target
    if (current.id === target.id) return { revision: project.revision, committedAt: nowIso() }

    const leaving = await this.createSnapshot(projectId, `离开分支 ${current.name}`, 'branch-base')
    this.db
      .prepare(
        'UPDATE branches SET head_snapshot_id = ?, head_revision = ?, updated_at = ? WHERE id = ?'
      )
      .run(leaving.id, project.revision, nowIso(), current.id)

    if (!target.head_snapshot_id) {
      const now = nowIso()
      this.transaction(() => {
        this.insertCommit(
          buildCommitRecord({
            projectId,
            revision: project.revision,
            createdAt: now,
            batch: {
              baseRevision: project.revision,
              puts: [],
              deletes: [],
              branchId: target.id,
              commit: { source: 'branch-switch', label: `切换到 ${target.name}` }
            }
          })
        )
        this.db
          .prepare('UPDATE branches SET head_revision = ?, updated_at = ? WHERE id = ?')
          .run(project.revision, now, target.id)
      })
      return { revision: project.revision, committedAt: now }
    }

    const restored = await this.readSnapshot(projectId, target.head_snapshot_id)
    const committedAt = nowIso()
    const revision = row.revision + 1
    this.transaction(() => {
      this.db.prepare('DELETE FROM entities WHERE project_id = ?').run(projectId)
      const insert = this.db.prepare(
        `INSERT INTO entities (project_id, kind, id, data_json, text_blob, revision, updated_at)
         VALUES (?, ?, ?, ?, ?, ?, ?)`
      )
      for (const [kind, collection] of Object.entries(ENTITY_KIND_TO_COLLECTION)) {
        const list = restored.entities[collection] as Array<{ id: string }>
        for (const entity of list) {
          const data = { ...entity, revision, updatedAt: committedAt }
          insert.run(
            projectId,
            kind,
            entity.id,
            JSON.stringify(data),
            deriveText(kind as EntityKind, data as Entity),
            revision,
            committedAt
          )
        }
      }
      this.db
        .prepare(
          `UPDATE projects SET name = ?, description = ?, cover_asset_id = ?, settings_json = ?,
             revision = ?, updated_at = ? WHERE id = ?`
        )
        .run(
          restored.name,
          restored.description,
          restored.coverAssetId ?? null,
          JSON.stringify(restored.settings),
          revision,
          committedAt,
          projectId
        )
      const next: Project = {
        ...restored,
        id: projectId,
        revision,
        updatedAt: committedAt,
        assetIndex: project.assetIndex
      }
      this.insertCommit(
        buildCommitRecord({
          projectId,
          revision,
          createdAt: committedAt,
          batch: {
            baseRevision: row.revision,
            puts: [],
            deletes: [],
            branchId: target.id,
            commit: {
              source: 'branch-switch',
              label: `切换到 ${target.name}`,
              changes: diffProject(project, next, next.settings)
            }
          }
        })
      )
      this.db
        .prepare('UPDATE branches SET head_revision = ?, updated_at = ? WHERE id = ?')
        .run(revision, committedAt, target.id)
      this.db.prepare('DELETE FROM search_caches WHERE project_id = ?').run(projectId)
    })
    return { revision, committedAt }
  }

  async readSearchCache(projectId: string): Promise<SearchCacheRecord | undefined> {
    const row = this.db
      .prepare('SELECT * FROM search_caches WHERE project_id = ?')
      .get(projectId) as SearchCacheRow | undefined
    return row ? toSearchCache(row) : undefined
  }

  async writeSearchCache(record: SearchCacheRecord): Promise<void> {
    this.db
      .prepare(
        `INSERT INTO search_caches (project_id, revision, doc_count, payload, updated_at)
         VALUES (?, ?, ?, ?, ?)
         ON CONFLICT(project_id) DO UPDATE SET
           revision = excluded.revision,
           doc_count = excluded.doc_count,
           payload = excluded.payload,
           updated_at = excluded.updated_at`
      )
      .run(record.projectId, record.revision, record.docCount, record.payload, record.updatedAt)
  }

  async deleteSearchCache(projectId: string): Promise<void> {
    this.db.prepare('DELETE FROM search_caches WHERE project_id = ?').run(projectId)
  }

  async listSnapshots(projectId: string): Promise<SnapshotMeta[]> {
    const rows = this.db
      .prepare(
        `SELECT id, project_id, kind, label, created_at, revision, size_bytes, entity_count, asset_hashes_json
         FROM snapshots WHERE project_id = ? ORDER BY created_at DESC`
      )
      .all(projectId) as unknown as SnapshotRow[]
    return rows.map(toSnapshotMeta)
  }

  async createSnapshot(
    projectId: string,
    label?: string,
    kind: SnapshotKind = 'manual'
  ): Promise<SnapshotMeta> {
    const project = await this.loadProject(projectId)
    const payload = gzipSync(encoder.encode(JSON.stringify(project)))
    const meta: SnapshotMeta = {
      id: newId('snap'),
      projectId,
      kind,
      ...(label ? { label } : {}),
      createdAt: nowIso(),
      revision: project.revision,
      sizeBytes: payload.byteLength,
      entityCount: countEntities(project),
      assetHashes: project.assetIndex.map((asset) => asset.sha256)
    }
    this.db
      .prepare(
        `INSERT INTO snapshots
         (id, project_id, kind, label, created_at, revision, size_bytes, entity_count, asset_hashes_json, payload)
         VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`
      )
      .run(
        meta.id,
        projectId,
        kind,
        meta.label ?? null,
        meta.createdAt,
        meta.revision,
        meta.sizeBytes,
        meta.entityCount,
        JSON.stringify(meta.assetHashes),
        payload
      )
    return meta
  }

  async readSnapshot(projectId: string, snapshotId: string): Promise<Project> {
    const row = this.db
      .prepare('SELECT project_id, payload FROM snapshots WHERE id = ?')
      .get(snapshotId) as SnapshotPayloadRow | undefined
    if (!row || row.project_id !== projectId) throw new StoreNotFoundError('快照', snapshotId)
    const raw = JSON.parse(decoder.decode(gunzipSync(row.payload)))
    return migrateProject(raw)
  }

  async restoreSnapshot(projectId: string, snapshotId: string): Promise<CommitResult> {
    const before = await this.loadProject(projectId)
    const restored = await this.readSnapshot(projectId, snapshotId)
    await this.createSnapshot(projectId, '回滚前自动备份', 'pre-restore')
    return this.transaction(() => {
      const row = this.projectRow(projectId)
      if (!row) throw new StoreNotFoundError('工程', projectId)
      const revision = row.revision + 1
      const committedAt = nowIso()
      this.db.prepare('DELETE FROM entities WHERE project_id = ?').run(projectId)
      const insert = this.db.prepare(
        `INSERT INTO entities (project_id, kind, id, data_json, text_blob, revision, updated_at)
         VALUES (?, ?, ?, ?, ?, ?, ?)`
      )
      for (const [kind, collection] of Object.entries(ENTITY_KIND_TO_COLLECTION)) {
        const list = restored.entities[collection] as Array<{ id: string }>
        for (const entity of list) {
          const data = { ...entity, revision, updatedAt: committedAt }
          insert.run(
            projectId,
            kind,
            entity.id,
            JSON.stringify(data),
            deriveText(kind as EntityKind, data as Entity),
            revision,
            committedAt
          )
        }
      }
      this.db
        .prepare(
          `UPDATE projects SET name = ?, description = ?, cover_asset_id = ?, settings_json = ?,
             revision = ?, updated_at = ? WHERE id = ?`
        )
        .run(
          restored.name,
          restored.description,
          restored.coverAssetId ?? null,
          JSON.stringify(restored.settings),
          revision,
          committedAt,
          projectId
        )
      const next: Project = {
        ...restored,
        id: projectId,
        revision,
        updatedAt: committedAt,
        assetIndex: before.assetIndex
      }
      this.insertCommit(
        buildCommitRecord({
          projectId,
          revision,
          createdAt: committedAt,
          batch: {
            baseRevision: row.revision,
            puts: [],
            deletes: [],
            commit: { source: 'snapshot-restore', changes: diffProject(before, next, next.settings) }
          }
        })
      )
      this.touchBranch(projectId, undefined, revision, row.revision)
      this.db.prepare('DELETE FROM search_caches WHERE project_id = ?').run(projectId)
      return { revision, committedAt }
    })
  }

  async putAsset(projectId: string, input: PutAssetInput): Promise<AssetMeta> {
    if (!this.projectRow(projectId)) throw new StoreNotFoundError('工程', projectId)
    const sha256 = await sha256Hex(input.bytes)
    const existing = this.db
      .prepare('SELECT * FROM assets WHERE project_id = ? AND sha256 = ?')
      .get(projectId, sha256) as unknown as AssetRow | undefined
    if (existing) return toAssetMeta(existing)

    const meta: AssetMeta = {
      id: newId('ast'),
      projectId,
      name: input.name,
      mime: input.mime,
      size: input.bytes.byteLength,
      sha256,
      ...(input.width ? { width: input.width } : {}),
      ...(input.height ? { height: input.height } : {}),
      createdAt: nowIso()
    }
    const relPath = this.relativeAssetPath(sha256)
    const file = this.assetFilePath(relPath)
    mkdirSync(dirname(file), { recursive: true })
    if (!existsSync(file)) writeFileSync(file, input.bytes)

    this.db
      .prepare(
        `INSERT INTO assets (id, project_id, name, mime, size, sha256, width, height, rel_path, created_at)
         VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`
      )
      .run(
        meta.id,
        projectId,
        meta.name,
        meta.mime,
        meta.size,
        meta.sha256,
        meta.width ?? null,
        meta.height ?? null,
        relPath,
        meta.createdAt
      )
    return meta
  }

  async getAssetUrl(projectId: string, assetId: string): Promise<string> {
    return `/api/projects/${projectId}/assets/${assetId}`
  }

  /** 读取资产元信息与二进制，供路由与导出使用。 */
  getAssetFile(projectId: string, assetId: string): { meta: AssetMeta; bytes: Uint8Array } | undefined {
    const row = this.db
      .prepare('SELECT * FROM assets WHERE project_id = ? AND id = ?')
      .get(projectId, assetId) as unknown as AssetRow | undefined
    if (!row) return undefined
    const file = this.assetFilePath(row.rel_path)
    if (!existsSync(file)) return { meta: toAssetMeta(row), bytes: new Uint8Array() }
    return { meta: toAssetMeta(row), bytes: new Uint8Array(readFileSync(file)) }
  }

  listAssetFiles(projectId: string): Array<{ meta: AssetMeta; bytes: Uint8Array }> {
    const rows = this.db
      .prepare('SELECT * FROM assets WHERE project_id = ? ORDER BY created_at')
      .all(projectId) as unknown as AssetRow[]
    const result: Array<{ meta: AssetMeta; bytes: Uint8Array }> = []
    for (const row of rows) {
      const file = this.assetFilePath(row.rel_path)
      if (!existsSync(file)) continue
      result.push({ meta: toAssetMeta(row), bytes: new Uint8Array(readFileSync(file)) })
    }
    return result
  }

  async deleteAsset(projectId: string, assetId: string): Promise<void> {
    const project = await this.loadProject(projectId)
    const refs = collectAssetReferences(project, assetId)
    if (refs.length > 0) throw new AssetInUseError(refs)
    const row = this.db
      .prepare('SELECT * FROM assets WHERE project_id = ? AND id = ?')
      .get(projectId, assetId) as unknown as AssetRow | undefined
    if (!row) throw new StoreNotFoundError('资产', assetId)
    this.db.prepare('DELETE FROM assets WHERE id = ?').run(assetId)
    this.cleanupAssetFile(row.rel_path)
  }

  async getUsage(): Promise<{ bytes: number; quota?: number }> {
    const row = this.db.prepare('SELECT COALESCE(SUM(size), 0) AS bytes FROM assets').get() as
      | { bytes: number }
      | undefined
    return { bytes: row?.bytes ?? 0 }
  }

  /** 导入完整工程（.oce / JSON），可选择覆盖同 ID 工程。 */
  async importProject(
    project: Project,
    assets: Array<{ meta: AssetMeta; bytes: Uint8Array }>,
    overwrite: boolean
  ): Promise<ProjectMeta> {
    const validated = ProjectSchema.parse(project)
    const existing = this.projectRow(validated.id)
    if (existing && !overwrite) {
      const error = new Error('工程已存在') as Error & { code?: string }
      error.code = 'project_exists'
      throw error
    }
    const oldAssets = existing
      ? (this.db
          .prepare('SELECT rel_path FROM assets WHERE project_id = ?')
          .all(validated.id) as Array<{ rel_path: string }>)
      : []
    for (const asset of assets) {
      const relPath = this.relativeAssetPath(asset.meta.sha256)
      const file = this.assetFilePath(relPath)
      mkdirSync(dirname(file), { recursive: true })
      if (!existsSync(file)) writeFileSync(file, asset.bytes)
    }
    this.transaction(() => {
      this.deleteProjectRows(validated.id)
      this.insertProject(validated)
      const insert = this.db.prepare(
        `INSERT INTO assets (id, project_id, name, mime, size, sha256, width, height, rel_path, created_at)
         VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`
      )
      for (const asset of validated.assetIndex) {
        insert.run(
          asset.id,
          validated.id,
          asset.name,
          asset.mime,
          asset.size,
          asset.sha256,
          asset.width ?? null,
          asset.height ?? null,
          this.relativeAssetPath(asset.sha256),
          asset.createdAt
        )
      }
    })
    for (const asset of oldAssets) this.cleanupAssetFile(asset.rel_path)
    return {
      id: validated.id,
      name: validated.name,
      description: validated.description,
      ...(validated.coverAssetId ? { coverAssetId: validated.coverAssetId } : {}),
      formatVersion: 1,
      revision: validated.revision,
      createdAt: validated.createdAt,
      updatedAt: validated.updatedAt,
      entityCount: countEntities(validated),
      ...(validated.deletedAt ? { deletedAt: validated.deletedAt } : {})
    }
  }

  database(): DatabaseSync {
    return this.db
  }

  reopen(db: DatabaseSync): void {
    this.db = db
  }

  close(): Promise<void> {
    this.db.close()
    return Promise.resolve()
  }
}
