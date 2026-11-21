import type { FastifyInstance } from 'fastify'
import { CommitInputSchema, SettingsSchema } from '@oceditor/core'
import type { CommitBatch, EntityDelete, EntityPut } from '@oceditor/core'
import type { ServerContext } from '../context'
import { parseEntityKind, validateEntity } from '../validation'

interface CommitBody {
  baseRevision?: unknown
  puts?: unknown
  deletes?: unknown
  settings?: unknown
  project?: unknown
  commit?: unknown
  branchId?: unknown
}

export function registerCommitRoutes(app: FastifyInstance, ctx: ServerContext): void {
  app.post('/api/projects/:id/commit', async (request, reply) => {
    const { id } = request.params as { id: string }
    const body = (request.body ?? {}) as CommitBody

    if (typeof body.baseRevision !== 'number' || !Number.isInteger(body.baseRevision)) {
      return reply.code(400).send({ error: 'invalid_request', message: 'baseRevision 必须是整数' })
    }
    if (!Array.isArray(body.puts) || !Array.isArray(body.deletes)) {
      return reply.code(400).send({ error: 'invalid_request', message: 'puts 与 deletes 必须是数组' })
    }

    const puts: EntityPut[] = []
    for (const raw of body.puts) {
      if (!raw || typeof raw !== 'object') {
        return reply.code(400).send({ error: 'invalid_request', message: 'put 项必须是对象' })
      }
      const item = raw as { kind?: unknown; entity?: unknown }
      const kind = parseEntityKind(item.kind)
      if (!kind) {
        return reply.code(400).send({ error: 'invalid_kind', kind: item.kind })
      }
      const parsed = validateEntity(kind, item.entity)
      if (!parsed.ok) {
        return reply.code(400).send({ error: 'invalid_entity', issues: parsed.issues })
      }
      puts.push({ kind, entity: parsed.entity as EntityPut['entity'] })
    }

    const deletes: EntityDelete[] = []
    for (const raw of body.deletes) {
      if (!raw || typeof raw !== 'object') {
        return reply.code(400).send({ error: 'invalid_request', message: 'delete 项必须是对象' })
      }
      const item = raw as { kind?: unknown; id?: unknown }
      const kind = parseEntityKind(item.kind)
      if (!kind || typeof item.id !== 'string') {
        return reply.code(400).send({ error: 'invalid_delete', kind: item.kind, id: item.id })
      }
      deletes.push({ kind, id: item.id })
    }

    const batch: CommitBatch = { baseRevision: body.baseRevision, puts, deletes }

    if (body.settings !== undefined) {
      const parsed = SettingsSchema.partial().safeParse(body.settings)
      if (!parsed.success) {
        return reply.code(400).send({ error: 'invalid_settings', issues: parsed.error.issues })
      }
      batch.settings = parsed.data
    }

    if (body.project !== undefined) {
      if (!body.project || typeof body.project !== 'object') {
        return reply.code(400).send({ error: 'invalid_request', message: 'project 必须是对象' })
      }
      const patch = body.project as { name?: unknown; description?: unknown; coverAssetId?: unknown }
      if (patch.name !== undefined && typeof patch.name !== 'string') {
        return reply.code(400).send({ error: 'invalid_project', message: 'name 必须是字符串' })
      }
      if (patch.description !== undefined && typeof patch.description !== 'string') {
        return reply.code(400).send({ error: 'invalid_project', message: 'description 必须是字符串' })
      }
      if (
        patch.coverAssetId !== undefined &&
        patch.coverAssetId !== null &&
        typeof patch.coverAssetId !== 'string'
      ) {
        return reply.code(400).send({ error: 'invalid_project', message: 'coverAssetId 必须是字符串或 null' })
      }
      batch.project = {
        ...(patch.name !== undefined ? { name: patch.name } : {}),
        ...(patch.description !== undefined ? { description: patch.description } : {}),
        ...(patch.coverAssetId !== undefined ? { coverAssetId: patch.coverAssetId } : {})
      }
    }

    if (body.commit !== undefined) {
      const parsed = CommitInputSchema.safeParse(body.commit)
      if (!parsed.success) {
        return reply.code(400).send({ error: 'invalid_commit_meta', issues: parsed.error.issues })
      }
      batch.commit = parsed.data
      if (parsed.data.branchId) batch.branchId = parsed.data.branchId
    }
    if (typeof body.branchId === 'string' && body.branchId) batch.branchId = body.branchId

    return ctx.store.commit(id, batch)
  })
}
