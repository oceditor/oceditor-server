# OCEditor Server

> [!CAUTION]
> **注意：您当前正在查看 Alpha 开发分支。**
> 本分支代码处于高频开发中，稳定性与兼容性无任何保障，更新可能未经完整测试，极易导致：
> - 数据丢失、损坏或异常暴露
> - 权限结构损坏
> - 其他安全漏洞或功能异常
>
> **除非您确实需要体验最新功能，并愿意自行承担数据丢失等全部风险，否则请勿用于生产环境或存放重要数据。**
> 否则，请 [点击此处，回到稳定版分支](https://github.com/oceditor/oceditor-server/tree/master)。

OCEditor Server 是 OCEditor 的 .NET 8 服务端，为 Windows、Android 和 Web 工作台提供账号鉴权后的项目同步、资源存储及服务管理能力。

相关仓库：

- [oceditor-core](https://github.com/oceditor/oceditor-core)：OCEditor v2 协议、领域模型和共享协议库
- [oceditor-client](https://github.com/oceditor/oceditor-client)：Windows、Android 与共享工作台客户端

## 简介

服务端通过 `/ws/v2` WebSocket 和 `oceditor-v2` 子协议承载 OCEditor v2 的二进制请求、事件与流。数据保存在可配置的数据目录中：工程元数据、账号和会话位于 SQLite 数据库，资产按 SHA-256 去重后保存到 `assets/`。

主要能力：

- 用户、密码、API 密钥、设备、会话、邀请码和一次性本机引导码；
- 内置角色、自定义角色、权限标识和管理 RPC，所有连接均须通过真实账号鉴权；
- 多工程读写、版本与同步、资产上传下载、工程导入导出；
- 直接 TLS（`wss://`）、PFX/P12 或 PEM/CRT 证书、本机明文调试；
- 每 24 小时自动备份、默认保留 7 份，也可通过命令调整或关闭；
- 本机交互式管理控制台、维护检查与修复；
- 可选托管包含 `index.html` 的 WebUI 静态站点；
- Windows 服务和 Inno Setup 安装包构建支持。

## 安装

### 从源码运行

需要 .NET 8 SDK。工程允许向前滚动到更高的主版本运行时，但目标框架仍为 `net8.0`。

协议库已内置于本仓库的 `shared/OcEditor.Protocol`，单独克隆本仓库即可编译，无需再检出其他仓库。

一键构建并发布自包含服务端与升级迁移程序（输出到 `dist/server/oceditor-server.exe` 与 `dist/server/oceditor-migrate.exe`）：

```powershell
.\build.ps1
```

需要 Windows 安装包时（需安装 Inno Setup 6，输出到 `dist/installer/`）：

```powershell
.\build.ps1 -Installer
```

也可以直接使用 .NET SDK 构建或运行：

```powershell
dotnet build .\OcEditor.Server.csproj -c Release
dotnet run -c Release -- --host 127.0.0.1 --port 4318 --data-dir .\data
```

启动后可使用显示的本机管理控制台创建用户、签发邀请码或检查状态：

```text
oceditor> help
oceditor> user list
oceditor> invite create member --hours 24
```

空数据目录首次启动时，服务端还会生成管理员随机密码和短期引导码。密码只在首次启动输出一次，不写入日志，请立即保存。连接地址为 `ws://127.0.0.1:4318/ws/v2`。

### 常用启动参数

| 参数 | 说明 |
| --- | --- |
| `--host <addr>` | 监听地址，默认 `127.0.0.1` |
| `--port <n>` | 监听端口，默认 `4318`；`0` 表示由系统分配随机端口 |
| `--data-dir <path>` | 数据库、资产和默认备份所在目录 |
| `--tls-cert <path>` | PFX/P12 证书，或需要配合 `--tls-key` 使用的 PEM/CRT 证书 |
| `--tls-key <path>` | PEM/CRT 证书私钥 |
| `--tls-cert-password <pwd>` | PFX/P12 密码，可为空 |
| `--allow-insecure` | 允许非回环地址上的明文监听，仅供受信网络临时调试 |
| `--console` / `--no-console` | 强制开启或关闭本机交互式管理控制台 |
| `--serve-webui <dir>` | 托管静态 WebUI，并启用 SPA 回退 |
| `--backup-dir <path>` | 自定义备份目录，默认为 `<data-dir>/backups` |
| `--backup-interval-hours <n>` | 自动备份间隔，默认 24 小时 |
| `--backup-retain <n>` | 自动备份保留数量，默认 7 |
| `--no-backup` | 关闭定时备份 |
| `--new-invite <role>` | 签发一次性邀请码后退出 |
| `--admin-user <name> --admin-password <pwd>` | 创建或重置管理员后继续启动；密码至少 8 位 |
| `--admin-only` | 配合管理员账号参数使用，只写入账号后退出 |
| `--debug` | 输出帧、握手及机器可读的 `OCEDITOR_READY` 诊断信息 |
| `--help` | 显示完整帮助 |

### 使用 TLS

使用 PEM 证书和私钥启动：

```powershell
dotnet run -c Release -- `
  --host 0.0.0.0 --port 4318 `
  --data-dir .\data `
  --tls-cert .\cert.pem --tls-key .\key.pem
```

PFX/P12 证书不需要 `--tls-key`：

```powershell
oceditor-server --host 0.0.0.0 --port 4318 --data-dir .\data `
  --tls-cert .\server.pfx --tls-cert-password '<密码>'
```

也可以在 nginx、Caddy 或 frp 等反向代理处终止 TLS，并让服务端只监听 `127.0.0.1`。只有当客户端确实支持信任该自签证书时，才应把自签证书直接交给客户端使用。

### Windows 安装包

安装脚本使用 Inno Setup 生成 x64 安装程序。需要 .NET SDK 和 Inno Setup 6；`ISCC.exe` 需位于 PATH，或通过 `INNO_SETUP_ISCC` 指定。

```powershell
.\build.ps1 -Installer
```

脚本会先执行自包含单文件发布，再在仓库内 `dist/installer/` 生成 `oceditor-server-<版本>-win-x64.exe` 及对应的 `.sha256` 文件。

推送 `server-v*` 标签（例如 `server-v0.3.1`）后，GitHub Actions 会自动编译并发布稳定版 Release（安装包与校验文件）；推送到 `main` 或提交 PR 时只编译并上传构建产物。也可以手动运行 `.\installer\build-installer.ps1`。

`alpha` 分支是独立预发布通道：每次推送到 `alpha` 会触发 `.github/workflows/server-alpha.yml`，构建 `0.3.1-alpha` 形式的预发布安装包，强制覆盖滚动 tag `alpha` 并更新对应的 prerelease 资产。稳定版与 Alpha 的 Release 正文由 `scripts/changelog.mjs` 生成：脚本优先读取 `CHANGELOG.md` 中对应 tag 的版本段，缺少时按提交自动分组生成。发布稳定版前可执行：

```powershell
node .\scripts\changelog.mjs --tag server-v0.3.2 --write
```

然后按需人工润色 `CHANGELOG.md` 中该版本段并提交，再打稳定 tag。

## 升级与数据库迁移

从 0.3.0（结构版本 v3/v4/v5，含 TS 旧库与 0.3.0 ACL 版）升级到 0.3.1（v8）时，服务端会在打开数据库之前**自动执行升级迁移**：

- 已是目标结构 v8：直接跳过，不产生额外写入；
- 检测到旧结构或半迁移状态：先做一致性备份，再迁移并校验，成功后才继续启动；
- 迁移失败（例如旧 0.3.0 服务端仍占用数据库、数据目录不可写、磁盘空间不足）：打印 `[migrate]` 中文原因并以非零退出码拒绝启动，不会带着半迁移库对外服务。

迁移动作包括：补齐新表/新列/索引（`permissions`、`roles`、`project_members`、`audit_log`、`auth_throttle`、`idempotency`、`tokens.device_id`、`tokens.auth_epoch`、`idempotency.claim_token` 等）、无条件回填 `auth_epoch = 0` 的令牌、写入内置权限与角色、迁移旧工程所有权与历史重复设备、建立/修复独立审计库 `audit.db` 并迁移旧业务库中的审计历史行，最后写入 `PRAGMA user_version = 8`。业务库变更全部在单个事务内完成，失败自动回滚。

迁移前备份默认保存在 `<data-dir>\migrations\pre-0.3.1-<UTC 时间戳>\`（包含 `oceditor.db`、`audit.db`、`auth-epoch` 与 `manifest.json`），不进入 `backups/` 列表，不会被自动备份保留策略清理。

### 手动迁移程序 `oceditor-migrate`

发布包与服务端安装目录中会同时提供 `oceditor-migrate.exe`，可在服务停止后独立执行迁移或做迁移前检查：

```powershell
# 只检查并列出待办事项，不写入任何文件
.\oceditor-migrate.exe --data-dir .\data --dry-run

# 执行迁移（默认先备份再迁移）
.\oceditor-migrate.exe --data-dir .\data

# 跳过备份 / 自定义备份根目录
.\oceditor-migrate.exe --data-dir .\data --no-backup
.\oceditor-migrate.exe --data-dir .\data --backup-dir D:\oc-backup
```

退出码：`0` 成功（已是最新/无需迁移/迁移完成/dry-run 正常）；`2` 参数错误；`3` 数据目录或数据库不可用、不可写或被占用；`4` 不支持的版本（高于 v8）或不是有效 SQLite 数据库；`5` 完整性/迁移后校验失败；`6` 迁移执行失败（业务库已回滚）。

### 迁移失败时如何恢复

- 确认旧版服务端/进程已停止，且数据目录、`oceditor.db`、`audit.db` 可读写；
- 迁移过程中失败：业务库已回滚，按 `[migrate]` 报错处理后可重试；也可直接用 `migrations\pre-0.3.1-*` 备份目录中的 `oceditor.db` 还原（还原前删除残留的 `oceditor.db-wal` 与 `oceditor.db-shm`）；
- `audit.db` 损坏时迁移程序会把原文件移入备份目录并重建空审计库，不阻塞业务库升级；
- 升级完成后不要再用旧版 0.3.0 打开同一数据目录（旧版会将 `user_version` 写回旧值并签发 `auth_epoch = 0` 的令牌；如已发生，再次启动 0.3.1 会自动回填修复）。

## 常见问题

### 从其他设备无法访问默认启动的服务？

默认只监听 `127.0.0.1`，其他设备不可访问。需要远程访问时，应监听 `0.0.0.0` 或其他网卡地址并启用 TLS/可信反向代理。`--allow-insecure` 会明文传输登录证明、会话令牌和工程内容，只适合隔离的受信内网临时调试。

### 首次启动的管理员密码丢失了怎么办？

在同一数据目录上执行管理员重置，然后重新启动服务：

```powershell
oceditor-server --data-dir .\data --admin-user admin --admin-password '<至少 8 位的新密码>' --admin-only
```

若服务端能交互运行，也可以在 `oceditor>` 控制台使用 `user passwd admin`，省略 `--password` 时会生成并仅显示一次随机密码。不要把含明文密码的命令写进共享脚本或提交到版本库。

### 为什么旧客户端使用 `--token` 连接失败？

共享 Token 无法区分用户，已被彻底移除；传入 `--token` 会直接报错。请用账号、设备会话、API 密钥或邀请码登录。空库的本机引导码仅能通过回环连接使用，远程用户应由管理员执行 `invite create <role>` 获取一次性邀请码。

### 如何签发邀请码？

可以交互执行：

```text
oceditor> invite create member --hours 24
```

也可以在服务停止或维护时执行 `oceditor-server --data-dir <目录> --new-invite member`。邀请码只显示一次、一次使用后失效；角色必须是已经存在的角色 key。

### 数据放在哪里？如何备份或恢复？

显式指定 `--data-dir` 后，`oceditor.db`、`assets/` 和默认的 `backups/` 都位于该目录。默认每隔 24 小时创建一次备份并保留 7 份，可用 `--backup-dir`、`--backup-interval-hours`、`--backup-retain` 或 `--no-backup` 调整。

登录本机控制台后可运行 `backup list`、`backup create`、`backup restore <id>`。还原会覆盖当前数据库与资产，服务端会先创建 `pre-restore` 备份。复制整个数据目录进行离线备份前，仍应先停止服务以保证文件一致。

### 服务启动后没有看到管理控制台？

控制台仅在交互式终端中自动开启，在 Windows 服务、重定向标准输入和多数后台启动方式下会关闭。前台调试可加 `--console`；后台部署不要依赖交互控制台，应在启动前用 `--new-invite`、`--admin-user` 等方式管理账号，或在维护窗口前台运行。

### 可以直接用 `--serve-webui` 提供网页吗？

可以，但参数中的目录必须已经包含 `index.html`；入口不存在时服务端会拒绝启动。本仓库不包含 WebUI 构建产物，应先在客户端或独立 Web 宿主中构建静态站点，再把输出目录传给服务端。
