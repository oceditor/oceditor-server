import { createHash, timingSafeEqual } from 'node:crypto'

function digest(value: string): Buffer {
  return createHash('sha256').update(value, 'utf8').digest()
}

/** 定长摘要比较，避免按长度泄露 Token 信息。 */
export function tokenMatches(expected: string, provided: string): boolean {
  return timingSafeEqual(digest(expected), digest(provided))
}

export function bearerToken(header: string | undefined): string {
  if (!header) return ''
  const match = /^Bearer\s+(.+)$/i.exec(header.trim())
  return match?.[1]?.trim() ?? ''
}
