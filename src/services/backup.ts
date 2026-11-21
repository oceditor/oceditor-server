import { createHash } from 'node:crypto'
import {
  copyFileSync,
  existsSync,
  mkdirSync,
  readFileSync,
  readdirSync,
  rmSync,
  statSync,
  writeFileSync
} from 'node:fs'
import { join } from 'node:path'
import type { DatabaseSync } from 'node:sqlite'

/** 与 openDatabase 中的文件名保持一致。 */
const DB_FILE = 'oceditor.db'

export interface BackupManifest {
  id: string
  createdAt: string
  label: string
  database: string
  databaseSize: number
  assetCount: number
  /** 资产文件名 -> sha256，还原时从内容寻址缓存取回。 */
  assets: Record<string, string>
}

export interface BackupManagerOptions {
  dataDir: string
  backupDir: string
  retain: number
  getDb: () => DatabaseSync
}

function stamp(): string {
  return new Date().toISOString().replace(/[:.]/g, '-')
}

function sha256(filePath: string): string {
  return createHash('sha256').update(readFileSync(filePath)).digest('hex')
}

/**
 * 在数据源机器上管理 SQLite + 资产的定时备份。
 * 资产按内容寻址存放于 _assets 缓存，多个备份共享同一份文件。
 */
export class BackupManager {
  private readonly dataDir: string
  private readonly backupDir: string
  private readonly retain: number
  private readonly getDb: () => DatabaseSync
  private timer: NodeJS.Timeout | null = null

  constructor(options: BackupManagerOptions) {
    this.dataDir = options.dataDir
    this.backupDir = options.backupDir
    this.retain = Math.max(1, options.retain)
    this.getDb = options.getDb
    mkdirSync(this.backupDir, { recursive: true })
  }

  private cacheDir(): string {
    const dir = join(this.backupDir, '_assets')
    mkdirSync(dir, { recursive: true })
    return dir
  }

  list(): BackupManifest[] {
    if (!existsSync(this.backupDir)) return []
    return readdirSync(this.backupDir, { withFileTypes: true })
      .filter((entry) => entry.isDirectory() && !entry.name.startsWith('_'))
      .map((entry) => {
        const manifestPath = join(this.backupDir, entry.name, 'manifest.json')
        if (!existsSync(manifestPath)) return null
        try {
          return JSON.parse(readFileSync(manifestPath, 'utf8')) as BackupManifest
        } catch {
          return null
        }
      })
      .filter((manifest): manifest is BackupManifest => manifest !== null)
      .sort((a, b) => b.createdAt.localeCompare(a.createdAt))
  }

  create(label = 'auto'): BackupManifest {
    const id = `${stamp()}-${Math.random().toString(36).slice(2, 6)}`
    const dir = join(this.backupDir, id)
    mkdirSync(dir, { recursive: true })
    const database = DB_FILE
    const dbPath = join(dir, database)
    const escaped = dbPath.replace(/'/g, "''")
    this.getDb().exec(`VACUUM INTO '${escaped}'`)

    const assets: Record<string, string> = {}
    const assetDir = join(this.dataDir, 'assets')
    const cacheDir = this.cacheDir()
    if (existsSync(assetDir)) {
      for (const entry of readdirSync(assetDir, { withFileTypes: true })) {
        if (!entry.isFile()) continue
        const source = join(assetDir, entry.name)
        const hash = sha256(source)
        const cached = join(cacheDir, hash)
        if (!existsSync(cached)) copyFileSync(source, cached)
        assets[entry.name] = hash
      }
    }

    const manifest: BackupManifest = {
      id,
      createdAt: new Date().toISOString(),
      label,
      database,
      databaseSize: statSync(dbPath).size,
      assetCount: Object.keys(assets).length,
      assets
    }
    writeFileSync(join(dir, 'manifest.json'), JSON.stringify(manifest, null, 2))
    this.prune()
    return manifest
  }

  /** 还原前调用：确保数据库已关闭。 */
  applyRestore(id: string): BackupManifest {
    const manifest = this.list().find((item) => item.id === id)
    if (!manifest) throw new Error(`备份不存在：${id}`)
    const source = join(this.backupDir, id, manifest.database)
    if (!existsSync(source)) throw new Error(`备份文件缺失：${id}`)

    // 数据库已关闭：先清理 WAL/SHM，避免旧日志在还原后的库上重放。
    const target = join(this.dataDir, DB_FILE)
    rmSync(`${target}-wal`, { force: true })
    rmSync(`${target}-shm`, { force: true })
    copyFileSync(source, target)

    const assetDir = join(this.dataDir, 'assets')
    rmSync(assetDir, { recursive: true, force: true })
    mkdirSync(assetDir, { recursive: true })
    const cacheDir = this.cacheDir()
    for (const [name, hash] of Object.entries(manifest.assets)) {
      const cached = join(cacheDir, hash)
      if (!existsSync(cached)) continue
      copyFileSync(cached, join(assetDir, name))
    }
    return manifest
  }

  delete(id: string): void {
    if (!/^[A-Za-z0-9._-]+$/.test(id)) throw new Error('非法的备份 ID')
    rmSync(join(this.backupDir, id), { recursive: true, force: true })
  }

  /** 只清理自动备份；手动与 pre-restore 备份不会被自动删除。 */
  prune(): void {
    const auto = this.list().filter(
      (item) => item.label === 'auto' || item.label === 'scheduled'
    )
    for (const item of auto.slice(this.retain)) {
      this.delete(item.id)
    }
  }

  schedule(intervalHours: number): void {
    if (this.timer) clearInterval(this.timer)
    const interval = Math.max(1, intervalHours) * 60 * 60 * 1000
    this.timer = setInterval(() => {
      try {
        this.create('scheduled')
      } catch {
        // 定时备份失败时等待下一轮
      }
    }, interval)
    this.timer.unref?.()
  }

  stop(): void {
    if (this.timer) clearInterval(this.timer)
    this.timer = null
  }
}
