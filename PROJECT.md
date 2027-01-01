# 项目说明

`v0.6.9` 将模块化建模流程从“阶段/确认门/资产清单节点模板”简化为用户可直接理解的节点链路：选源节点（文本/图片/多视图/模型）→ 运行 Agent 节点 → 自动生成并连接图片/模型/视频/文本结果节点。新增 `agent` 节点契约与 `AgentTaskData`/`AgentResultData`，支持 Blender 建模、模块组装、材质制作、自由任务；Blender 建模通过现有 Codex/渠道会话与 `apeiform_blender_model_item` MCP 执行，内部清单只作为隐藏数据保存参数与结果，不再暴露为画布节点。旧项目中的 `manifest`/`stage`/`gate` 节点保留原始数据并以只读“旧版节点”展示；MCP 目录停用旧阶段/确认门/清单/模板入口，并禁止新建旧节点类型。设置中心五分类改为展开/折叠分组，生成渠道/API、本地 Agent 渠道、Blender 组件全部内联管理，不再打开二级页面或弹窗。上一版本的 Blender 5.2 参数化模板、隔离执行、备份、审计、权限卡、撤销与 GLB/FBX 导出能力继续保留。

组装与材质不是提示词占位：`apeiform_blender_assemble_models` 在隔离无头 Blender 中真实导入多源模型、施加每件变换、保留层级、导出预览入库并建节点；`apeiform_blender_apply_materials` 复用现有图片渠道生成/接收 PBR 贴图，真实绑定源模型、导出预览入库并创建贴图节点组与模型节点。ProviderProfile 支持 `Enabled` 启停（旧数据缺省启用），Agent 运行使用持久化 `runId` 严格隔离重跑结果，旧 `stage/gate/manifest` 节点完全只读。


| 目录 | 职责 |
|---|---|
| `src/Apeiform.Desktop` | Windows 窗口、托盘、文件对话框、WebView2 本地界面 |
| `src/Apeiform.Backend` | 当前用户命名管道、独立后台、任务调度、MCP 授权与执行、渠道接入和本地模拟 |
| `src/Apeiform.Mcp` | 本机 stdio MCP 服务器（标准 JSON-RPC 2.0，零网络端口，短期令牌 HMAC 代理） |
| `src/Apeiform.Storage` | 项目清单、画布图、SQLite 索引、画布操作历史、任务历史与恢复 |
| `src/Apeiform.Contracts` | 桌面、后台与存储共享的消息和数据结构 |
| `packaging`、`scripts` | 安装程序和发布包构建 |

每个项目含 `project.apeiform` 清单、`canvases/` 画布文档、`assets/` 分类资产和 `.apeiform/` 本地索引。画布保存包含修订检查和跨文件恢复记录，任务保存实际提交的设置、输入及产物。撤销或删除画布节点时，共享资产与执行历史仍由项目管理。复制或迁移项目时，先退出打开该项目的软件及后台，再处理整个项目目录。
