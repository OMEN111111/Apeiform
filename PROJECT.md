# 项目说明

Apeiform 将文本、图片、三维模型、视频、音频和生成相关资料组织在同一个本地项目里。`v0.6.1` 在 `v0.6.0` 的画布、渠道管理、图片工作台、三维资产与音视频系统之上新增 Agent 渠道地基（契约、本机 CLI 探测、ACP stdio 宿主、`opencode acp` 适配器、SQLite Schema v4 会话存储与后台 IPC 接口）；Agent 会话 UI、MCP 工具桥与拼装工作流随后续小阶段推进。

| 目录 | 职责 |
|---|---|
| `src/Apeiform.Desktop` | Windows 窗口、托盘、文件对话框、WebView2 本地界面 |
| `src/Apeiform.Backend` | 当前用户命名管道、独立后台、任务调度、渠道接入和本地模拟 |
| `src/Apeiform.Storage` | 项目清单、画布图、SQLite 索引、任务历史与恢复 |
| `src/Apeiform.Contracts` | 桌面、后台与存储共享的消息和数据结构 |
| `packaging`、`scripts` | 安装程序和发布包构建 |

每个项目含 `project.apeiform` 清单、`canvases/` 画布文档、`assets/` 分类资产和 `.apeiform/` 本地索引。画布保存包含修订检查和跨文件恢复记录，任务保存实际提交的设置、输入及产物。撤销或删除画布节点时，共享资产与执行历史仍由项目管理。复制或迁移项目时，先退出打开该项目的软件及后台，再处理整个项目目录。
