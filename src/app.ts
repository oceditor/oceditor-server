import { join } from 'node:path'
import type { DatabaseSync } from 'node:sqlite'
import Fastify, { type FastifyInstance } from 'fastify'
import cors from '@fastify/cors'
import multipart from '@fastify/multipart'
import { AssetInUseError, RevisionConflictError, StoreNotFoundError } from '@oceditor/core'
import type { ServerConfig } from './config'
import { MAX_IMPORT_BYTES } from './constants'
import type { ServerContext } from './context'
import { openDatabase } from './db/open'
import { SqliteStore } from './db/SqliteStore'
import { BackupManager } from './services/backup'
import { isOriginAllowed } from './security/cors'
import { bearerToken, tokenMatches } from './security/token'
import { registerAssetRoutes } from './routes/assets'
import { registerBackupRoutes } from './routes/backups'
import { registerBranchRoutes } from './routes/branches'
import { registerCommitRoutes } from './routes/commit'
import { registerExportRoutes } from './routes/export'
import { registerHealthRoutes } from './routes/health'
import { registerHistoryRoutes } from './routes/history'
import { registerMaintenanceRoutes } from './routes/maintenance'
import { registerProjectRoutes } from './routes/projects'
import { registerSearchCacheRoutes } from './routes/searchCache'
import { registerSnapshotRoutes } from './routes/snapshots'
import { registerStaticSite } from './routes/staticSite'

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
  const app = Fastify({ logger: options.logger ?? false, bodyLimit: MAX_IMPORT_BYTES })

  await app.register(cors, {
    origin(origin, callback) {
      if (!origin) return callback(null, true)
      callback(null, isOriginAllowed(origin, config))
    },
    methods: ['GET', 'POST', 'PATCH', 'PUT', 'DELETE', 'OPTIONS'],
    allowedHeaders: ['content-type', 'authorization', 'if-match'],
    exposedHeaders: ['etag', 'content-disposition'],
    maxAge: 600
  })

  await app.register(multipart, {
    limits: { fileSize: MAX_IMPORT_BYTES, files: 1 }
  })

  app.addHook('onRequest', async (request, reply) => {
    if (!config.token) return
    if (request.method === 'OPTIONS') return
    const path = request.url.split('?')[0] ?? ''
    if (!path.startsWith('/api/') || path === '/api/health') return
    const provided = bearerToken(request.headers.authorization)
    if (!tokenMatches(config.token, provided)) {
      await reply.code(401).send({ error: 'unauthorized', message: '缺少或错误的 Bearer Token' })
    }
  })

  registerHealthRoutes(app, context)
  registerProjectRoutes(app, context)
  registerCommitRoutes(app, context)
  registerAssetRoutes(app, context)
  registerSnapshotRoutes(app, context)
  registerHistoryRoutes(app, context)
  registerBranchRoutes(app, context)
  registerSearchCacheRoutes(app, context)
  registerMaintenanceRoutes(app, context)
  registerBackupRoutes(app, context)
  registerExportRoutes(app, context)
  await registerStaticSite(app, context)

  app.setErrorHandler((error, _request, reply) => {
    if (error instanceof RevisionConflictError) {
      return reply.code(409).send({
        error: 'revision_conflict',
        expectedRevision: error.expected,
        currentRevision: error.actual
      })
    }
    if (error instanceof AssetInUseError) {
      return reply.code(409).send({ error: 'asset_in_use', references: error.references })
    }
    if (error instanceof StoreNotFoundError) {
      return reply.code(404).send({ error: 'not_found', message: error.message })
    }
    const code = (error as { code?: string }).code
    const message = error instanceof Error ? error.message : String(error)
    if (code === 'project_exists') {
      return reply.code(409).send({ error: 'project_exists', message })
    }
    const statusCode = (error as { statusCode?: number }).statusCode ?? 500
    if (statusCode >= 500) app.log.error(error)
    return reply.code(statusCode).send({
      error: statusCode >= 500 ? 'internal_error' : 'bad_request',
      message
    })
  })

  return { app, store, context }
}
