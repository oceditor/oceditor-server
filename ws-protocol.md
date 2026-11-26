# oceditor-server WebSocket 协议（v1）

> **v1 已进入维护期**：新实现请使用协议 v2（`protocol/spec/v2.md`，`/ws/v2` + 子协议 `oceditor-v2`，全二进制帧 + CBOR 整数键载荷 + 压缩协商）。本文仅描述现存 `/ws/v1` 端点，计划在 M6 删除。

> 自 0.2.0 起，server 不再提供任何 `/api/*` HTTP 数据接口。业务数据只通过 `GET /ws/v1`（HTTP Upgrade）传输；HTTP 仅用于静态 webui 托管。

## 1. 连接

| 项 | 规定 |
| --- | --- |
| 入口 | `GET /ws/v1` |
| 子协议 | `oceditor-v1`（必须携带，否则握手失败） |
| 地址派生 | `http://host` → `ws://host/ws/v1`；`https://host` → `wss://host/ws/v1` |
| 来源 | 允许 localhost/127.0.0.1、`app://oceditor`、`--allow-origin` 列出的来源；无 Origin 的客户端（Node）放行 |
| 鉴权 | 配置 token 时，首帧 `hello.token` 必须匹配，否则 `close(4401)`；不满足时 10s 超时同样关闭 |
| 心跳 | 客户端每 20s 发 `ping`，服务端回 `pong`；服务端 60s 无帧则 `close(4408)` |
| 单帧上限 | 1 MiB（`maxPayload`）；业务大文件通过分片传输 |
| 上传上限 | 资产 25 MiB，导入 64 MiB |

## 2. 文本帧

```ts
// client → server
{ v:1, type:'hello', token?: string, client?: { name: string, version?: string } }
{ v:1, type:'req', id: string, op: OpName, payload?: unknown }
{ v:1, type:'upload-begin', id: string, op: 'assets.upload'|'import.upload', payload: unknown }
{ v:1, type:'upload-end', id: string, size: number, sha256: string }
{ v:1, type:'abort', id: string }
{ v:1, type:'ping', t: number }

// server → client
{ v:1, type:'hello-ack', server: ServerHello }
{ v:1, type:'res', id: string, ok: true, payload: unknown }
{ v:1, type:'res', id: string, ok: false, error: RpcError }
{ v:1, type:'upload-ready', id: string }
{ v:1, type:'stream-begin', id: string, meta: { mime, filename, size } }
{ v:1, type:'stream-end', id: string, ok: true }
{ v:1, type:'pong', t: number }
```

`ServerHello`：`{status, version, apiVersion, dataDir, uptime, formats, maxAssetBytes, wsPath}`。

`RpcError`：`{code, message, details?}`，`code` 沿用旧 HTTP 错误码。

## 3. 二进制帧

```
[1B type = 0x01][4B headerLen (uint32 BE)][header JSON][payload]
header = { "id": string, "seq": number }
```

同一 `id` 的 `seq` 从 0 连续递增，服务端校验连续性；乱序或超限直接终止该上传。

## 4. 流程

### 4.1 普通请求

`req → res`。同一连接可按 `id` 并发多路复用。

### 4.2 上传（资产 / 导入）

1. `upload-begin {id, op, payload:{..., size}}`
2. `upload-ready {id}`
3. 客户端按 256 KiB 发二进制帧（`seq` 递增，用 `bufferedAmount` 背压）
4. `upload-end {id, size, sha256}`
5. 服务端校验总大小与 sha256，执行写入，回 `res`

### 4.3 下载（资产 / 导出）

1. `req {id, op, payload}`
2. `stream-begin {id, meta}`（mime / filename / size）
3. 连续二进制帧
4. `stream-end {id}`；客户端拼装 Blob

## 5. 操作表

| op | payload | 返回 |
| --- | --- | --- |
| `projects.list` | `{trash?: boolean}` | `ProjectMeta[]` |
| `projects.create` | `{name?, description?, project?}` | `ProjectMeta` |
| `projects.get` | `{id}` | `Project` |
| `projects.rename` | `{id, name?, description?, coverAssetId?, baseRevision}` | `CommitResult` |
| `projects.delete` | `{id, confirm, purge?}` | `null` |
| `projects.restore` | `{id}` | `null` |
| `settings.update` | `{id, settings, baseRevision?}` | `CommitResult` |
| `commit.create` | `{id, batch: {baseRevision, puts[], deletes[], settings?, project?, commit?, branchId?}}` | `CommitResult` |
| `history.list` | `{id, limit?, before?, branchId?}` | `CommitListItem[]` |
| `history.get` | `{id, commitId}` | `CommitRecord` |
| `branches.list` | `{id}` | `HistoryBranch[]` |
| `branches.create` | `{id, input}` | `HistoryBranch` |
| `branches.update` | `{id, branchId, patch}` | `HistoryBranch` |
| `branches.delete` | `{id, branchId}` | `null` |
| `branches.switch` | `{id, branchId}` | `CommitResult` |
| `searchCache.read` | `{id}` | `SearchCacheRecord \| null` |
| `searchCache.write` | `{record}` | `null` |
| `backups.list` | `{}` | `{enabled, intervalHours, retain, backups[]}` |
| `backups.create` | `{label?}` | `BackupManifest` |
| `backups.delete` | `{id}` | `null` |
| `backups.restore` | `{id}` | `{restored, preRestore}` |
| `snapshots.list` | `{id}` | `SnapshotMeta[]` |
| `snapshots.create` | `{id, label?}` | `SnapshotMeta` |
| `snapshots.get` | `{id, snapshotId}` | `Project` |
| `snapshots.restore` | `{id, snapshotId}` | `CommitResult` |
| `assets.upload` | `{projectId, name, mime, size}` + 二进制 | `AssetMeta` |
| `assets.download` | `{projectId, assetId}` | 流式 |
| `assets.delete` | `{projectId, assetId}` | `null` |
| `export.download` | `{projectId, format: 'oce'\|'json'\|'md'\|'html'}` | 流式 |
| `import.upload` | `{projectId, overwrite, size}` + 二进制 | `ProjectMeta` |
| `maintenance.report` | `{projectId?}` | `RepairReport` 或聚合报告 |
| `maintenance.repair` | `{projectId, safeOnly?}` | `{projectId, fixed, remaining, revision, report}` |

## 6. 错误码

`revision_conflict`（details.currentRevision）、`asset_in_use`（details.references）、`project_exists`、`not_found`、`confirm_required`、`invalid_request`、`invalid_entity`、`invalid_settings`、`invalid_branch`、`invalid_upload`、`payload_too_large`、`unsupported_media_type`、`unauthorized`、`internal_error`。

## 7. 断线语义

- 客户端断线后自动指数退避重连（1s → 30s），重连后重新 `hello`。
- 断线瞬间所有未完成请求以 `network_error` 失败；**不会自动重放**写请求，依赖 `baseRevision` 乐观锁与前端草稿层。
