import type { ServerConfig } from '../config'

const LOCAL_ORIGIN = /^https?:\/\/(localhost|127\.0\.0\.1|\[::1\])(:\d+)?$/
/** Electron 渲染层与打包后的本地页面。 */
const APP_ORIGIN = 'app://oceditor'

/**
 * 允许本机来源、Electron 的 app:// 来源、显式 allowOrigin 列表，以及通配 `*`。
 * 缺失 Origin 的请求来自非浏览器客户端（Node/测试），由调用方决定是否放行。
 */
export function isOriginAllowed(origin: string, config: ServerConfig): boolean {
  if (config.allowOrigins.includes('*')) return true
  if (config.allowOrigins.includes(origin)) return true
  if (origin === APP_ORIGIN) return true
  return LOCAL_ORIGIN.test(origin)
}
