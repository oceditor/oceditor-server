# Agent 协作规则

本目录（`packages/oceditor-server`）是一个独立的 Git 仓库。完成代码任务后，按本规则自行提交，不需要人工确认。

## 1. 提交时机

- 任务要求的改动全部完成，并已验证（改动模块可运行的构建 / 类型检查 / 测试）之后，立即提交。
- 一个任务提交一次；任务包含多个互不相关的逻辑单元时，拆成多次提交。
- 验证未通过不要提交：先修复，或明确报告未完成的原因。
- 提交前先跑 `git status --porcelain` 看清工作区；上一次任务遗留的改动不要卷进本次提交。

## 2. 提交信息格式

```
type(scope): 摘要
```

- type：`feat` / `fix` / `refactor` / `perf` / `test` / `docs` / `chore` / `build`
- scope：本仓库的功能模块，常用取值见文末
- 摘要：中文，动词开头，不超过 50 字，结尾不加句号
- 需要说明动机或影响时，空一行写正文，每条以 `- ` 开头
- 破坏性变更在正文加 `BREAKING CHANGE: <说明>`

示例：

```
fix(rpc): 修正二进制帧长度前缀的溢出判断

- 帧长超过 16MB 时返回 FRAME_TOO_LARGE
- 补充对应的边界用例
```

## 3. 只提交本次改动涉及的文件

- 必须按精确路径暂存：`git add Program.cs Store.cs`
- 禁止 `git add -A`、`git add .`、`git add -u`、`git commit -a`
- 不属于本次任务的未提交改动和未跟踪文件，保持原样
- 临时文件（`*.tmp`、`*.bak`、调试脚本、日志）提交前删掉
- 改动协议行为时，同步更新 `protocol/spec/v2.md`，并放在同一次提交里

## 4. 明确禁止

- 禁止 `git push` 及任何推送形式（含 `-u`、`--force`）：本仓库不配置远端，也不允许推送
- 禁止 `--no-verify` / `-n`，不得绕过 hook
- 禁止 `git reset --hard`、`git checkout -- .`、`git clean -fd`、`git stash drop` 等丢弃他人改动的命令
- 禁止 `git commit --amend` 修改历史提交
- 禁止提交构建产物与依赖：`bin/`、`obj/`、`dist/`、`dist-*`、`release/`、`stage/`、`node_modules/`、`.pnpm-store/`、`*.log`、`.env*`、运行期数据目录
- 禁止修改 `.git/` 下的任何文件

## 5. 提交后

- 报告：commit hash、提交信息、涉及文件清单
- 不推送、不打 tag、不改远端配置

## 6. 本仓库现状需注意

- 本仓库只提交了 C# 工程的 `.gitignore`（忽略 `bin/`、`obj/`、`.vs/`、`*.user`）；其他产物（`node_modules/`、`dist/` 等）只写在 `.git/info/exclude`（仅本地生效）。
- 因此构建后提交前必须确认暂存区里没有产物：`git status` 看着干净不代表产物已被仓库级规则忽略。
- 如需新增 `.gitignore`，在提交信息里说明，只加必要条目，不要顺手重构忽略规则。

## 本仓库常用 scope

`rpc` / `op` / `session` / `frame` / `auth` / `protocol` / `store` / `backup` / `cli`
