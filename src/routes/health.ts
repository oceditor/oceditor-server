import type { FastifyInstance } from 'fastify'
import { API_VERSION, EXPORT_FORMATS, MAX_ASSET_BYTES, SERVER_NAME, SERVER_VERSION } from '../constants'
import type { ServerContext } from '../context'

export function registerHealthRoutes(app: FastifyInstance, ctx: ServerContext): void {
  app.get('/api/health', async () => ({
    status: 'ok' as const,
    version: SERVER_VERSION,
    dataDir: ctx.config.dataDir,
    uptime: Math.round((Date.now() - ctx.startedAt) / 1000)
  }))

  app.get('/api/info', async () => ({
    apiVersion: API_VERSION,
    name: SERVER_NAME,
    version: SERVER_VERSION,
    formats: [...EXPORT_FORMATS],
    maxAssetBytes: MAX_ASSET_BYTES
  }))

  app.get('/api/version', async () => ({
    name: SERVER_NAME,
    version: SERVER_VERSION,
    apiVersion: API_VERSION
  }))
}
