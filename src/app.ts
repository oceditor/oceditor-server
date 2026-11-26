import { join } from 'node:path'
import type { DatabaseSync } from 'node:sqlite'
import Fastify, { type FastifyInstance } from 'fastify'
import type { ServerConfig } from './config'
import type { ServerContext } from './context'
import { openDatabase } from './db/open'
import { SqliteStore } from './db/SqliteStore'
import { BackupManager } from './services/backup'
import { registerRpcServer } from './rpc/server'
import { registerStaticSite } from './routes/staticSite'
import { scheduleStartupCheck } from './startupCheck'

export interface CreateServerOptions {
  config: ServerConfig
  db?: DatabaseSync
  logger?: boolean
}

export interface CreatedServer {
  app: FastifyInstance
  store: SqliteStore
  context: ServerContext
}

export async function createServer(options: CreateServerOptions): Promise<CreatedServer> {
  const { config } = options
  const db = options.db ?? openDatabase(config.dataDir)
  const store = new SqliteStore(db, config.dataDir)
  const backups = new BackupManager({
    dataDir: config.dataDir,
    backupDir: config.backupDir ?? join(config.dataDir, 'backups'),
    retain: config.backupRetain,
    getDb: () => store.database()
  })
  if (config.backup) backups.schedule(config.backupIntervalHours)
  const context: ServerContext = { config, store, backups, startedAt: Date.now() }
  const app = Fastify({ logger: options.logger ?? false })

  // 唯一的数据入口：WebSocket RPC。静态站点仅用于首屏页面加载。
  await registerRpcServer(app, context)
  await registerStaticSite(app, context)

  scheduleStartupCheck(context, app.log)

  app.setErrorHandler((error, _request, reply) => {
    app.log.error(error)
    return reply.code(500).send({ error: 'internal_error', message: '服务器内部错误' })
  })

  return { app, store, context }
}
