import type { ServerConfig } from '../config'

const LOCAL_ORIGIN = /^https?:\/\/(localhost|127\.0\.0\.1|\[::1\])(:\d+)?$/

/** 允许本机来源、显式 allowOrigin 列表，以及（仅在带 Token 时）通配。 */
export function isOriginAllowed(origin: string, config: ServerConfig): boolean {
  if (config.allowOrigins.includes('*') && config.token) return true
  if (config.allowOrigins.includes(origin)) return true
  return LOCAL_ORIGIN.test(origin)
}
