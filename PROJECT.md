# 项目说明

Apeiform 将文本、图片、三维模型、视频、音频、模块化资产清单（Manifest）和生成相关资料组织在同一个本地项目里。`v0.6.6` 在 `v0.6.5` 之上交付 **设置中心分类重构、统一 SQLite Agent 渠道注册表、四渠道官方接口接入与对话框底部切换器**：应用数据目录新增 SQLite WAL 注册表（`agent-registry.sqlite`，Schema v4，无损迁移既有 Codex 为 `ChatGPT / Codex`、脱敏且不持久化账号邮箱/显示名、支持经原生票据确认的账号绑定冷启动目录模型并保留 `OpenCode` / `Claude Code` 诚实状态标注），项目索引无损升级至 Schema v9 为 `agent_message` 增加每回合渠道/模型归属列并按 `(session_id, channel_id)` 保存外部续接锚点；五步渠道向导完整支持 **T3 Code**（官方 `t3` CLI 与本地 3773 端口桌面服务、仅展示经 `t3 thread list` 实时验证的模型、无远端中断接口时诚实禁用停止按钮并单独呈现等待交互状态）、**Antigravity**（独立账号/模型呈现，底层经 T3 Code 官方 provider 触达，不碰私有协议、不读凭证文件）、**DSH (DeepSeek Harness)**（headless CLI 零额度发现 12 模型与 `--patch` overlay 切换、Plan 走真只读、Ask 诚实标注私有沙箱策略、非零退出标 partial/error 及 `pwsh` 工具容错）与 **ChatGPT / Codex**（沿用 `codex app-server` 与三态权限门控）；全部渠道与组件接口沿用后台 HMAC-SHA256 UI 通道认证、JobObject 子进程托管、Desktop 原生一次性确认票据（绑定 SHA-256 计划摘要与过期时间）与官方命令白名单；画布主界面与会话侧栏保持极简，仅在输入框下方提供已启用渠道/模型/模式切换栏（严格 fail-closed 校验），所有配置与渠道增删启停更新统一收拢至五分类设置中心。画布操控权限放宽、MCP 服务与 Blender 5.2 拼装链路随 `v0.6.7+` 推进。

| 目录 | 职责 |
|---|---|
| `src/Apeiform.Desktop` | Windows 窗口、托盘、文件对话框、WebView2 本地界面 |
| `src/Apeiform.Backend` | 当前用户命名管道、独立后台、任务调度、渠道接入和本地模拟 |
| `src/Apeiform.Storage` | 项目清单、画布图、SQLite 索引、任务历史与恢复 |
| `src/Apeiform.Contracts` | 桌面、后台与存储共享的消息和数据结构 |
| `packaging`、`scripts` | 安装程序和发布包构建 |

每个项目含 `project.apeiform` 清单、`canvases/` 画布文档、`assets/` 分类资产和 `.apeiform/` 本地索引。画布保存包含修订检查和跨文件恢复记录，任务保存实际提交的设置、输入及产物。撤销或删除画布节点时，共享资产与执行历史仍由项目管理。复制或迁移项目时，先退出打开该项目的软件及后台，再处理整个项目目录。
