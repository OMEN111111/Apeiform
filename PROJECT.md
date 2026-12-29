# 项目说明

Apeiform 将文本、图片、三维模型、视频、音频、模块化资产清单（Manifest）和生成相关资料组织在同一个本地项目里。`v0.6.7` 在 `v0.6.6` 之上交付 **Apeiform 本机 MCP 服务器（`src/Apeiform.Mcp`）与画布操控体系**：独立 stdio MCP 进程（零网络端口、仅本机）经内存环境变量接收短期会话令牌并立即清除，以 HMAC-SHA256 + 256 槽滑窗防重放协议调用当前用户命名管道后台，严格四元组绑定 `(project, session, channel, canvas)` 防止跨项目/跨渠道/跨画布冒用；注册表无损升级至 Schema v5 持久化 MCP 总开关，项目索引无损升级至 Schema v11 新增无级联删除的追加式 `agent_canvas_turn_snapshot`（含受影响清单集合 `affected_manifest_ids_json` 与作用域 Manifest 前置快照；会话+画布级删除预算独立持久化于 `agent_canvas_delete_budget`）与 `agent_canvas_op_log`，通过 `canvas_intent.agent_journal_json` 实现画布/清单/快照/审计单事务原子提交与回合级画布一键撤销与 Manifest 作用域恢复（仅还原本回合受影响清单，快照失效态阻止链式回滚）；14 个 `apeiform_*` 工具执行严格 Schema/存储层统一路径穿越与 NTFS ADS/注入/会话+画布累计删除预算/确认门防篡改/事务边界并发漂移重校验，权限分级严格对齐 `Plan`（只读不落画布）、`Ask`（画布改动严格逐批弹权限卡，不提供跨批 `allow_always`）与 `Auto-Safe`（画布内建改节点/连线/参数/模板实例化默认放行并可一键撤销（Manifest 仅作用域恢复本回合涉及清单），删除已有用户节点与修改已确认 Manifest 条目仍弹权限卡，确认门仅许用户在桌面 UI 审批）；`ChatGPT / Codex`（`codex app-server`）已完成端到端真实搭建与撤销验证，其余渠道（T3 Code / Antigravity / DSH / OpenCode / Claude Code）按协议能力诚实标注；画布主界面保持极简，MCP 开关与授权管理收拢于设置中心「本地 Agent 渠道」页。Blender 5.2 MCP 拼装链路随 `v0.6.8+` 推进。

| 目录 | 职责 |
|---|---|
| `src/Apeiform.Desktop` | Windows 窗口、托盘、文件对话框、WebView2 本地界面 |
| `src/Apeiform.Backend` | 当前用户命名管道、独立后台、任务调度、MCP 授权与执行、渠道接入和本地模拟 |
| `src/Apeiform.Mcp` | 本机 stdio MCP 服务器（标准 JSON-RPC 2.0，零网络端口，短期令牌 HMAC 代理） |
| `src/Apeiform.Storage` | 项目清单、画布图、SQLite 索引、画布操作历史、任务历史与恢复 |
| `src/Apeiform.Contracts` | 桌面、后台与存储共享的消息和数据结构 |
| `packaging`、`scripts` | 安装程序和发布包构建 |

每个项目含 `project.apeiform` 清单、`canvases/` 画布文档、`assets/` 分类资产和 `.apeiform/` 本地索引。画布保存包含修订检查和跨文件恢复记录，任务保存实际提交的设置、输入及产物。撤销或删除画布节点时，共享资产与执行历史仍由项目管理。复制或迁移项目时，先退出打开该项目的软件及后台，再处理整个项目目录。
