import type { FastifyInstance } from 'fastify'
import { SettingsSchema, StoreNotFoundError, validateProject } from '@oceditor/core'
import type { ServerContext } from '../context'

interface CreateProjectBody {
  name?: unknown
  description?: unknown
  project?: unknown
}

interface PatchProjectBody {
  name?: unknown
  description?: unknown
  coverAssetId?: unknown
}

export function registerProjectRoutes(app: FastifyInstance, ctx: ServerContext): void {
  app.get('/api/projects', async (request) => {
    const trash = (request.query as { trash?: string }).trash
    return trash === '1' || trash === 'true'
      ? ctx.store.listTrashedProjects()
      : ctx.store.listProjects()
  })

  app.post('/api/projects', async (request, reply) => {
    const body = (request.body ?? {}) as CreateProjectBody

    if (body.project !== undefined) {
      const result = validateProject(body.project)
      if (!result.ok || !result.project) {
        return reply.code(400).send({ error: 'invalid_project', issues: result.issues })
      }
      try {
        await ctx.store.loadProject(result.project.id)
        return reply.code(409).send({ error: 'project_exists', id: result.project.id })
      } catch (error) {
        if (!(error instanceof StoreNotFoundError)) throw error
      }
      const meta = await ctx.store.importProject(result.project, [], false)
      return reply.code(201).send(meta)
    }

    if (typeof body.name !== 'string' || body.name.trim().length === 0) {
      return reply.code(400).send({ error: 'invalid_request', message: 'name 不能为空' })
    }
    const meta = await ctx.store.createProject({
      name: body.name.trim(),
      ...(typeof body.description === 'string' ? { description: body.description } : {})
    })
    return reply.code(201).send(meta)
  })

  app.get('/api/projects/:id', async (request) => {
    const { id } = request.params as { id: string }
    return ctx.store.loadProject(id)
  })

  app.patch('/api/projects/:id', async (request, reply) => {
    const { id } = request.params as { id: string }
    const ifMatch = request.headers['if-match']
    if (!ifMatch) {
      return reply.code(428).send({ error: 'precondition_required', message: '缺少 If-Match 版本号' })
    }
    const revision = Number(String(ifMatch).replace(/"/g, '').trim())
    if (!Number.isInteger(revision) || revision < 0) {
      return reply.code(400).send({ error: 'invalid_request', message: 'If-Match 必须是整数版本号' })
    }
    const body = (request.body ?? {}) as PatchProjectBody
    const result = ctx.store.patchProject(
      id,
      {
        ...(typeof body.name === 'string' && body.name.trim() ? { name: body.name.trim() } : {}),
        ...(typeof body.description === 'string' ? { description: body.description } : {}),
        ...(typeof body.coverAssetId === 'string' || body.coverAssetId === null
          ? { coverAssetId: body.coverAssetId }
          : {})
      },
      revision
    )
    return result
  })

  app.patch('/api/projects/:id/settings', async (request, reply) => {
    const { id } = request.params as { id: string }
    const body = (request.body ?? {}) as { settings?: unknown; baseRevision?: unknown }
    const parsed = SettingsSchema.partial().safeParse(body.settings)
    if (!parsed.success) {
      return reply.code(400).send({ error: 'invalid_settings', issues: parsed.error.issues })
    }
    const headerRevision = request.headers['if-match']
    const rawRevision = body.baseRevision ?? (headerRevision ? String(headerRevision).replace(/"/g, '') : undefined)
    const baseRevision = rawRevision === undefined ? undefined : Number(rawRevision)
    if (baseRevision !== undefined && (!Number.isInteger(baseRevision) || baseRevision < 0)) {
      return reply.code(400).send({ error: 'invalid_request', message: 'baseRevision 必须是整数' })
    }
    return ctx.store.updateSettings(
      id,
      parsed.data,
      baseRevision === undefined ? undefined : baseRevision
    )
  })

  app.post('/api/projects/:id/restore', async (request, reply) => {
    const { id } = request.params as { id: string }
    await ctx.store.restoreProject(id)
    return reply.code(204).send()
  })

  app.delete('/api/projects/:id', async (request, reply) => {
    const { id } = request.params as { id: string }
    const query = request.query as { confirm?: string; purge?: string }
    const confirm = query.confirm
    const project = await ctx.store.loadProject(id)
    if (!confirm || confirm !== project.name) {
      return reply.code(400).send({
        error: 'confirm_required',
        message: `请使用 ?confirm=<工程名> 确认删除，当前工程名为「${project.name}」`
      })
    }
    if (query.purge === '1' || query.purge === 'true') {
      await ctx.store.purgeProject(id)
    } else {
      await ctx.store.deleteProject(id)
    }
    return reply.code(204).send()
  })
}
