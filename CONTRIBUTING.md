# 参与贡献 OCEditor

感谢愿意为 OCEditor 出一份力。提交之前请先读这份文档，以及仓库内的 `AGENTS.md`（AI 协作与提交规范同样写在那里）。

## 开始之前

- 本项目以 **GPL-3.0** 许可发布（见 `LICENSE`）。提交 PR 即表示你的贡献也以同一许可发布。
- 产品本身**不加入 AI 功能**：不要引入 AI 依赖、AI 端点或 AI 入口（仓库的 `check:no-ai` 会拦截）。
- 对事不对人，讨论事实与代码。

## 报告问题（Issue）

- 先搜一下是否已有相同的 issue。
- 用 Issue 模板：**Bug 报告**（复现步骤、期望结果、实际结果、版本、操作系统/浏览器）或**功能建议**（使用场景、期望行为）。
- 别在 issue 里贴密码、令牌或私人设定内容。
- 安全漏洞不要公开开 issue，按 `SECURITY.md` 走私下渠道。

## 提交代码（PR）

1. Fork 后**从 `beta` 分支**开自己的分支（如 `feat/xxx`、`fix/xxx`），PR 也开向 `beta`。`alpha` 是维护者自用分支，不接受外部 PR；`main` / `master` 不接受外部 PR。
2. 提交信息格式：`type(scope): 中文摘要`，例如 `fix(workspace): 修复……`；正文写清动机与影响。
   `type` 取 `feat` / `fix` / `refactor` / `perf` / `test` / `docs` / `chore` / `build`。
3. 本地跑通下方「本地开发与验证」里的命令。
4. 向 **`beta`** 开 PR，按 PR 模板填写，并关联相关 issue。
5. 等 CI 通过 + 维护者 review。

- 外部贡献者（无仓库写入权限）同一时间最多 **3 个 open PR**（含 Draft）——由 GitHub 原生 Pull Request Limits 执行，PR 合并或关闭后名额自动释放。需要同时开更多，请先开 issue 说明，维护者可加白名单。


## AI 参与的 PR（必须遵守）

如果这个 PR 使用了 AI 工具（写代码、写测试、写文档都算），按《AI PR Policy》来：

- PR 描述**最后加 🤖🤖**，表示是 AI 参与的。
- 加上 🤖🤖 的 PR 必须回答**自证五问**（提交后 14 天内补在 PR 描述里）：
  1. 现在是否已有解决方法？
  2. 改了什么文件？
  3. 是否改了契约，为什么？
  4. 加了什么依赖，为什么加，测过有没有恶意代码了吗？
  5. 你测了吗（测试脚本是什么）？复现了吗（复现过程是什么，跑复现开调试了吗）？
- 自 PR 提交起 14 天内不补 → 直接 close；剩 7 / 3 / 1 天各提醒一次。
- 同一用户最多 3 个 PR；重复刷屏直接删。
- 五问答全 → 维护者审。脚本不对但代码对 → 给解释机会；代码不对 → 打回重写。
- **安全漏洞例外**：发现安全漏洞时 alpha / beta / stable 全部强制更新，不走上述流程。

## 分支与发布

- `alpha`：日常开发与预发布通道，推送会触发预发布构建。
- `beta`：全量测试 / 候选通道，`alpha` 的改动经测试后合入这里。
- `main` / `master`：稳定版；由维护者从 `beta` 发布。
- 维护者保留最终合并与发布决定权。

### alpha 为什么管得这么松

`alpha` 是维护者的自留地：一个人开发、改得快，经常「先推上去再说」——可能随时重构、回滚甚至 force-push，不做审核，所以它**没有** branch protection。

- 只有维护者往 `alpha` 推；外部贡献请向 `beta` 开 PR
- `alpha` 的代码不代表稳定，别当依赖
- 在 `alpha` 上跑稳的改动才会合进 `beta`；`beta` 全测通过才进 `main` / `master`

## 许可

- 贡献的代码以 GPL-3.0 发布；不要引入与 GPL-3.0 不兼容的代码或依赖。

## 本地开发与验证（本仓库）

```powershell
dotnet build .\OcEditor.Server.csproj -c Release
dotnet run -c Release          # 首次运行会生成默认 config.yml
.\build.ps1                    # 自包含发布（dist/server）
```

- 需要 .NET 8 SDK。
- 改动协议行为时需同步更新 `protocol/spec/v2.md` 与相关测试向量。
- 新增「需要权限的 op」必须登记权限与审计，别绕过 fail-closed 检查。


## 有问题？

- 直接开 issue：<https://github.com/oceditor/oceditor-server/issues>
- 发 PR：<https://github.com/oceditor/oceditor-server/pulls>
