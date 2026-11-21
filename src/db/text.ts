import type { Entity, EntityKind } from '@oceditor/core'

function join(...parts: Array<string | string[] | undefined>): string {
  const flat: string[] = []
  for (const part of parts) {
    if (!part) continue
    if (Array.isArray(part)) flat.push(...part)
    else flat.push(part)
  }
  return flat.filter((item) => item.trim().length > 0).join('\n')
}

interface TextEntity {
  name?: string
  title?: string
  aliases?: string[]
  tagline?: string
  summary?: string
  bioText?: string
  bodyText?: string
  descriptionText?: string
  contentText?: string
  notes?: string
  label?: string
  tags?: string[]
  markers?: Array<{ label: string }>
}

/** 派生用于检索/调试的纯文本，崩溃时可从 data_json 重建。 */
export function deriveText(kind: EntityKind, entity: Entity): string {
  const value = entity as unknown as TextEntity
  switch (kind) {
    case 'character':
      return join(
        value.name,
        value.aliases,
        value.tagline,
        value.summary,
        value.bioText,
        value.tags
      )
    case 'worldEntry':
      return join(value.title, value.aliases, value.summary, value.bodyText, value.tags)
    case 'relation':
      return join(value.label, value.notes, value.tags)
    case 'event':
      return join(value.title, value.descriptionText, value.tags)
    case 'map':
      return join(value.name, value.markers?.map((marker) => marker.label))
    case 'document':
      return join(value.title, value.contentText, value.tags)
    default:
      return ''
  }
}
