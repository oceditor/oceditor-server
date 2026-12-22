#!/usr/bin/env node
// 从 Conventional Commits 生成面向用户的更新日志；创建/提取 CHANGELOG.md 中的版本段。
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')
const changelogPath = path.join(repoRoot, 'CHANGELOG.md')

const GROUP_ORDER = [
  ['breaking', '重要变更'],
  ['feature', '新功能'],
  ['fix', '问题修复'],
  ['perf', '性能优化'],
  ['style', '体验与界面'],
  ['docs', '文档与说明'],
  ['refactor', '改进与调整'],
  ['maintenance', '工程与维护'],
  ['other', '其他变更']
]

const TYPE_GROUPS = {
  feat: 'feature',
  fix: 'fix',
  perf: 'perf',
  style: 'style',
  docs: 'docs',
  refactor: 'refactor',
  build: 'maintenance',
  ci: 'maintenance',
  test: 'maintenance',
  chore: 'maintenance'
}

const USAGE = `用法：
  node scripts/changelog.mjs --tag <tag> [--from <ref>] [--to <ref>] [--output <path>] [--write] [--force]
  node scripts/changelog.mjs --channel alpha [--from <ref>] [--to <ref>] [--output <path>]

选项：
  --tag <tag>           稳定发布 tag（如 server-0.3.2 / client-0.3.2 / 0.4.0）
  --channel alpha       Alpha 滚动发布模式
  --from <ref>          手动指定起始提交（不含）
  --to <ref>            结束提交，默认 HEAD
  --output <path>       将最终 Release 正文写入文件
  --write               将生成结果写入 CHANGELOG.md（仅稳定模式）
  --force               配合 --write，覆盖已存在的同名版本段
  --help                输出帮助`

function parseArgs(argv) {
  const options = { to: 'HEAD' }
  for (let i = 0; i < argv.length; i += 1) {
    const arg = argv[i]
    if (arg === '--help' || arg === '-h') {
      options.help = true
    } else if (arg === '--write') {
      options.write = true
    } else if (arg === '--force') {
      options.force = true
    } else if (arg === '--tag' || arg === '--channel' || arg === '--from' || arg === '--to' || arg === '--output') {
      const value = argv[i + 1]
      if (value === undefined || value.startsWith('--')) {
        throw new Error(`${arg} 缺少参数值`)
      }
      options[arg.slice(2)] = value
      i += 1
    } else {
      throw new Error(`未知参数：${arg}`)
    }
  }
  return options
}

function git(args) {
  return execFileSync('git', args, {
    cwd: repoRoot,
    encoding: 'utf8',
    maxBuffer: 64 * 1024 * 1024,
    stdio: ['ignore', 'pipe', 'pipe']
  })
}

function detectTagPrefix() {
  if (existsSync(path.join(repoRoot, 'OcEditor.Server.csproj'))) return 'server-'
  if (existsSync(path.join(repoRoot, 'windows', 'OcEditor.Windows', 'OcEditor.Windows.csproj'))) return 'client-'
  return ''
}

function escapeRegExp(value) {
  return value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
}

function compareVersions(a, b) {
  const [aCore, aPre] = a.split(/-(.*)/s)
  const [bCore, bPre] = b.split(/-(.*)/s)
  const aParts = aCore.split('.').map(Number)
  const bParts = bCore.split('.').map(Number)
  for (let i = 0; i < 3; i += 1) {
    if (aParts[i] !== bParts[i]) return aParts[i] - bParts[i]
  }
  if (aPre && !bPre) return -1
  if (!aPre && bPre) return 1
  return (aPre ?? '').localeCompare(bPre ?? '')
}

function listStableTags(prefix, to, excludeTag) {
  const output = git(['tag', '--merged', to, '--list', `${prefix}*`]).trim()
  const versionPattern = new RegExp(`^${escapeRegExp(prefix)}v?(\\d+\\.\\d+\\.\\d+(?:-[0-9A-Za-z.-]+)?)$`)
  const items = output
    .split(/\r?\n/)
    .map((line) => line.trim())
    .filter((tag) => tag && tag !== 'alpha')
    .map((tag) => {
      const match = tag.match(versionPattern)
      if (!match) return null
      return { tag, version: match[1], legacy: prefix ? tag.startsWith(`${prefix}v`) : tag.startsWith('v') }
    })
    .filter((item) => item && item.tag !== excludeTag)
  items.sort((a, b) => compareVersions(b.version, a.version) || Number(a.legacy) - Number(b.legacy))
  const seen = new Set()
  return items
    .filter((item) => {
      if (seen.has(item.version)) return false
      seen.add(item.version)
      return true
    })
    .map((item) => item.tag)
}

function isReleaseCommit(subject, type) {
  if (/^chore\(release\):/i.test(subject)) return true
  if (type && type !== 'chore') return false
  return /^chore(?:\([^)]*\))?:\s*.*(?:升级.*版本|版本号)/i.test(subject)
}

function readCommits(fromRef, toRef) {
  const range = fromRef ? `${fromRef}..${toRef}` : toRef
  const format = '%H%x00%h%x00%cs%x00%s%x00%b%x1e'
  const raw = git(['log', '--no-merges', `--format=${format}`, range])
  const commits = []
  for (const record of raw.split('\x1e')) {
    const trimmed = record.trim()
    if (!trimmed) continue
    const [hash, shortHash, date, subject, ...bodyParts] = trimmed.split('\x00')
    commits.push({
      hash,
      shortHash,
      date,
      subject: subject.trim(),
      body: bodyParts.join('\x00').trim()
    })
  }
  return commits
}

function collectGroups(commits) {
  const groups = new Map(GROUP_ORDER.map(([key]) => [key, new Set()]))

  for (const commit of commits) {
    const match = commit.subject.match(/^([a-zA-Z]+)(?:\(([^)]+)\))?(!)?:\s*(.+)$/)
    const type = match ? match[1].toLowerCase() : null
    if (isReleaseCommit(commit.subject, type)) continue

    let group = 'other'
    let summary = commit.subject
    let breaking = false

    if (match) {
      summary = match[4].trim()
      breaking = Boolean(match[3]) || /^BREAKING[ -]CHANGE:/im.test(commit.body)
      group = breaking ? 'breaking' : TYPE_GROUPS[type] ?? 'other'
    }

    if (!summary) continue
    groups.get(group).add(summary)
  }

  return groups
}

function renderGroups(groups, emptyMessage) {
  const sections = []
  for (const [key, title] of GROUP_ORDER) {
    const items = [...groups.get(key)]
    if (items.length === 0) continue
    sections.push(`### ${title}\n${items.map((item) => `- ${item}`).join('\n')}`)
  }
  return sections.length > 0 ? sections.join('\n\n') : emptyMessage
}

function versionFromTag(tag, prefix) {
  let version = tag.startsWith(prefix) ? tag.slice(prefix.length) : tag
  if (version.startsWith('v')) version = version.slice(1)
  return version
}

function sectionMarkers(tag) {
  return {
    start: `<!-- changelog:${tag}:start -->`,
    end: `<!-- changelog:${tag}:end -->`
  }
}

function extractSection(content, tag) {
  const { start, end } = sectionMarkers(tag)
  const pattern = new RegExp(
    `${escapeRegExp(start)}\\s*([\\s\\S]*?)\\s*${escapeRegExp(end)}`
  )
  const match = content.match(pattern)
  return match ? match[1].trim() : null
}

function defaultChangelogHeader() {
  return '# 更新日志\n\n本文件记录面向用户的版本更新，由 `scripts/changelog.mjs` 生成，发布前可人工润色。'
}

function writeChangelog(tag, body, force) {
  const existing = existsSync(changelogPath) ? readFileSync(changelogPath, 'utf8') : defaultChangelogHeader()
  const { start, end } = sectionMarkers(tag)
  const block = `${start}\n${body}\n${end}`
  const pattern = new RegExp(`${escapeRegExp(start)}[\\s\\S]*?${escapeRegExp(end)}`)
  const hasSection = pattern.test(existing)

  if (hasSection && !force) {
    return { changed: false, body: extractSection(existing, tag) ?? body }
  }

  let updated
  if (hasSection) {
    updated = existing.replace(pattern, block)
  } else {
    const trimmed = existing.trimEnd()
    const firstMarker = trimmed.search(/<!--\s*changelog:/)
    if (firstMarker > 0) {
      updated = `${trimmed.slice(0, firstMarker).trimEnd()}\n\n${block}\n\n${trimmed.slice(firstMarker)}`
    } else {
      updated = `${trimmed}\n\n${block}`
    }
  }
  writeFileSync(changelogPath, `${updated.trimEnd()}\n`, 'utf8')
  return { changed: true, body }
}

function emit(body, outputPath) {
  const normalized = `${body.trim()}\n`
  if (outputPath) {
    const resolved = path.resolve(process.cwd(), outputPath)
    mkdirSync(path.dirname(resolved), { recursive: true })
    writeFileSync(resolved, normalized, 'utf8')
    return
  }
  process.stdout.write(normalized)
}

function main() {
  const options = parseArgs(process.argv.slice(2))
  if (options.help) {
    console.log(USAGE)
    return
  }
  if (options.tag && options.channel) {
    throw new Error('--tag 与 --channel 不能同时使用')
  }
  if (!options.tag && options.channel !== 'alpha') {
    throw new Error('必须指定 --tag <tag> 或 --channel alpha')
  }
  if (options.force && !options.write) {
    throw new Error('--force 只能配合 --write 使用')
  }
  if (options.write && options.channel === 'alpha') {
    throw new Error('Alpha 模式不支持 --write')
  }

  const prefix = detectTagPrefix()
  const toRef = options.to ?? 'HEAD'

  if (options.channel === 'alpha') {
    const base = options.from ?? listStableTags(prefix, toRef)[0] ?? null
    const commits = readCommits(base, toRef)
    const groups = collectGroups(commits)
    const shortHash = git(['rev-parse', '--short', toRef]).trim()
    const date = git(['show', '-s', '--format=%cs', toRef]).trim()
    const rendered = renderGroups(groups, '当前 alpha 与稳定版一致，暂无新增变更。')
    const header = `> Alpha 预发布版本，由 \`alpha\` 分支最新提交自动构建，可能不稳定。\n> 提交：\`${shortHash}\` · ${date}`
    emit(`${header}\n\n${rendered}`, options.output)
    return
  }

  const tag = options.tag
  const version = versionFromTag(tag, prefix)
  const existingContent = existsSync(changelogPath) ? readFileSync(changelogPath, 'utf8') : ''
  const existingSection = existingContent ? extractSection(existingContent, version) : null

  if (existingSection && (!options.write || !options.force)) {
    if (options.write) {
      console.log(`CHANGELOG.md 已存在 ${version} 版本段，未覆盖；如需重新生成请加 --force。`)
    }
    emit(existingSection, options.output)
    return
  }

  const base = options.from ?? listStableTags(prefix, toRef, tag)[0] ?? null
  const commits = readCommits(base, toRef)
  const groups = collectGroups(commits)
  const rendered = renderGroups(groups, '本版本仅包含内部维护变更。')
  const body = `## ${version}\n\n${rendered}`

  if (options.write) {
    const result = writeChangelog(version, body, options.force)
    if (options.output) {
      emit(result.body, options.output)
    } else {
      console.log(`已写入 CHANGELOG.md 的 ${version} 版本段。`)
    }
    return
  }

  emit(body, options.output)
}

try {
  main()
} catch (error) {
  const message = error instanceof Error ? error.message : String(error)
  console.error(message)
  process.exit(1)
}
