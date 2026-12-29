# 项目说明

Apeiform 将文本、图片、三维模型、视频、音频、模块化资产清单（Manifest）和生成相关资料组织在同一个本地项目里。`v0.6.5` 在 `v0.6.4` 之上交付 **资产清单 Manifest 与模块化生产阶段工作流**：SQLite 无损迁移至 Schema v7（新增 `modular_manifest`、`manifest_item` 含 `revision` 乐观锁、追加式 `manifest_audit_log` 含 `manifest_name_snapshot`/`request_digest` 删清单仍保留历史，以及 `canvas_intent.audit_json` 恢复列），实现 A/B/M 类别自动编号与项目内唯一、正数尺寸/枢轴/变换校验、在线与 CC0 许可必填校验、依赖与材质槽 `linkedCode` 统一存在性与环路检测、删除依赖/材质槽引用阻断与显式分离（禁止 Agent 借分离间接修改已确认兄弟、UI 路径逐条审计）、`StoragePaths` 文件引用安全校验、脱敏 JSON 导入导出往返；后端由 Desktop 启动时经 stdin 注入 32 字节随机密钥并以「单调序号 + HMAC-SHA256 + 滑窗防重放」验证 UI 通道身份（绝不信任载荷 `Source`，只读重试生成新序号），并区分「UI 当前项目」与「Agent 显式授权项目」（本阶段无显式 Agent 授权则 fail-closed 拒绝未认证 `projects.open` 与全部 `manifest.*` 访问，正式授权留待 `v0.6.7` MCP）；条目审批绑定 `expectedRevision` + `expectedContentSha256` 防 TOCTOU；确认门由服务端核验画布节点与权威 `fromStatus`、经 `canvas_intent` 原子提交并以完整请求摘要做幂等去重；画布遵循极简主界面原则，仅在既有「添加节点」菜单并入 `manifest`/`stage`/`gate` 与一键模块化建模生产流程模板，Agent 会话面板支持直接附带 Manifest 条目摘要上下文。设置中心、MCP 与 Blender 5.2 拼装链路随后续小阶段推进。

| 目录 | 职责 |
|---|---|
| `src/Apeiform.Desktop` | Windows 窗口、托盘、文件对话框、WebView2 本地界面 |
| `src/Apeiform.Backend` | 当前用户命名管道、独立后台、任务调度、渠道接入和本地模拟 |
| `src/Apeiform.Storage` | 项目清单、画布图、SQLite 索引、任务历史与恢复 |
| `src/Apeiform.Contracts` | 桌面、后台与存储共享的消息和数据结构 |
| `packaging`、`scripts` | 安装程序和发布包构建 |

每个项目含 `project.apeiform` 清单、`canvases/` 画布文档、`assets/` 分类资产和 `.apeiform/` 本地索引。画布保存包含修订检查和跨文件恢复记录，任务保存实际提交的设置、输入及产物。撤销或删除画布节点时，共享资产与执行历史仍由项目管理。复制或迁移项目时，先退出打开该项目的软件及后台，再处理整个项目目录。
