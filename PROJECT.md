# 项目说明

Apeiform 将文本、图片、三维模型、视频、音频和生成相关资料组织在同一个本地项目里。`v0.6.4` 在 `v0.6.3` 会话面板 UI 之上打通 **Codex 渠道端到端对话**：基于官方 `codex app-server` JSON-RPC 协议（按 `--generate-json-schema` 生成的 0.180.0 Schema 绑定）实现 `thread/start` / `thread/resume` 会话续接映射到项目 SQLite、`turn/start` / `turn/interrupt` 回合发送与停止、流式消息/思考/计划/工具调用事件归一、真实模型列表（`model/list`，默认选中账号可用模型并对不可用模型诚实报错）、命令执行/文件修改审批映射到 GUID + SHA-256 绑定且超时默认拒绝的权限卡，以及真正生效并持久化到会话的 **Plan / Ask / Auto-Safe 三档权限模式**（Codex 沙箱 + `approvalsReviewer=user` 审批策略 + Apeiform PermissionGate 裁决）；`opencode` 保持原生 ACP 现状（待用户登录）、`claude` 仅探测未接入（未订阅）；MCP 工具桥与 Blender 拼装工作流随后续小阶段推进。

| 目录 | 职责 |
|---|---|
| `src/Apeiform.Desktop` | Windows 窗口、托盘、文件对话框、WebView2 本地界面 |
| `src/Apeiform.Backend` | 当前用户命名管道、独立后台、任务调度、渠道接入和本地模拟 |
| `src/Apeiform.Storage` | 项目清单、画布图、SQLite 索引、任务历史与恢复 |
| `src/Apeiform.Contracts` | 桌面、后台与存储共享的消息和数据结构 |
| `packaging`、`scripts` | 安装程序和发布包构建 |

每个项目含 `project.apeiform` 清单、`canvases/` 画布文档、`assets/` 分类资产和 `.apeiform/` 本地索引。画布保存包含修订检查和跨文件恢复记录，任务保存实际提交的设置、输入及产物。撤销或删除画布节点时，共享资产与执行历史仍由项目管理。复制或迁移项目时，先退出打开该项目的软件及后台，再处理整个项目目录。
