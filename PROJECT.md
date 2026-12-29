# 项目说明

Apeiform 将文本、图片、三维模型、视频、音频、模块化资产清单（Manifest）和生成相关资料组织在同一个本地项目里。`v0.6.8` 在 `v0.6.7` 之上交付 **Blender 5.2 官方 MCP 选型落地与定制建模闭环**：基于零额度实测选定 **Blender Lab 官方 MCP**（`projects.blender.org/lab/blender_mcp @ v1.0.3`，需 Blender 5.1+，本机 Blender 5.2.0 LTS 实测 26 工具与只读场景查询通过）配合隔离无头 Blender 5.2 参数化模板建模引擎（`wall_segment`/`arch_wall`/`pillar`/`steps`/`window_wall`/`box_block`），绝不静默修改用户 Blender 配置，亦不接入 UE5；项目索引无损升级至 **Schema v13** 新增 `blender_modeling_task` 与无级联删除的按画布隔离追加式 `blender_modeling_audit` 表；实现 Manifest 条目 → 独立临时目录参数化建模（`taskId` + 全产物 SHA-256 校验后逐文件原子替换带尽力回滚，回滚失败明确标 `rollback_failed`/`blender_rollback_in_doubt` 并留存恢复日志供重启/后续恢复，失败绝不复用旧导出）→ 覆盖 `.blend`/导出/预览 PNG 前强制 `CreateNew` 防碰撞双重 SHA-256 备份 → 本地 EEVEE 渲染预览图回传画布「资产生产」阶段节点 → GLB/FBX 导出入库并自动回写 Manifest 资产引用与状态（`review`）闭环；Apeiform 本机 stdio MCP 工具集扩充至 **19 工具**（新增 5 个 `apeiform_blender_*` 工具，严格四元组授权、`stageNodeId` 归属与 `asset_production` + 非空 `ManifestId` 校验、参数化建模与 `execute_python` 审批快照防并发漂移重验 `mcp_approval_stale`、路径穿越/`.apeiform/*`/`outputs/*` 防护、Plan 只读、Ask 逐批确认、Auto-Safe 覆盖任意目标文件或已确认条目升 L2 权限卡、L3 任意 Python 明确标注**等同本机桌面用户不受限代码执行、无 OS 沙箱隔离**且实时桥接不提供交互场景一致性保证并在权限卡完整展示未截断代码与静态风险提示、JobObject 取消/超时整树终止进程）；`ChatGPT / Codex`（`codex app-server`）已完成端到端真实按 Manifest 条目（`A01` 拱门墙段 2×0.4×3.5m）建模、渲染、导出、回写与备份验证，其余渠道（T3 Code / Antigravity / DSH / OpenCode / Claude Code）按协议能力诚实标注；主界面保持极简 0 新增配置按钮，Blender 路径/回环桥接/官方 `blender-mcp` 白名单安装更新（原生确认+一次性票据，真实版本读取或标注未核验）收拢于设置中心「本地 Agent 渠道」与「关于与更新」。`v0.6.7` 既有 14 画布/清单 MCP 工具、作用域一键撤销与累计删除预算完整保留。

| 目录 | 职责 |
|---|---|
| `src/Apeiform.Desktop` | Windows 窗口、托盘、文件对话框、WebView2 本地界面 |
| `src/Apeiform.Backend` | 当前用户命名管道、独立后台、任务调度、MCP 授权与执行、渠道接入和本地模拟 |
| `src/Apeiform.Mcp` | 本机 stdio MCP 服务器（标准 JSON-RPC 2.0，零网络端口，短期令牌 HMAC 代理） |
| `src/Apeiform.Storage` | 项目清单、画布图、SQLite 索引、画布操作历史、任务历史与恢复 |
| `src/Apeiform.Contracts` | 桌面、后台与存储共享的消息和数据结构 |
| `packaging`、`scripts` | 安装程序和发布包构建 |

每个项目含 `project.apeiform` 清单、`canvases/` 画布文档、`assets/` 分类资产和 `.apeiform/` 本地索引。画布保存包含修订检查和跨文件恢复记录，任务保存实际提交的设置、输入及产物。撤销或删除画布节点时，共享资产与执行历史仍由项目管理。复制或迁移项目时，先退出打开该项目的软件及后台，再处理整个项目目录。
