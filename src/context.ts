import type { ServerConfig } from './config'
import type { SqliteStore } from './db/SqliteStore'
import type { BackupManager } from './services/backup'

export interface ServerContext {
  config: ServerConfig
  store: SqliteStore
  backups: BackupManager
  startedAt: number
}
