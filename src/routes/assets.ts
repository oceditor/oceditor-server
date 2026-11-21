import type { FastifyInstance } from 'fastify'
import { ALLOWED_ASSET_MIME, MAX_ASSET_BYTES } from '../constants'
import type { ServerContext } from '../context'

export function registerAssetRoutes(app: FastifyInstance, ctx: ServerContext): void {
  app.post('/api/projects/:id/assets', async (request, reply) => {
    const { id } = request.params as { id: string }
    const file = await request.file()
    if (!file) {
      return reply.code(400).send({ error: 'missing_file', message: '缺少上传文件字段' })
    }
    const mime = file.mimetype || 'application/octet-stream'
    if (!ALLOWED_ASSET_MIME.has(mime)) {
      return reply.code(415).send({ error: 'unsupported_media_type', mime })
    }
    const bytes = await file.toBuffer()
    const truncated = (file as { truncated?: boolean }).truncated === true
    if (truncated || bytes.byteLength > MAX_ASSET_BYTES) {
      return reply.code(413).send({ error: 'asset_too_large', maxBytes: MAX_ASSET_BYTES })
    }
    const meta = await ctx.store.putAsset(id, {
      name: file.filename || 'asset',
      mime,
      bytes
    })
    return reply.code(201).send(meta)
  })

  app.get('/api/projects/:id/assets/:assetId', async (request, reply) => {
    const { id, assetId } = request.params as { id: string; assetId: string }
    const found = ctx.store.getAssetFile(id, assetId)
    if (!found) {
      return reply.code(404).send({ error: 'not_found', message: '资产不存在' })
    }
    const etag = `"${found.meta.sha256}"`
    if (request.headers['if-none-match'] === etag) {
      return reply.code(304).send()
    }
    return reply
      .header('Content-Type', found.meta.mime)
      .header('ETag', etag)
      .header('Cache-Control', 'public, max-age=31536000, immutable')
      .send(Buffer.from(found.bytes))
  })

  app.delete('/api/projects/:id/assets/:assetId', async (request, reply) => {
    const { id, assetId } = request.params as { id: string; assetId: string }
    await ctx.store.deleteAsset(id, assetId)
    return reply.code(204).send()
  })
}
