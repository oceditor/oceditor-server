import type { FastifyInstance } from 'fastify'
import websocket from '@fastify/websocket'
import type { RawData, WebSocket } from 'ws'
import {
  MAX_WS_FRAME_BYTES,
  REPO_OPS,
  WS_PATH,
  WS_SUBPROTOCOL,
  decodeChunkFrame,
  isBinaryOp,
  isUploadOp,
  type ClientFrame,
  type ServerFrame,
  type ServerHello,
  type UploadOpName
} from '@oceditor/core'
import {
  API_VERSION,
  EXPORT_FORMATS,
  MAX_ASSET_BYTES,
  SERVER_VERSION
} from '../constants'
import type { ServerContext } from '../context'
import { isOriginAllowed } from '../security/cors'
import { tokenMatches } from '../security/token'
import { UploadCollector, sendBinary } from './binary'
import { mapError } from './errors'
import { createOpHandlers, type OpHandlers } from './ops'

const HANDSHAKE_TIMEOUT = 10_000
const IDLE_TIMEOUT = 60_000
const CLOSE_UNAUTHORIZED = 4401
const CLOSE_FORBIDDEN = 4403
const CLOSE_IDLE = 4408
const KNOWN_OPS = new Set<string>(REPO_OPS)

function toBuffer(data: RawData): Buffer {
  if (Buffer.isBuffer(data)) return data
  if (Array.isArray(data)) return Buffer.concat(data)
  return Buffer.from(data as ArrayBuffer)
}

interface PendingUpload {
  op: UploadOpName
  payload: unknown
  collector: UploadCollector
}

class Connection {
  private authed: boolean
  private closed = false
  private readonly uploads = new Map<string, PendingUpload>()
  private handshakeTimer: NodeJS.Timeout | null
  private idleTimer: NodeJS.Timeout | null = null

  constructor(
    private readonly socket: WebSocket,
    private readonly ctx: ServerContext,
    private readonly handlers: OpHandlers
  ) {
    this.authed = !ctx.config.token
    this.handshakeTimer = setTimeout(() => {
      if (!this.authed) this.close(CLOSE_UNAUTHORIZED, 'unauthorized')
    }, HANDSHAKE_TIMEOUT)
    this.handshakeTimer.unref?.()
    this.touch()

    socket.on('message', (data, isBinary) => this.onMessage(toBuffer(data), isBinary))
    socket.on('close', () => this.dispose())
    socket.on('error', () => this.dispose())
  }

  private hello(): ServerHello {
    return {
      status: 'ok',
      version: SERVER_VERSION,
      apiVersion: API_VERSION,
      dataDir: this.ctx.config.dataDir,
      uptime: Math.round((Date.now() - this.ctx.startedAt) / 1000),
      formats: [...EXPORT_FORMATS],
      maxAssetBytes: MAX_ASSET_BYTES,
      wsPath: WS_PATH
    }
  }

  private touch(): void {
    if (this.idleTimer) clearTimeout(this.idleTimer)
    this.idleTimer = setTimeout(() => this.close(CLOSE_IDLE, 'idle timeout'), IDLE_TIMEOUT)
    this.idleTimer.unref?.()
  }

  private send(frame: ServerFrame): void {
    if (this.closed) return
    if (this.socket.readyState !== 1) return
    this.socket.send(JSON.stringify(frame))
  }

  private sendError(id: string, error: unknown): void {
    const shaped =
      error !== null &&
      typeof error === 'object' &&
      typeof (error as { code?: unknown }).code === 'string' &&
      !(error instanceof Error)
        ? (error as { code: string; message?: string; details?: unknown })
        : mapError(error)
    this.send({
      v: 1,
      type: 'res',
      id,
      ok: false,
      error: {
        code: shaped.code,
        message: shaped.message ?? '请求失败',
        ...(shaped.details === undefined ? {} : { details: shaped.details })
      }
    })
  }

  private close(code: number, reason: string): void {
    if (this.closed) return
    this.closed = true
    this.clearTimers()
    this.uploads.clear()
    try {
      this.socket.close(code, reason)
    } catch {
      // 连接可能已断开
    }
  }

  private clearTimers(): void {
    if (this.handshakeTimer) clearTimeout(this.handshakeTimer)
    if (this.idleTimer) clearTimeout(this.idleTimer)
    this.handshakeTimer = null
    this.idleTimer = null
  }

  private dispose(): void {
    if (this.closed) return
    this.closed = true
    this.clearTimers()
    this.uploads.clear()
  }

  private onMessage(data: Buffer, isBinary: boolean): void {
    if (this.closed) return
    this.touch()
    if (isBinary) {
      this.onChunk(new Uint8Array(data))
      return
    }
    let frame: unknown
    try {
      frame = JSON.parse(data.toString('utf8'))
    } catch {
      this.sendError('', { code: 'invalid_frame', message: '无法解析帧' })
      return
    }
    void this.onFrame(frame)
  }

  private async onFrame(raw: unknown): Promise<void> {
    if (!raw || typeof raw !== 'object') {
      this.sendError('', { code: 'invalid_frame', message: '帧必须是对象' })
      return
    }
    const frame = raw as ClientFrame & { v?: number; type?: string }
    if (frame.v !== 1 || typeof frame.type !== 'string') {
      this.sendError('', { code: 'invalid_frame', message: '不支持的协议版本' })
      return
    }

    if (frame.type === 'ping') {
      this.send({ v: 1, type: 'pong', t: typeof frame.t === 'number' ? frame.t : 0 })
      return
    }

    if (frame.type === 'hello') {
      const expected = this.ctx.config.token
      if (expected && !tokenMatches(expected, frame.token ?? '')) {
        this.close(CLOSE_UNAUTHORIZED, 'unauthorized')
        return
      }
      this.authed = true
      if (this.handshakeTimer) clearTimeout(this.handshakeTimer)
      this.handshakeTimer = null
      this.send({ v: 1, type: 'hello-ack', server: this.hello() })
      return
    }

    if (!this.authed) {
      this.close(CLOSE_UNAUTHORIZED, 'unauthorized')
      return
    }

    switch (frame.type) {
      case 'req': {
        if (typeof frame.id !== 'string' || frame.id.length === 0) {
          this.sendError('', { code: 'invalid_frame', message: '缺少请求 id' })
          return
        }
        if (!KNOWN_OPS.has(frame.op)) {
          this.sendError(frame.id, { code: 'unknown_op', message: `未知操作：${String(frame.op)}` })
          return
        }
        void this.handleRequest(frame.id, frame.op, frame.payload)
        return
      }
      case 'upload-begin':
        this.beginUpload(frame.id, frame.op, frame.payload)
        return
      case 'upload-end':
        void this.finishUpload(frame.id, frame.size, frame.sha256)
        return
      case 'abort':
        if (typeof frame.id === 'string') this.uploads.delete(frame.id)
        return
      default:
        this.sendError('', {
          code: 'invalid_frame',
          message: `未知帧类型：${String((raw as { type?: unknown }).type)}`
        })
    }
  }

  private async handleRequest(id: string, op: string, payload: unknown): Promise<void> {
    try {
      if (isBinaryOp(op)) {
        const result = await this.handlers.binary(op, payload)
        this.send({ v: 1, type: 'stream-begin', id, meta: result.meta })
        await sendBinary(this.socket, id, result.bytes)
        this.send({ v: 1, type: 'stream-end', id, ok: true })
        return
      }
      const result = await this.handlers.call(op as Parameters<OpHandlers['call']>[0], payload)
      this.send({ v: 1, type: 'res', id, ok: true, payload: result ?? null })
    } catch (error) {
      this.sendError(id, error)
    }
  }

  private beginUpload(id: unknown, op: unknown, payload: unknown): void {
    if (typeof id !== 'string' || id.length === 0) {
      this.sendError('', { code: 'invalid_frame', message: '缺少上传 id' })
      return
    }
    if (typeof op !== 'string' || !isUploadOp(op)) {
      this.sendError(id, { code: 'invalid_op', message: `不支持的上传操作：${String(op)}` })
      return
    }
    if (this.uploads.has(id)) {
      this.sendError(id, { code: 'invalid_upload', message: '同一上传 id 重复开始' })
      return
    }
    const maxBytes = this.handlers.maxBytesFor(op)
    const size =
      payload && typeof payload === 'object' ? (payload as { size?: unknown }).size : undefined
    if (size !== undefined && (typeof size !== 'number' || size > maxBytes)) {
      this.sendError(id, {
        code: 'payload_too_large',
        message: `上传超过上限 ${maxBytes} 字节`
      })
      return
    }
    this.uploads.set(id, {
      op,
      payload,
      collector: new UploadCollector(maxBytes)
    })
    this.send({ v: 1, type: 'upload-ready', id })
  }

  private onChunk(data: Uint8Array): void {
    const decoded = decodeChunkFrame(data)
    if (!decoded) {
      this.sendError('', { code: 'invalid_frame', message: '非法的分片帧' })
      return
    }
    const upload = this.uploads.get(decoded.header.id)
    if (!upload) {
      this.sendError(decoded.header.id, { code: 'invalid_upload', message: '上传会话不存在' })
      return
    }
    try {
      upload.collector.push(decoded.header.seq, decoded.payload)
    } catch (error) {
      this.uploads.delete(decoded.header.id)
      this.sendError(decoded.header.id, error)
    }
  }

  private async finishUpload(id: unknown, size: unknown, sha256: unknown): Promise<void> {
    if (typeof id !== 'string') {
      this.sendError('', { code: 'invalid_frame', message: '缺少上传 id' })
      return
    }
    const upload = this.uploads.get(id)
    if (!upload) {
      this.sendError(id, { code: 'invalid_upload', message: '上传会话不存在' })
      return
    }
    this.uploads.delete(id)
    try {
      if (typeof size !== 'number' || typeof sha256 !== 'string') {
        this.sendError(id, { code: 'invalid_upload', message: '缺少上传大小或校验值' })
        return
      }
      const bytes = upload.collector.finish(size, sha256)
      const result = await this.handlers.upload(upload.op, upload.payload, bytes)
      this.send({ v: 1, type: 'res', id, ok: true, payload: result ?? null })
    } catch (error) {
      this.sendError(id, error)
    }
  }
}

/** 注册唯一的数据入口：`GET /ws/v1`（HTTP Upgrade）。 */
export async function registerRpcServer(
  app: FastifyInstance,
  ctx: ServerContext
): Promise<void> {
  await app.register(websocket, {
    options: {
      maxPayload: MAX_WS_FRAME_BYTES,
      handleProtocols: (protocols: Set<string>) =>
        protocols.has(WS_SUBPROTOCOL) ? WS_SUBPROTOCOL : false
    }
  })

  const handlers = createOpHandlers(ctx)

  app.get(WS_PATH, { websocket: true }, (socket, request) => {
    const origin = request.headers.origin
    if (origin !== undefined && !isOriginAllowed(origin, ctx.config)) {
      socket.close(CLOSE_FORBIDDEN, 'origin not allowed')
      return
    }
    new Connection(socket, ctx, handlers)
  })
}
