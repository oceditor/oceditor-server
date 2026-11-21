import { ConfigError, parseConfig } from './config'
import { createServer } from './app'
import { SERVER_VERSION } from './constants'

async function main(): Promise<void> {
  let config
  try {
    config = parseConfig(process.argv.slice(2))
  } catch (error) {
    if (error instanceof ConfigError) {
      process.stderr.write(`${error.message}\n`)
      process.exit(1)
    }
    throw error
  }

  const { app, store } = await createServer({ config })
  try {
    await app.listen({ host: config.host, port: config.port })
  } catch (error) {
    process.stderr.write(
      `[oceditor-server] 启动失败：${error instanceof Error ? error.message : String(error)}\n`
    )
    await store.close()
    process.exit(1)
  }

  const address = app.server.address()
  const port = typeof address === 'object' && address ? address.port : config.port
  const ready = {
    port,
    token: config.token ?? null,
    dataDir: config.dataDir,
    version: SERVER_VERSION
  }
  process.stdout.write(`OCEDITOR_READY ${JSON.stringify(ready)}\n`)
  process.stderr.write(`[oceditor-server] listening on http://${config.host}:${port}\n`)

  const shutdown = async (): Promise<void> => {
    await app.close()
    await store.close()
    process.exit(0)
  }
  process.on('SIGINT', () => void shutdown())
  process.on('SIGTERM', () => void shutdown())
}

void main()
