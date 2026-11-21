import type { FastifyInstance } from 'fastify'
import { openDatabase } from '../db/open'
import type { ServerContext } from '../context'

export function registerBackupRoutes(app: FastifyInstance, ctx: ServerContext): void {
  app.get('/api/backups', async () => {
    return {
      enabled: ctx.config.backup,
      intervalHours: ctx.config.backupIntervalHours,
      retain: ctx.config.backupRetain,
      backups: ctx.backups.list()
    }
  })

  app.post('/api/backups', async (request, reply) => {
    const body = (request.body ?? {}) as { label?: string }
    const manifest = ctx.backups.create(body.label?.trim() || 'manual')
    return reply.code(201).send(manifest)
  })

  app.delete('/api/backups/:id', async (request, reply) => {
    const { id } = request.params as { id: string }
    ctx.backups.delete(id)
    return reply.code(204).send()
  })

  app.post('/api/backups/:id/restore', async (request, reply) => {
    const { id } = request.params as { id: string }
    let closed = false
    try {
      // 还原前先做一次快照，避免误还原后无法回退
      const preRestore = ctx.backups.create('pre-restore')
      await ctx.store.close()
      closed = true
      ctx.backups.applyRestore(id)
      return { restored: id, preRestore: preRestore.id }
    } catch (error) {
      const message = error instanceof Error ? error.message : String(error)
      return reply.code(500).send({ error: 'restore_failed', message })
    } finally {
      if (closed) {
        try {
          ctx.store.reopen(openDatabase(ctx.config.dataDir))
        } catch (error) {
          app.log.error(error)
        }
      }
    }
  })
}
