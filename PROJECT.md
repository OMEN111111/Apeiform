# 项目说明

Apeiform 将文本、图片、三维模型、视频、音频和生成相关资料组织在同一个本地项目里。`v0.6.3` 落地独立可展开/收起的 **Agent 会话面板 UI**（工具栏/画布入口与 `Ctrl+Shift+A` 快捷键、侧栏让位布局与拖拽宽度持久化、本机 `opencode`/`codex`/`claude` 零额度探测状态展示、项目绑定 SQLite 多会话管理、防 XSS 纯 DOM Markdown 渲染、思考/计划/工具调用卡片、带 GUID + SHA-256 绑定与超时默认拒绝的权限审批卡、画布选中节点上下文附带）；MCP 工具桥、Codex/Claude 执行适配器与 Blender 拼装工作流随后续小阶段推进。

| 目录 | 职责 |
|---|---|
| `src/Apeiform.Desktop` | Windows 窗口、托盘、文件对话框、WebView2 本地界面 |
| `src/Apeiform.Backend` | 当前用户命名管道、独立后台、任务调度、渠道接入和本地模拟 |
| `src/Apeiform.Storage` | 项目清单、画布图、SQLite 索引、任务历史与恢复 |
| `src/Apeiform.Contracts` | 桌面、后台与存储共享的消息和数据结构 |
| `packaging`、`scripts` | 安装程序和发布包构建 |

每个项目含 `project.apeiform` 清单、`canvases/` 画布文档、`assets/` 分类资产和 `.apeiform/` 本地索引。画布保存包含修订检查和跨文件恢复记录，任务保存实际提交的设置、输入及产物。撤销或删除画布节点时，共享资产与执行历史仍由项目管理。复制或迁移项目时，先退出打开该项目的软件及后台，再处理整个项目目录。
