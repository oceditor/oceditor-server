import { homedir } from 'node:os'
import { existsSync, statSync } from 'node:fs'
import { join, resolve } from 'node:path'

export interface ServerConfig {
  host: string
  port: number
  dataDir: string
  token?: string
  allowOrigins: string[]
  serveWebui?: string
  backup: boolean
  backupDir?: string
  backupIntervalHours: number
  backupRetain: number
  logLevel: string
}

export const DEFAULT_HOST = '127.0.0.1'
export const DEFAULT_PORT = 4318

export class ConfigError extends Error {}

export function defaultDataDir(): string {
  const base =
    process.env.LOCALAPPDATA ||
    process.env.XDG_DATA_HOME ||
    join(homedir(), '.local', 'share')
  return join(base, 'OCEditor', 'server-data')
}

export function isLoopbackHost(host: string): boolean {
  return host === '127.0.0.1' || host === 'localhost' || host === '::1'
}

export function parseConfig(argv: string[]): ServerConfig {
  const config: ServerConfig = {
    host: DEFAULT_HOST,
    port: DEFAULT_PORT,
    dataDir: defaultDataDir(),
    allowOrigins: [],
    backup: true,
    backupIntervalHours: 24,
    backupRetain: 7,
    logLevel: 'info'
  }

  for (let index = 0; index < argv.length; index += 1) {
    const raw = argv[index]
    if (!raw) continue
    const eq = raw.indexOf('=')
    const flag = eq >= 0 ? raw.slice(0, eq) : raw
    const inlineValue = eq >= 0 ? raw.slice(eq + 1) : undefined
    const takeValue = (): string => {
      if (inlineValue !== undefined) return inlineValue
      const next = argv[index + 1]
      if (next === undefined) throw new ConfigError(`参数 ${flag} 缺少取值`)
      index += 1
      return next
    }

    switch (flag) {
      case '--host':
        config.host = takeValue()
        break
      case '--port': {
        const value = Number(takeValue())
        if (!Number.isInteger(value) || value < 0 || value > 65535) {
          throw new ConfigError('--port 必须是 0~65535 之间的整数')
        }
        config.port = value
        break
      }
      case '--data-dir':
        config.dataDir = takeValue()
        break
      case '--token':
        config.token = takeValue()
        break
      case '--allow-origin':
        config.allowOrigins.push(takeValue())
        break
      case '--serve-webui': {
        const dir = resolve(takeValue())
        if (!existsSync(dir) || !statSync(dir).isDirectory()) {
          throw new ConfigError(`--serve-webui 目录不存在：${dir}`)
        }
        config.serveWebui = dir
        break
      }
      case '--no-backup':
        config.backup = false
        break
      case '--backup-dir':
        config.backupDir = resolve(takeValue())
        break
      case '--backup-interval-hours': {
        const value = Number(takeValue())
        if (!Number.isFinite(value) || value <= 0) {
          throw new ConfigError('--backup-interval-hours 必须是正数')
        }
        config.backupIntervalHours = value
        break
      }
      case '--backup-retain': {
        const value = Number(takeValue())
        if (!Number.isInteger(value) || value < 1) {
          throw new ConfigError('--backup-retain 必须是正整数')
        }
        config.backupRetain = value
        break
      }
      case '--log-level':
        config.logLevel = takeValue()
        break
      case '--help':
      case '-h':
        throw new ConfigError(usage())
      default:
        throw new ConfigError(`未知参数：${flag}\n\n${usage()}`)
    }
  }

  if (!isLoopbackHost(config.host) && !config.token) {
    throw new ConfigError(
      `监听非回环地址（${config.host}）时必须提供 --token，否则拒绝启动。`
    )
  }
  if (config.allowOrigins.includes('*') && !config.token) {
    throw new ConfigError('--allow-origin * 仅在同时提供 --token 时允许。')
  }

  return config
}

export function usage(): string {
  return [
    'oceditor-server [--host 127.0.0.1] [--port 4318] [--data-dir <path>]',
    '                [--token <secret>] [--allow-origin <origin>]...',
    '                [--serve-webui <distDir>] [--no-backup] [--log-level info]',
    '                [--backup-dir <path>] [--backup-interval-hours 24] [--backup-retain 7]'
  ].join('\n')
}
