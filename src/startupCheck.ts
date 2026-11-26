import { inspectProject } from '@oceditor/core'
import type { ServerContext } from './context'

export interface StartupLogger {
  warn(obj: unknown, msg: string): void
  info(obj: unknown, msg: string): void
  error(obj: unknown, msg: string): void
}

/** 启动数秒后检查一次全部工程，仅记录日志，不自动修改数据。 */
export function scheduleStartupCheck(
  ctx: ServerContext,
  logger: StartupLogger,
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
          logger.warn(
            { projectId: meta.id, name: meta.name, issues: report.issues.length, safe: report.safeCount },
            '数据检查发现问题'
          )
        }
      }
      logger.info({ projects: projects.length, issueCount }, '启动数据检查完成')
    } catch (error) {
      logger.error({ error }, '启动数据检查失败')
    }
  }, delayMs)
  timer.unref?.()
  return timer
}
