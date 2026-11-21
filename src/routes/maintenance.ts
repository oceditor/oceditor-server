import type { FastifyInstance } from 'fastify'
import {
  ENTITY_KIND_TO_COLLECTION,
  inspectProject,
  repairProject,
  type Entity,
  type EntityKind,
  type Project
} from '@oceditor/core'
import type { ServerContext } from '../context'

function entityPuts(project: Project): Array<{ kind: EntityKind; entity: Entity }> {
  const puts: Array<{ kind: EntityKind; entity: Entity }> = []
  for (const [kind, collection] of Object.entries(ENTITY_KIND_TO_COLLECTION) as Array<
    [EntityKind, keyof Project['entities']]
  >) {
    for (const entity of project.entities[collection] as Entity[]) {
      puts.push({ kind, entity })
    }
  }
  return puts
}

/** 启动数秒后检查一次全部工程，仅记录日志，不自动修改数据。 */
export function scheduleStartupCheck(
  app: FastifyInstance,
  ctx: ServerContext,
  delayMs = 4000
): NodeJS.Timeout {
  const timer = setTimeout(async () => {
    try {
      const projects = await ctx.store.listProjects()
      let issueCount = 0
      for (const meta of projects) {
        const project = await ctx.store.loadProject(meta.id)
        const report = inspectProject(project)
        if (report.issues.length > 0) {
          issueCount += report.issues.length
          app.log.warn(
            { projectId: meta.id, name: meta.name, issues: report.issues.length, safe: report.safeCount },
            '数据检查发现问题'
          )
        }
      }
      app.log.info({ projects: projects.length, issueCount }, '启动数据检查完成')
    } catch (error) {
      app.log.error({ error }, '启动数据检查失败')
    }
  }, delayMs)
  timer.unref?.()
  return timer
}

export function registerMaintenanceRoutes(app: FastifyInstance, ctx: ServerContext): void {
  scheduleStartupCheck(app, ctx)
  app.get('/api/maintenance/report', async (request) => {
    const query = request.query as { projectId?: string }
    if (query.projectId) {
      const project = await ctx.store.loadProject(query.projectId)
      return { projectId: query.projectId, ...inspectProject(project) }
    }
    const projects = await ctx.store.listProjects()
    const reports = []
    for (const meta of projects) {
      const project = await ctx.store.loadProject(meta.id)
      const report = inspectProject(project)
      reports.push({ projectId: meta.id, name: meta.name, ...report })
    }
    const issueCount = reports.reduce((sum, item) => sum + item.issues.length, 0)
    return { issueCount, reports }
  })

  app.post('/api/maintenance/repair', async (request, reply) => {
    const body = request.body as { projectId?: string; safeOnly?: boolean }
    if (!body?.projectId) {
      return reply.code(400).send({ error: 'invalid_repair', message: '缺少 projectId' })
    }
    const project = await ctx.store.loadProject(body.projectId)
    const result = repairProject(project, body.safeOnly !== false)
    let revision = project.revision
    if (result.fixed > 0) {
      const commit = await ctx.store.commit(body.projectId, {
        baseRevision: project.revision,
        puts: entityPuts(result.project),
        deletes: [],
        commit: { source: 'repair', changes: [] }
      })
      revision = commit.revision
    }
    return {
      projectId: body.projectId,
      fixed: result.fixed,
      remaining: result.remaining,
      revision,
      report: result.report
    }
  })
}
