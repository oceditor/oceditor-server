import type { FastifyInstance } from 'fastify'
import type { ServerContext } from '../context'

export function registerSnapshotRoutes(app: FastifyInstance, ctx: ServerContext): void {
  app.get('/api/projects/:id/snapshots', async (request) => {
    const { id } = request.params as { id: string }
    return ctx.store.listSnapshots(id)
  })

  app.get('/api/projects/:id/snapshots/:snapshotId', async (request) => {
    const { id, snapshotId } = request.params as { id: string; snapshotId: string }
    return ctx.store.readSnapshot(id, snapshotId)
  })

  app.post('/api/projects/:id/snapshots', async (request, reply) => {
    const { id } = request.params as { id: string }
    const body = (request.body ?? {}) as { label?: unknown }
    const label = typeof body.label === 'string' && body.label.trim() ? body.label.trim() : undefined
    const meta = await ctx.store.createSnapshot(id, label)
    return reply.code(201).send(meta)
  })

  app.post('/api/projects/:id/snapshots/:snapshotId/restore', async (request) => {
    const { id, snapshotId } = request.params as { id: string; snapshotId: string }
    return ctx.store.restoreSnapshot(id, snapshotId)
  })
}
