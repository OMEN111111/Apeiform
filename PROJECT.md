# 项目说明

Apeiform 的目标是让文本、图片、三维模型、视频、音频和生成相关资料在同一个本地项目中复用。`v0.1.0` 覆盖桌面入口、项目与文件基础。画布编辑、生成任务、真实渠道、ComfyUI、媒体工具和导演台属于后续阶段。

| 目录 | 职责 |
|---|---|
| `src/Apeiform.Desktop` | Windows 窗口、托盘、文件对话框、WebView2 本地界面 |
| `src/Apeiform.Backend` | 当前用户命名管道、独立后台进程、最近项目 |
| `src/Apeiform.Storage` | 项目清单、画布修订、SQLite 索引、资产导入与恢复 |
| `src/Apeiform.Contracts` | 桌面、后台与存储共享的消息和数据结构 |
| `packaging`、`scripts` | 安装程序和发布包构建 |

每个项目含 `project.apeiform` 清单、`canvases/` 画布文档、`assets/` 分类资产和 `.apeiform/` 本地索引。资产按内容哈希在项目内复用。画布保存包含修订检查和跨文件恢复记录。复制或迁移项目时应先退出打开该项目的软件实例，再处理整个项目目录。
