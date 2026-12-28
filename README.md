# OCEditor Server

> [!CAUTION]
> 当前分支为 Alpha 开发版，功能与接口可能随时变动，且存在数据损坏、权限异常及安全漏洞风险。
> 请勿用于生产环境；如必须使用，请提前备份数据并自行承担风险。
> 普通用户请 [返回稳定版(stable)分支](https://github.com/oceditor/oceditor-server/tree/master)。

OCEditor 的 .NET 8 自托管服务端，为 Windows、Android 和 Web 客户端提供账号鉴权、项目同步、资源存储与备份。数据完全保存在你自己的机器或服务器上。

相关仓库：[oceditor-core](https://github.com/oceditor/oceditor-core) · [oceditor-client](https://github.com/oceditor/oceditor-client) · [oceditor-webui](https://github.com/oceditor/oceditor-webui)

## 快速开始

### 方式一：Windows 安装包（推荐）

1. 打开 [Releases](https://github.com/oceditor/oceditor-server/releases)，下载 `oceditor-server-<版本>-win-x64.exe` 及对应的 `.sha256` 校验文件。
2. 运行安装程序，按向导选择安装位置、网络访问方式（本机或局域网）、TLS 证书和管理员账号。安装程序会在安装目录生成 `config.yml`，数据默认放在安装目录下的 `data/`。安装包内是自包含的 x64 程序目录，无需另装 .NET 运行时。
3. 启动后，在客户端或 WebUI 中连接 `ws://127.0.0.1:4318/ws/v2`（启用 TLS 时为 `wss://`）。

安装程序会把服务端注册为 Windows 服务（服务名 `OCEditorServer`），升级时会先停止旧服务再执行迁移。

### 方式二：从源码运行

需要 .NET 8 SDK（工程允许向前滚动到更高的主版本运行时，目标框架仍为 `net8.0`）。协议库已内置于本仓库的 `shared/OcEditor.Protocol`，单独克隆即可编译。

一键构建并发布自包含服务端与升级迁移程序（输出 `dist/server/oceditor-server.exe` 与 `dist/server/oceditor-migrate.exe`）：

```powershell
.\build.ps1
```

需要 Windows 安装包时（需安装 Inno Setup 6，输出到 `dist/installer/`）：

```powershell
.\build.ps1 -Installer
```

也可以直接用 .NET SDK 构建或运行：

```powershell
dotnet build .\OcEditor.Server.csproj -c Release
dotnet run -c Release
```

### 首次启动

首次启动会在可执行文件所在目录（`dotnet run` 时为 `bin\Release\net8.0\`）自动生成带注释的默认 `config.yml`，配置内相对路径（包括默认的 `data-dir: ./data`）均相对可执行文件目录解析。

空数据目录首次启动时，服务端会自动创建管理员，并打印随机密码和短期一次性引导码；密码只输出一次、不写入日志，请立即保存。

本机交互式终端会进入管理控制台：

```text
oceditor> help
oceditor> user list
oceditor> invite create member --hours 24
```

客户端连接地址为 `ws://127.0.0.1:4318/ws/v2`。本机可使用引导码完成首次登录；其他设备由管理员签发一次性邀请码创建账号，或使用已有账号登录。

### 远程访问

服务端默认只监听 `127.0.0.1`。要让其他设备访问，需要在 `config.yml` 中将 `host` 改为 `0.0.0.0` 或指定网卡地址，并配置 TLS（`tls-cert` / `tls-key`）或通过 nginx、Caddy、frp 等反向代理终止 TLS，向客户端提供 `wss://`。`allow-insecure: true` 会明文传输登录凭据与会话令牌，只适合隔离的受信内网临时调试。

## 你可能关心的问题

### 其他设备访问不到默认启动的服务？

默认只监听 `127.0.0.1`，其他设备不可访问。需要远程访问时，应监听 `0.0.0.0` 或其他网卡地址并启用 TLS 或可信反向代理。

### 首次启动的管理员密码丢失了怎么办？

在同一配置（同一数据目录）上执行管理员重置，然后重新启动服务：

```powershell
oceditor-server --config "<配置文件路径>" --admin-user admin --admin-password '<至少 8 位的新密码>' --admin-only
```

若服务端能交互运行，也可以在 `oceditor>` 控制台使用 `user passwd admin`；省略 `--password` 时会生成并仅显示一次随机密码。不要把含明文密码的命令写进共享脚本或提交到版本库。

### 为什么旧客户端使用 `--token` 连接失败？

共享 Token 无法区分用户，已被彻底移除；传入 `--token` 会直接报错。请使用账号、设备会话、API 密钥或邀请码登录。空库的本机引导码仅能通过回环连接使用，远程用户应由管理员执行 `invite create <role>` 获取一次性邀请码。

### 如何签发邀请码？

可以交互执行：

```text
oceditor> invite create member --hours 24
```

也可以在服务停止或维护时执行 `oceditor-server --config "<配置文件路径>" --new-invite member`。邀请码只显示一次、一次使用后失效；角色必须是已经存在的角色 key。

### 数据放在哪里？如何备份或恢复？

数据目录由 `config.yml` 中的 `data-dir` 决定，默认 `./data`，即**可执行文件所在目录**下的 `data/`；`oceditor.db`、`audit.db`、`assets/` 和默认的 `backups/` 都位于该目录。默认每隔 24 小时创建一次备份并保留 7 份，可在 `config.yml` 中用 `backup-dir`、`backup-interval-hours`、`backup-retain` 或 `backup-enabled: false` 调整。

登录本机控制台后可运行 `backup list`、`backup create`、`backup restore <id>`。还原会覆盖当前数据库与资产，服务端会先创建 `pre-restore` 备份。复制整个数据目录进行离线备份前，仍应先停止服务以保证文件一致。

### 服务启动后没有看到管理控制台？

控制台仅在交互式终端中自动开启，在 Windows 服务、重定向标准输入和多数后台启动方式下会关闭。前台调试可在 `config.yml` 中设置 `console: on`；后台部署不要依赖交互控制台，应在启动前用 `--new-invite`、`--admin-user` 等方式管理账号，或在维护窗口前台运行。

### 能从旧版本直接升级到 v0.3.3 吗？

可以。首次启动 v0.3.3 时会在打开数据库之前自动执行升级迁移到当前数据格式（数据格式 v9）；检测到旧数据格式或半迁移状态时会先做一致性备份，再迁移并校验。升级完成后不要再用旧版客户端（如 v0.3.0 / v0.3.1）打开同一数据目录。手动迁移与失败恢复见下文「进阶参考」。

### 可以直接提供网页吗？

可以，在 `config.yml` 中把 `serve-webui` 指向已经包含 `index.html` 的静态站点目录即可启用 SPA 回退；入口不存在时服务端会拒绝启动。本仓库不包含 WebUI 构建产物，应先在 WebUI 或客户端仓库构建静态站点，再把输出目录配置给服务端（相对路径同样相对可执行文件目录解析）。

### 服务端自带 Web 界面吗？

不包含。服务端只提供 WebSocket 接口和可选的静态站点托管；日常使用请搭配 [OCEditor WebUI](https://github.com/oceditor/oceditor-webui) 或 [OCEditor Client](https://github.com/oceditor/oceditor-client)。默认端口为 `4318`；`59999` 为生产环境保留端口，请勿占用。

## OCEditor 能做什么

OCEditor 是本地优先的 OC（原创角色）与世界观创作工作台，包含角色卡、世界观百科、关系图谱、时间线、地图、正文写作、素材库、全文搜索、版本历史/快照/回收站，以及 `.oce` 工程包与多格式导出。服务端本身不生产内容，但负责支撑这些能力的数据同步与存储：

- 多用户账号体系、内置与自定义角色、权限标识和管理 RPC；
- 多工程的读写与同步，角色、世界观、关系、时间线、地图、正文、素材库等全部工程数据持久化到 SQLite；
- 推送历史、历史分支、快照与恢复；
- 资源上传下载（分片校验与 SHA-256 去重）和工程导入导出；
- 每 24 小时自动备份、维护检查与安全修复；
- 可选托管 WebUI 静态站点。

## 参与贡献

本项目是开源项目，欢迎提交 Issue 和 PR：

- 问题反馈：<https://github.com/oceditor/oceditor-server/issues>
- 代码贡献：<https://github.com/oceditor/oceditor-server/pulls>

提交 Issue 时请附上服务端版本、操作系统、启动参数（隐去敏感路径与密码）、复现步骤和相关日志；请勿贴出密码、令牌或管理员的私人设定内容。提交 PR 前请先阅读仓库内的 `AGENTS.md`，改动协议行为时需同步更新 `protocol/spec/v2.md` 与相关测试向量。

## 进阶参考

### 配置文件（config.yml）

配置项统一写在 `config.yml` 中，不再通过命令行参数指定。默认读取可执行文件同目录下的 `config.yml`；文件不存在时首次启动会自动生成带注释的完整默认配置。可用 `--config <path>`（或 `-c <path>`）指定其他配置文件，显式指定的文件不存在会报错退出。

`config.yml` 内的相对路径（如 `./data`、证书、WebUI 目录）一律相对**可执行文件所在目录**解析，与启动时的工作目录无关。

| 配置键 | 默认值 | 说明 |
| --- | --- | --- |
| `host` | `127.0.0.1` | 监听地址；`localhost`、`::1` 也视为回环地址 |
| `port` | `4318` | 监听端口；`0` 表示由系统分配随机端口 |
| `data-dir` | `./data` | 数据库、资产和默认备份所在目录 |
| `allow-insecure` | `false` | 允许非回环地址上的明文监听，仅供受信网络临时调试 |
| `allowed-hosts` | `[]` | 额外允许的 Host 头主机名列表（反代/自定义域名；只写主机名，不带协议和端口，例如 `example.com`） |
| `allowed-origins` | `[https://oceditor.github.io]` | 额外允许的浏览器 Origin 列表（跨源 WebUI；需包含协议，默认放行官方 WebUI） |
| `tls-cert` | `""` | PFX/P12 证书，或需要配合 `tls-key` 使用的 PEM/CRT 证书 |
| `tls-key` | `""` | PEM/CRT 证书私钥 |
| `tls-cert-password` | `""` | PFX/P12 密码，可为空 |
| `serve-webui` | `""` | 托管静态 WebUI 目录（必须包含 `index.html`），并启用 SPA 回退 |
| `backup-enabled` | `true` | 是否启用定时备份 |
| `backup-dir` | `""` | 自定义备份目录，留空为 `<data-dir>/backups` |
| `backup-interval-hours` | `24` | 自动备份间隔小时数（正数） |
| `backup-retain` | `7` | 自动备份保留数量（正整数） |
| `audit-retain-days` | `180` | 审计日志保留天数；`0` 表示不自动清理 |
| `log-level` | `info` | 运行日志最低级别：`debug` / `info` / `warn` / `error`；`debug` 输出帧、握手、请求等细节 |
| `log-retain-days` | `14` | 运行日志文件保留天数；`0` 表示不自动清理 |
| `console` | `auto` | 本机交互式管理控制台：`auto` / `on` / `off` |
| `debug` | `false` | 保留原有用途：机器可读的 `OCEDITOR_READY` / `OCEDITOR_ADMIN` 行；不再控制运行日志级别 |

> 破坏性变更：旧版本的 `--host`、`--port`、`--data-dir`、`--tls-cert`、`--console`、`--serve-webui`、`--debug` 等配置参数已全部移除，传入会报参数错误；请迁移到 `config.yml`。`oceditor-migrate` 的 `--data-dir` 等参数保持不变。

其余命令行参数仅用于指定配置文件和一次性管理/维护动作：

| 参数 | 说明 |
| --- | --- |
| `--config <path>` / `-c <path>` | 指定配置文件（默认 `<可执行文件目录>/config.yml`） |
| `--tls-generate <dir>` | 生成自签证书与私钥后退出（安装程序使用） |
| `--tls-generate-host <list>` | 自签证书附加的主机名 / IP，逗号分隔 |
| `--tls-generate-days <n>` | 自签证书有效期天数，默认 3650 |
| `--new-invite <role>` | 签发一次性邀请码后退出 |
| `--admin-user <name> --admin-password <pwd>` | 创建或重置管理员后继续启动；密码至少 8 位 |
| `--admin-only` | 配合管理员账号参数使用，只写入账号后退出 |
| `--help` / `-h` | 显示完整帮助 |

### 运行日志

服务端把关键事件（用户做了什么、系统在做什么、哪里出错）统一写入 Minecraft 风格的运行日志：终端每次输出一行 `[HH:mm:ss] [source/LEVEL] message`，同时按天追加到 `<data-dir>/logs/server-YYYY-MM-DD.log`（UTF-8 无 BOM，默认保留 14 天，由 `log-retain-days` 控制；`0` 关闭清理）。

- 级别：`debug < info < warn < error`，默认最低级别 `info`（由 `config.yml` 的 `log-level` 决定，修改需重启）；`debug` 下额外输出帧信封、握手细节与读操作耗时。
- 临时调整：本机控制台 `log-level [debug|info|warn|error]` 只对当前进程生效、不写回配置文件；`logs [--level <l>] [--source <s>] [--limit <n>] [--text <kw>]` 可查看内存环形缓冲（最近 5000 条）中的日志。
- 远程查看：客户端/WebUI 的「日志」页通过只读 op `admin.logs.list`（需要 `server.logs.read` 权限，`server_admin` 默认拥有）增量拉取；旧服务端不认识该 op 时会返回 `unknown_op` 并弹出「版本不匹配」提示。
- 与审计的区别：`audit.db` 回答「谁对什么做了什么、是否被允许」，运行日志回答「系统正在干什么、哪里出错」；两者不合并、不互替。
- 脱敏承诺：任何进入缓冲、终端与文件的文本先统一打码（`ocb_/ocp_/oci_` 密钥、密码、会话令牌、邀请码形态），绝不记录请求载荷字节、密码、令牌、邀请码明文与引导码。
- 内置的 ASP.NET Core / Kestrel 框架日志以 `aspnet` 来源转发进同一时间线；Windows 服务模式下 Error 及以上同时写入系统事件日志。

### 使用 TLS

在 `config.yml` 中配置 PEM 证书和私钥（相对路径相对可执行文件目录，也可写绝对路径）：

```yaml
host: 0.0.0.0
port: 4318
data-dir: ./data
tls-cert: ./cert.pem
tls-key: ./key.pem
```

PFX/P12 证书不需要 `tls-key`：

```yaml
tls-cert: ./server.pfx
tls-cert-password: '<密码>'
```

也可以在 nginx、Caddy 或 frp 等反向代理处终止 TLS，并让服务端只监听 `127.0.0.1`。只有当客户端确实支持信任该自签证书时，才应把自签证书直接交给客户端使用。

### 升级与手动迁移

从旧版（在 v0.3.0 / v0.3.1 中创建的数据目录，数据格式 v3/v4/v5/v8）升级到当前版本 v0.3.3（数据格式 v9）时，服务端会在打开数据库之前自动执行升级迁移：

- 已是目标数据格式 v9（v0.3.3）：直接跳过，不产生额外写入；
- 检测到旧数据格式或半迁移状态：先做一致性备份，再迁移并校验，成功后才继续启动；
- 迁移失败（例如旧版服务端仍占用数据库、数据目录不可写、磁盘空间不足）：打印 `[migrate]` 中文原因并以非零退出码拒绝启动，不会带着半迁移库对外服务。

迁移会在单个事务内补齐新表、新列与索引，写入内置权限与角色，回填旧令牌的 `auth_epoch`，迁移旧工程所有权与审计数据到独立审计库 `audit.db`，最后写入 `PRAGMA user_version = 9`；失败自动回滚。迁移前备份默认保存在 `<data-dir>\migrations\pre-0.3.1-<UTC 时间戳>\`（包含 `oceditor.db`、`audit.db`、`auth-epoch` 与 `manifest.json`），不进入 `backups/` 列表，也不会被自动备份保留策略清理。

发布包与安装目录中同时提供独立迁移程序 `oceditor-migrate.exe`，可在服务停止后执行迁移或做迁移前检查：

```powershell
# 只检查并列出待办事项，不写入任何文件
.\oceditor-migrate.exe --data-dir .\data --dry-run

# 执行迁移（默认先备份再迁移）
.\oceditor-migrate.exe --data-dir .\data

# 跳过备份 / 自定义备份根目录
.\oceditor-migrate.exe --data-dir .\data --no-backup
.\oceditor-migrate.exe --data-dir .\data --backup-dir D:\oc-backup
```

`oceditor-migrate.exe` 退出码：

| 退出码 | 含义 |
| --- | --- |
| `0` | 成功（已是最新 / 无需迁移 / 迁移完成 / dry-run 正常） |
| `2` | 参数错误 |
| `3` | 数据目录或数据库不可用、不可写或被占用 |
| `4` | 不支持的数据格式版本（高于 v9）或不是有效 SQLite 数据库 |
| `5` | 完整性或迁移后校验失败 |
| `6` | 迁移执行失败（业务库已回滚） |

迁移失败时：

- 确认旧版服务端/进程已停止，且数据目录、`oceditor.db`、`audit.db` 可读写；
- 迁移过程中失败：业务库已回滚，按 `[migrate]` 报错处理后可重试；也可直接用 `migrations\pre-0.3.1-*` 备份目录中的 `oceditor.db` 还原（还原前删除残留的 `oceditor.db-wal` 与 `oceditor.db-shm`）；
- `audit.db` 损坏时迁移程序会把原文件移入备份目录并重建空审计库，不阻塞业务库升级；
- 升级完成后不要再用旧版 0.3.0 打开同一数据目录（旧版会把 `user_version` 写回旧值并签发 `auth_epoch = 0` 的令牌；如已发生，再次启动 0.3.1 会自动回填修复）。

### Windows 安装包与发布

安装脚本使用 Inno Setup 生成 x64 安装程序，需要 .NET SDK 和 Inno Setup 6；`ISCC.exe` 需位于 PATH，或通过 `INNO_SETUP_ISCC` 指定：

```powershell
.\build.ps1 -Installer
```

脚本会先执行自包含发布，再在仓库内 `dist/installer/` 生成 `oceditor-server-<版本>-win-x64.exe` 及对应的 `.sha256` 文件；也可以手动运行 `.\installer\build-installer.ps1`。

- 推送 `server-<版本>` 标签（例如 `server-0.3.1`）后，GitHub Actions 会自动编译并发布稳定版 Release（安装包与校验文件）；推送到 `main` 或提交 PR 时只编译并上传构建产物。
- `alpha` 分支是独立预发布通道：每次推送到 `alpha` 会触发 `.github/workflows/server-alpha.yml`，构建 `0.3.1-alpha` 形式的预发布安装包，强制覆盖滚动 tag `alpha` 并更新对应的 prerelease 资产。
- 稳定版与 Alpha 的 Release 正文由 `scripts/changelog.mjs` 生成：优先读取 `CHANGELOG.md` 中对应 tag 的版本段，缺少时按提交自动分组生成。发布稳定版前可执行 `node .\scripts\changelog.mjs --tag server-0.3.2 --write`，按需人工润色 `CHANGELOG.md` 后提交，再打稳定 tag。
