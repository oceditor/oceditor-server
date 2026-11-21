import type { FastifyInstance } from 'fastify'
import { BranchInputSchema, BranchPatchSchema } from '@oceditor/core'
import type { ServerContext } from '../context'

export function registerBranchRoutes(app: FastifyInstance, ctx: ServerContext): void {
  app.get('/api/projects/:id/branches', async (request) => {
    const { id } = request.params as { id: string }
    return ctx.store.listBranches(id)
  })

  app.post('/api/projects/:id/branches', async (request, reply) => {
    const { id } = request.params as { id: string }
    const parsed = BranchInputSchema.safeParse(request.body)
    if (!parsed.success) {
      return reply.code(400).send({ error: 'invalid_branch', issues: parsed.error.issues })
    }
    const branch = await ctx.store.createBranch(id, parsed.data)
    return reply.code(201).send(branch)
  })

  app.patch('/api/projects/:id/branches/:branchId', async (request, reply) => {
    const { id, branchId } = request.params as { id: string; branchId: string }
    const parsed = BranchPatchSchema.safeParse(request.body)
    if (!parsed.success) {
      return reply.code(400).send({ error: 'invalid_branch', issues: parsed.error.issues })
    }
    return ctx.store.updateBranch(id, branchId, parsed.data)
  })

  app.delete('/api/projects/:id/branches/:branchId', async (request, reply) => {
    const { id, branchId } = request.params as { id: string; branchId: string }
    await ctx.store.deleteBranch(id, branchId)
    return reply.code(204).send()
  })

  app.post('/api/projects/:id/branches/:branchId/switch', async (request) => {
    const { id, branchId } = request.params as { id: string; branchId: string }
    return ctx.store.switchBranch(id, branchId)
  })
}
