import { AssetInUseError, RevisionConflictError, StoreNotFoundError, type RpcError } from '@oceditor/core'

/** 业务校验失败：携带稳定的错误码与可选细节，直接回报给客户端。 */
export class RpcFailure extends Error {
  readonly code: string
  readonly details?: unknown

  constructor(code: string, message: string, details?: unknown) {
    super(message)
    this.name = 'RpcFailure'
    this.code = code
    this.details = details
  }
}

export function fail(code: string, message: string, details?: unknown): never {
  throw new RpcFailure(code, message, details)
}

/** 把领域错误与未知异常统一映射为 RPC 错误体，语义与旧 HTTP 错误映射一致。 */
export function mapError(error: unknown): RpcError {
  if (error instanceof RevisionConflictError) {
    return {
      code: 'revision_conflict',
      message: '版本冲突：数据已被其他窗口修改',
      details: { expectedRevision: error.expected, currentRevision: error.actual }
    }
  }
  if (error instanceof AssetInUseError) {
    return {
      code: 'asset_in_use',
      message: '资产仍被引用，无法删除',
      details: { references: error.references }
    }
  }
  if (error instanceof StoreNotFoundError) {
    return { code: 'not_found', message: error.message }
  }
  if (error instanceof RpcFailure) {
    return {
      code: error.code,
      message: error.message,
      ...(error.details === undefined ? {} : { details: error.details })
    }
  }
  const code = (error as { code?: unknown }).code
  const message = error instanceof Error ? error.message : String(error)
  if (code === 'project_exists') {
    return { code: 'project_exists', message: '工程已存在' }
  }
  return { code: 'internal_error', message }
}
