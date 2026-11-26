import { createHash } from 'node:crypto'
import type { WebSocket } from 'ws'
import { CHUNK_SIZE, encodeChunkFrame } from '@oceditor/core'
import { RpcFailure } from './errors'

/** 上传分片累计器：校验序号连续性、总大小与 sha256。 */
export class UploadCollector {
  private readonly chunks: Uint8Array[] = []
  private readonly hash = createHash('sha256')
  private readonly maxBytes: number
  private bytes = 0
  private expectedSeq = 0

  constructor(maxBytes: number) {
    this.maxBytes = maxBytes
  }

  get size(): number {
    return this.bytes
  }

  push(seq: number, chunk: Uint8Array): void {
    if (seq !== this.expectedSeq) {
      throw new RpcFailure('invalid_upload', `分片序号不连续（期望 ${this.expectedSeq}，收到 ${seq}）`)
    }
    this.expectedSeq += 1
    this.bytes += chunk.byteLength
    if (this.bytes > this.maxBytes) {
      throw new RpcFailure('payload_too_large', `上传超过上限 ${this.maxBytes} 字节`, {
        maxBytes: this.maxBytes
      })
    }
    this.hash.update(chunk)
    this.chunks.push(chunk)
  }

  finish(declaredSize: number, declaredSha: string): Uint8Array {
    if (declaredSize !== this.bytes) {
      throw new RpcFailure(
        'invalid_upload',
        `声明大小 ${declaredSize} 与实际接收 ${this.bytes} 不一致`
      )
    }
    const actual = this.hash.digest('hex')
    if (declaredSha && declaredSha.toLowerCase() !== actual) {
      throw new RpcFailure('invalid_upload', 'sha256 校验失败')
    }
    const merged = new Uint8Array(this.bytes)
    let offset = 0
    for (const chunk of this.chunks) {
      merged.set(chunk, offset)
      offset += chunk.byteLength
    }
    return merged
  }
}

const BACKPRESSURE_BYTES = 4 * 1024 * 1024

/** 按分片发送二进制载荷，`bufferedAmount` 过高时让出事件循环。 */
export function sendBinary(socket: WebSocket, id: string, bytes: Uint8Array): Promise<void> {
  return new Promise((resolve) => {
    let seq = 0
    let offset = 0
    const pump = (): void => {
      while (offset < bytes.byteLength) {
        if (socket.bufferedAmount > BACKPRESSURE_BYTES) {
          setTimeout(pump, 5)
          return
        }
        const end = Math.min(offset + CHUNK_SIZE, bytes.byteLength)
        socket.send(encodeChunkFrame({ id, seq }, bytes.subarray(offset, end)))
        seq += 1
        offset = end
      }
      resolve()
    }
    pump()
  })
}
