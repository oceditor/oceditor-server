import type { FastifyInstance } from 'fastify'
import fastifyStatic from '@fastify/static'
import type { ServerContext } from '../context'

/** 托管 webui 构建产物；未命中路由回退 index.html（HashRouter 兜底）。 */
export async function registerStaticSite(app: FastifyInstance, ctx: ServerContext): Promise<void> {
  if (!ctx.config.serveWebui) return
  await app.register(fastifyStatic, {
    root: ctx.config.serveWebui,
    prefix: '/',
    index: ['index.html']
  })
  app.setNotFoundHandler((request, reply) => {
    if (request.url.startsWith('/api/')) {
      return reply.code(404).send({ error: 'not_found', message: '接口不存在' })
    }
    if (request.method !== 'GET' && request.method !== 'HEAD') {
      return reply.code(404).send({ error: 'not_found', message: '资源不存在' })
    }
    return reply.type('text/html; charset=utf-8').sendFile('index.html')
  })
}
