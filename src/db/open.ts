import { mkdirSync } from 'node:fs'
import { join } from 'node:path'
import type { DatabaseSync } from 'node:sqlite'
import { SCHEMA_SQL, SCHEMA_VERSION } from './schema'

function hasTable(db: DatabaseSync, table: string): boolean {
  const row = db
    .prepare("SELECT name FROM sqlite_master WHERE type = 'table' AND name = ?")
    .get(table) as { name?: string } | undefined
  return Boolean(row?.name)
}

function ensureColumn(db: DatabaseSync, table: string, column: string, ddl: string): void {
  if (!hasTable(db, table)) return
  const columns = db.prepare(`PRAGMA table_info(${table})`).all() as Array<{ name?: string }>
  if (!columns.some((item) => item.name === column)) {
    db.exec(`ALTER TABLE ${table} ADD COLUMN ${ddl}`)
  }
}

/** 打开（必要时创建）SQLite 数据库，使用 WAL 与强外键约束。 */
export function openDatabase(dataDir: string): DatabaseSync {
  mkdirSync(dataDir, { recursive: true })
  // 运行时取内置模块，避免静态 import 被打包器/测试运行器当作第三方包解析
  const sqlite = process.getBuiltinModule('node:sqlite') as typeof import('node:sqlite')
  const db = new sqlite.DatabaseSync(join(dataDir, 'oceditor.db'))
  // 旧库先补列，再执行包含索引的完整 schema，避免索引引用不存在的列。
  ensureColumn(db, 'projects', 'deleted_at', 'deleted_at TEXT')
  ensureColumn(db, 'commits', 'branch_id', 'branch_id TEXT')
  db.exec(SCHEMA_SQL)
  const row = db.prepare('PRAGMA user_version').get() as { user_version?: number } | undefined
  if ((row?.user_version ?? 0) < SCHEMA_VERSION) {
    // 结构升级全部为 CREATE TABLE/INDEX IF NOT EXISTS，可安全重复执行；
    // 后续破坏性变更在此按版本号分支处理。
    db.exec(`PRAGMA user_version = ${SCHEMA_VERSION}`)
  }
  return db
}
