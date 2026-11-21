import type { FastifyInstance } from 'fastify'
import type { ServerContext } from '../context'

const DEFAULT_LIMIT = 50
const MAX_LIMIT = 200

export function registerHistoryRoutes(app: FastifyInstance, ctx: ServerContext): void {
  app.get('/api/projects/:id/history', async (request, reply) => {
    const { id } = request.params as { id: string }
    const query = request.query as { limit?: unknown; before?: unknown; branch?: unknown }
    let limit = DEFAULT_LIMIT
    if (query.limit !== undefined) {
      const parsed = Number(query.limit)
      if (!Number.isInteger(parsed) || parsed <= 0) {
        return reply.code(400).send({ error: 'invalid_request', message: 'limit 必须是正整数' })
      }
      limit = Math.min(parsed, MAX_LIMIT)
    }
    const before = typeof query.before === 'string' && query.before ? query.before : undefined
    const branchId = typeof query.branch === 'string' && query.branch ? query.branch : undefined
    const records = await ctx.store.listCommits(id, { limit, before, ...(branchId ? { branchId } : {}) })
    // 列表只返回摘要，明细按需拉取，避免一次返回大量 changes。
    return records.map(({ changes: _changes, ...rest }) => rest)
  })

  app.get('/api/projects/:id/history/:commitId', async (request) => {
    const { id, commitId } = request.params as { id: string; commitId: string }
    return ctx.store.readCommit(id, commitId)
  })
}
