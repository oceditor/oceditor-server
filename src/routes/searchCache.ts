import type { FastifyInstance } from 'fastify'
import { SearchCacheRecordSchema } from '@oceditor/core'
import type { ServerContext } from '../context'

export function registerSearchCacheRoutes(app: FastifyInstance, ctx: ServerContext): void {
  app.get('/api/projects/:id/search-cache', async (request, reply) => {
    const { id } = request.params as { id: string }
    const record = await ctx.store.readSearchCache(id)
    if (!record) return reply.code(404).send({ error: 'not_found' })
    return record
  })

  app.put('/api/projects/:id/search-cache', async (request, reply) => {
    const { id } = request.params as { id: string }
    const parsed = SearchCacheRecordSchema.safeParse(request.body)
    if (!parsed.success || parsed.data.projectId !== id) {
      return reply.code(400).send({
        error: 'invalid_search_cache',
        issues: parsed.success ? [] : parsed.error.issues
      })
    }
    await ctx.store.writeSearchCache(parsed.data)
    return reply.code(204).send()
  })
}
