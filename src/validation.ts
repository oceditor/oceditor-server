import type { EntityKind } from '@oceditor/core'
import {
  CharacterSchema,
  DocumentSchema,
  EntityKindSchema,
  MapSchema,
  RelationSchema,
  TimelineEventSchema,
  WorldEntrySchema
} from '@oceditor/core'

const SCHEMAS = {
  character: CharacterSchema,
  worldEntry: WorldEntrySchema,
  relation: RelationSchema,
  event: TimelineEventSchema,
  map: MapSchema,
  document: DocumentSchema
} as const

export interface EntityIssue {
  kind: string
  id: string
  path: string
  message: string
}

export function parseEntityKind(value: unknown): EntityKind | undefined {
  const parsed = EntityKindSchema.safeParse(value)
  return parsed.success ? parsed.data : undefined
}

export function validateEntity(
  kind: EntityKind,
  raw: unknown
): { ok: true; entity: unknown } | { ok: false; issues: EntityIssue[] } {
  const result = SCHEMAS[kind].safeParse(raw)
  if (result.success) return { ok: true, entity: result.data }
  const id =
    raw && typeof raw === 'object' && typeof (raw as { id?: unknown }).id === 'string'
      ? (raw as { id: string }).id
      : ''
  return {
    ok: false,
    issues: result.error.issues.map((issue) => ({
      kind,
      id,
      path: issue.path.join('.'),
      message: issue.message
    }))
  }
}
