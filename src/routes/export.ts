import type { FastifyInstance } from 'fastify'
import { basename } from 'node:path'
import { strToU8, zipSync } from 'fflate'
import {
  fromOce,
  markdownAssets,
  safeFileName,
  toHtml,
  toMarkdown,
  toOce,
  validateProject
} from '@oceditor/core'
import { EXPORT_FORMATS, type ExportFormat } from '../constants'
import type { ServerContext } from '../context'

function attachment(filename: string): string {
  const ascii = filename.replace(/[^\x20-\x7e]/g, '_').replace(/["\\]/g, '_')
  return `attachment; filename="${ascii}"; filename*=UTF-8''${encodeURIComponent(filename)}`
}

export function registerExportRoutes(app: FastifyInstance, ctx: ServerContext): void {
  app.get('/api/projects/:id/export', async (request, reply) => {
    const { id } = request.params as { id: string }
    const query = request.query as { format?: string }
    const format = (query.format ?? 'json') as ExportFormat
    if (!EXPORT_FORMATS.includes(format)) {
      return reply.code(400).send({ error: 'invalid_format', formats: [...EXPORT_FORMATS] })
    }
    const project = await ctx.store.loadProject(id)
    const baseName = safeFileName(project.name, 'oceditor-project')

    if (format === 'json') {
      return reply
        .header('Content-Type', 'application/json; charset=utf-8')
        .header('Content-Disposition', attachment(`${baseName}.json`))
        .send(JSON.stringify(project, null, 2))
    }

    if (format === 'html') {
      const assetUrls: Record<string, string> = {}
      for (const asset of project.assetIndex) {
        assetUrls[asset.id] = `/api/projects/${id}/assets/${asset.id}`
      }
      return reply
        .header('Content-Type', 'text/html; charset=utf-8')
        .header('Content-Disposition', attachment(`${baseName}.html`))
        .send(toHtml(project, { assetUrls }))
    }

    if (format === 'md') {
      const files: Record<string, Uint8Array> = {}
      for (const [path, content] of Object.entries(toMarkdown(project))) {
        files[path] = strToU8(content)
      }
      for (const asset of markdownAssets(project, ctx.store.listAssetFiles(id))) {
        files[asset.path] = asset.bytes
      }
      const archive = zipSync(files, { level: 6 })
      return reply
        .header('Content-Type', 'application/zip')
        .header('Content-Disposition', attachment(`${baseName}-markdown.zip`))
        .send(Buffer.from(archive))
    }

    const assets = ctx.store
      .listAssetFiles(id)
      .map((asset) => ({ path: `assets/${safeFileName(asset.meta.name, 'asset')}`, bytes: asset.bytes }))
    const archive = toOce(project, assets)
    return reply
      .header('Content-Type', 'application/zip')
      .header('Content-Disposition', attachment(`${baseName}.oce`))
      .send(Buffer.from(archive))
  })

  app.post('/api/projects/:id/import', async (request, reply) => {
    const { id } = request.params as { id: string }
    const overwrite = (request.query as { overwrite?: string }).overwrite === '1'
    const file = await request.file()
    if (!file) {
      return reply.code(400).send({ error: 'missing_file', message: '缺少 .oce 文件' })
    }
    const bytes = new Uint8Array(await file.toBuffer())
    let imported: ReturnType<typeof fromOce>
    try {
      imported = fromOce(bytes)
    } catch (error) {
      return reply.code(400).send({
        error: 'invalid_package',
        message: error instanceof Error ? error.message : '无法解析工程包'
      })
    }

    const project = overwrite ? { ...imported.project, id } : imported.project
    const checked = validateProject(project)
    if (!checked.ok || !checked.project) {
      return reply.code(400).send({ error: 'invalid_project', issues: checked.issues })
    }

    const assets = imported.project.assetIndex
      .map((meta) => {
        const wanted = safeFileName(meta.name, 'asset')
        const matched = imported.assets.find((asset) => {
          const name = basename(asset.path)
          return name === wanted || name.startsWith(`${wanted}.`)
        })
        return matched ? { meta, bytes: matched.bytes } : undefined
      })
      .filter((item): item is { meta: (typeof imported.project.assetIndex)[number]; bytes: Uint8Array } => item !== undefined)

    const meta = await ctx.store.importProject(checked.project, assets, overwrite)
    return reply.code(overwrite ? 200 : 201).send(meta)
  })
}
