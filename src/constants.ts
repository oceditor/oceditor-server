export { CHUNK_SIZE, MAX_WS_FRAME_BYTES, WS_PATH, WS_SUBPROTOCOL } from '@oceditor/core'

export const SERVER_NAME = 'oceditor-server'
export const SERVER_VERSION = '0.2.0'
export const API_VERSION = 1
export const MAX_ASSET_BYTES = 25 * 1024 * 1024
export const MAX_IMPORT_BYTES = 64 * 1024 * 1024
export const EXPORT_FORMATS = ['oce', 'json', 'md', 'html'] as const
export type ExportFormat = (typeof EXPORT_FORMATS)[number]

export const ALLOWED_ASSET_MIME = new Set([
  'image/png',
  'image/jpeg',
  'image/webp',
  'image/gif',
  'image/svg+xml',
  'application/pdf',
  'text/plain',
  'text/markdown',
  'application/json'
])
