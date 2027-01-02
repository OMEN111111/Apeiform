# 更新日志

## v0.7.5

- **紧急修复桌面 UI 通道认证失效（根因：多实例/托盘常驻与孤儿后台服务导致的内存 HMAC 密钥失配）**：
  - **单实例互斥与窗口唤醒接力（`SingleInstance.cs`、`Program.cs`、`MainWindow.cs`）**：按规范化 `DataDirectory` 隔离会话级命名互斥量（`Local\Apeiform-UI-v1-...`）与 `CurrentUserOnly` 唤醒管道；当主窗口已打开或关闭收入系统托盘后再次启动 Apeiform（含双击 `.apeiform` 项目文件）时，自动唤醒并置前既有主窗口（并安全转交项目路径），不再拉起持有不同随机密钥的第二个 UI 实例。唤醒管道绝不传输密钥，不具备后端写权限。
  - **后台 `--service` 父进程存活绑定（`--bind-parent-stdin`）**：`MainWindow.StartService()` 以显式 `ASCII` 编码经 stdin 传递 32 字节 Base64 密钥并保持管道打开至主窗口退出；`--service` 读取首行密钥（同步剥离潜在 BOM）后持续监听 stdin EOF，正常最小化到托盘时持续运行，一旦父 UI 崩溃或被强杀即刻优雅退出并释放 `service.lock` 与命名管道，彻底杜绝残留孤儿服务永久阻断后续打开。
  - **握手显式验签（Fail-Closed 提前拦截）**：`ServiceStatus` 新增向后兼容字段 `UiAuthenticated`（默认 `false`），由 `ServiceState.Dispatch` 按当前请求的 `isAuthenticatedUi` 如实返回；`BackendClient.ConnectAsync` 强制校验 `UiAuthenticationAvailable && UiAuthenticated`，遇旧版残留服务短暂重试一次后仍失配即抛出 `ui-auth-mismatch` 并给出人话恢复指引，不再静默进入半残窗口。
  - **安全边界完整保留 + 错误提示改人话**：完整保留 32 字节内存密钥经 stdin 传递、每帧 HMAC-SHA256、RFC 6479 单调滑动窗口防重放与未认证 fail-closed 机制（MCP 通道仍无法冒充 UI 或自批确认门）；将 `ServiceState.cs`、`BackendClient.cs`、`MainWindow.cs`、`app.mjs`、`locale.mjs` 中所有内部术语提示统一改为人话，明确告知原因与恢复操作。
- **版本同步与回归验证**：`Directory.Build.props`、桌面/MCP 版本兜底、关于页、README、PROJECT 同步 `0.7.5`；新增 `scripts/verify-v075.mjs` 行为级回归（覆盖认证握手成功、未认证 fail-closed 拒绝、确认门防冒充、失配密钥拦截、旧无认证服务拦截、父进程退出自动清理后台服务与双启动单实例唤醒），并通过实机全项操作验证。

## v0.7.4

- **节点参数与外置悬浮详情按钮**：恢复文本、图片/模型/视频、图片/多视图/三维/视频生成器、多视图与 Agent 节点的可调整参数默认常驻可见；仅只读详情与元信息折叠至详情区。详情按钮移至卡片外右上角悬浮圆形按钮（与图片结果节点历史按钮一致，双按钮并排防重叠），选中节点时出现。
- **API 生成渠道升级迁移与容错**：`Program.cs` 与 `ProviderRegistry` 新增安装版/便携版数据目录无损迁移（仅在目标目录尚无 `accounts.json` 且非显式 `--data-dir` 时原子迁移，不改原文件）；`ProviderRegistry` 读取改用兼容多余字段的宽容反序列化，并新增 `accounts.json.bak` 备份与损坏兜底读取，升级不再丢失渠道。
- **本地 Agent 渠道卡片 UI 重做与卡内提示**：移除顶部固定验证横幅与下拉列表外壳；已添加渠道直接以圆角矩形卡片展示（收起态仅显示状态灯珠绿/红、渠道名、验证按钮、删除按钮、启用开关；未添加渠道不显示）。点击卡片展开内部模型配置：模型列表、添加模型、获取可用模型、每模型单独验证与每模型可调参数（上下文窗口、最大输出 token、输入类型文本/图片、推理等级档位 `low/medium/high/xhigh/max` 增删，仅显示该渠道真实接通的参数）。所有验证与操作反馈内联至对应渠道卡片或模型条目内，带名称、可关闭且成功 8 秒自动消失。
- **真实可用性验证与文案清查**：移除「已识别，首次使用时验证」「本机没有可自动列出的模型……」等含糊文案；验证按钮改为发送 1 条极短测试消息（界面明确提示消耗）真实校验可用性并落盘 SQLite Schema v7，状态严格只显示可用（绿）或不可用+明确原因（红）。
- **Agent 节点与会话联动**：Agent 节点渠道下拉仅显示已添加且启用的渠道及其模型；每模型推理等级档位、上下文窗口预算、最大输出 token 与图片输入能力真实接通到 Agent 节点、Agent 面板和对应适配器执行层。
- **版本同步与回归验证**：`Directory.Build.props`、MCP/桌面兜底版本、关于页、README、PROJECT 同步 `0.7.4`；新增 `scripts/verify-v074.mjs` 覆盖渠道升级迁移、卡片结构、卡内提示、节点参数、外置悬浮按钮与 Agent 节点渠道过滤。

## v0.7.3

- **画布选区治理**：画布根容器 `user-select: none`（输入框恢复文本选择）；`pointerdown`、空白点击、Esc、框选和逻辑选区切换统一清除 DOM 原生选区，拖动画布/节点不再产生蓝色文字高亮。
- **节点信息极简**：文本、生成器、图片/模型/视频、多视图、Agent、任务输出节点默认只显示结果与必要状态；选中后右上角详情按钮打开完整参数面板，避免节点内部信息堆叠。
- **失败节点恢复**：提交前校验空提示词并定位缺失文本节点；失败节点显示人话原因与「重试 / 编辑参数 / 查看任务」直达按钮；任务面板与失败节点双向定位，空历史提供「查看进行中 / 打开生成器」入口。
- **同类修复**：空图片/视频节点增加导入按钮；全局错误条 8 秒自动折叠并保留「错误详情」重开；输出节点放置增加碰撞避让；多视图默认视角改为建筑常用（不含 bottom、含 back）；数量 >1 显示编号拆分预览/警告；缩放较小时显示只读提示并可定位选中节点；长标题保留完整 tooltip；删除节点标注可撤销并给出撤销提示。
- **版本同步**：`Directory.Build.props`、MCP/桌面版本兜底、前端关于页同步 `0.7.3`；新增 `scripts/verify-v073.mjs` 覆盖画布治理断言。

## v0.7.2

- **OpenCode ACP 接入 Apeiform MCP**：`AgentSessionManager` 为 OpenCode 会话签发短期 MCP 授权；`OpenCodeAdapter` 通过 `OPENCODE_CONFIG_CONTENT` 注入本地 stdio `apeiform` 服务，使用 `{env:APEIFORM_MCP_TOKEN}` / `{env:APEIFORM_MCP_DATA_DIR}` 引用，令牌仅存在于子进程内存环境变量；`AcpClient` 支持按会话传入环境变量。
- **OpenCode 模型选择**：`OPENCODE_CONFIG_CONTENT` 同时写入当前会话选择的模型，支持 `opencode models` 返回的 `magpie/group/deepseek-v4.1-flash`、`magpie/group/kimi-3.1-pro`、`magpie/group/glm-5.4` 等；`OpenCodeRuntimeSession.ModelId` 返回实际模型，切换模型会重建会话。
- **支持矩阵与文档**：设置页渠道支持矩阵将 OpenCode 标为支持本地 stdio MCP 注入；README、PROJECT 同步 v0.7.2 说明。
- **版本同步**：`Directory.Build.props`、桌面/MCP 版本兜底、前端关于页统一为 `0.7.2`。
- **设置中心治理**：新增「MCP 与建模」分类，将本机 MCP 与 Blender/官方 MCP 建模接入从本地 Agent 渠道移出；设置内安装/添加改为原地执行和极简「成功 / 失败+原因」反馈，日志默认折叠；T3 支持按当前项目探测与手动填写模型 ID；渠道向导逐项阻断并区分「仅保存 / 保存并启用」；清理个人标识，补齐存储路径复制/打开目录、生成渠道删除取消/超时与保存下一步提示。
- **验证**：`dotnet build Apeiform.slnx -c Release` 0 警告 0 错误；Web ES 模块 `node --check` 全部通过；`scripts/verify-v072.mjs` 与既有回归脚本通过；OpenCode 本地 MCP 连通性经 `opencode mcp list` 验证（`apeiform connected`）。

## v0.7.1

- **移除本地模拟生成链路**：删除 `SimulationArtifacts`、内置 `simulation.webm`、调度器模拟完成路径、`sim-standard` / `sim-fast` 伪模型、生成器情景状态机，以及画布节点、图片/模型/视频工具、任务历史、费用汇总中的 `local-simulation` 入口。新生成器不再默认绑定模拟渠道，渠道和模型为空时必须由用户选择真实渠道；未配置渠道时不提交任务、不产出占位结果。
- **同步清理 MCP 与契约**：`GeneratorSettings` 移除 `Scenario` 字段；MCP `apeiform_create_nodes` / `apeiform_update_node` 不再接受 `scenario`，`generator.channel` 仅允许真实渠道标记 `provider`；工具默认生成的未配置生成器不再伪造本地渠道。历史任务和旧画布中的旧字段继续由 JSON 兼容读取。
- **旧项目只读降级**：旧画布中的历史模拟节点可正常打开，历史成功/失败任务保留在任务面板；旧模拟任务在调度器下次推进时标记为 `legacy-channel-removed`，不执行、不生成资产、不可重试。旧任务费用汇总不再显示“模拟费用”。
- **初审返工**：`canRun` 对空 provider binding 返回 `false`；任务面板对无 provider 的旧任务禁用重试并显示“旧版渠道已停用”；恢复旧任务输入时将已停用渠道重置为未选择真实渠道；提交前同时校验渠道与模型；兼容验证补充旧任务重试拒绝与旧 `local-simulation` 生成器提交拒绝断言。
- **保留真实功能**：真实 API / ComfyUI 生成渠道、FFmpeg 本地转换/增强、图片裁剪、缩放、抠色、格式转换、Blender 参数化模板、真实建模/材质/组装/验收导出均保留。组件“干跑”仍作为安装前白名单与命令校验保留，并明确标注为 `Dry-run validation`，不冒充真实安装。
- **版本同步**：`Directory.Build.props`、README、PROJECT、CHANGELOG、桌面/MCP 版本兜底、前端关于页统一为 `0.7.1`。
- **验证**：`dotnet build Apeiform.slnx -c Release` 0 警告 0 错误；`pwsh -File scripts/verify-v071.ps1 -RunSynthetic` 通过（含 `verify-v071.mjs`、`verify-v070.mjs`、`verify-v069.mjs` 与旧模拟 JSON/任务兼容重开）；全部 Web ES 模块 `node --check` 通过；本次清理未发送任何付费生图或真实 Agent 回合，费用为 0。
- **实机证据**：`Design_Docs/ui-0.7.1/` 保存主界面、添加节点菜单、设置页与生成器渠道状态的 `REAL` 截图；`AUDIT.md` 与 `GREP_RESIDUALS.md` 记录逐项审计、残留 grep 解释、构建与合成验证输出。

## v0.7.0

- **Blender 全链路闭环（简化节点体系）**：跑通「文本 + 图片生成器 → 建筑整体图 → 文本 + 多视图生成器 + 整体图 → 多视图节点 → 文本 + 图片生成器 + 多视图 → 多张模块图节点 → Agent 批量建模 → 模型节点 → Agent PBR 材质 → 贴图节点组 + 模型节点 → Agent 组装 → 模型节点 → Agent 验收导出」。结果只落图片、多视图和模型节点；未产生 `stage` / `gate` / `manifest` 节点。
- **多视图与多图扇出修复**：JSON API 请求模板不支持 `{{count}}` 时，`Count=N` 自动扇出为 N 个独立排队任务，每个任务只请求 1 张并通过 `SubmissionGroupId` 保持同一提交幂等；编号清单（`1.`/`2.`/`3.`）会逐任务匹配成对应模块提示，避免一次多张生成重复随机变体。无编号清单时自动补充输出序号。任务输出节点被后续生成器或 Agent 引用时会自动物化进画布图，修复动态图片/模型结果节点连线保存被存储校验拒绝的断点。
- **批量 Agent 建模与失败重试**：Agent 节点新增「批量 Blender 建模」任务，任务说明按 `代码 | 模块名 | 模板 | 长x宽x高m | 说明` 每行一个模块（最多 8 个）。新增 MCP 工具 `apeiform_blender_model_items`：逐模块顺序排队、每项新建并连接一个模型结果节点、单个失败默认自动重试 1 次且不阻断其余模块；Agent 节点内显示模块队列、状态、实际尝试次数、路径和错误，并将队列状态回写画布。新增「验收导出」任务和 `apeiform_blender_acceptance_export`：隔离 Blender 整理 `Apeiform_Acceptance` 集合，导出 GLB/FBX、渲染预览、打包贴图保存 `.blend`，校验每个暂存产物并把三条路径回写到最终模型节点。
- **组装吸附、材质命名与绑定修复**：`apeiform_blender_assemble_models` 新增 `gridUnitMeters`、`snapToGrid`、`alignToGround`，在 Blender 中按网格取整每件位置并将总成最低点贴地，组装参数与报告持久化。材质脚本固定使用 `M_Apeiform_PBR` 与 `Apeiform_BaseColor` / `Apeiform_Normal` / `Apeiform_Roughness` 节点和图像名，校验每个请求贴图都已真实连接 Principled BSDF，保存前 `pack_all()` 打包贴图；复用同一贴图资产时不再重复创建图片节点，但会把复用贴图连到每个材质结果模型。Agent 材质支持检测已连入的规范命名 PBR 贴图节点并直接传 `textureAssets`，避免无意义重复生成；未提供现成贴图时按已知单价选择最便宜的已启用图片渠道，演示与冒烟只使用已添加 API 渠道。
- **节点与设置 UI 修复**：Agent 节点默认高度提高到 600，模型结果节点 360、验收结果节点 460；字段区改为 `minmax(0, 1fr)` 单列，长导出路径在卡片内完整换行，不再横向截断。批量建模 Agent 新增可滚动队列列表与状态徽标，运行按钮固定在底部可见；Agent 验收结果完整显示 GLB、FBX、`.blend` 三条路径。设置添加表单的 `.provider-actions` 移除负底部外边距并恢复底部 20px 安全间距，修复提交区贴底过紧。全部新增样式只使用既有 `:root` 语义令牌。
- **安全与兼容**：新增工具沿用 Plan 只读、Auto-Safe L1 自动放行、L2 权限卡、L3 完整代码权限卡边界；批量建模逐项走单模块原有风险判定，不扩大权限。验收导出新文件为 L1、覆盖为 L2；批量子调用不向 Agent 泄漏多个重复响应但保留逐项操作审计和整回合撤销。`AgentTaskData.BatchItems`、生成任务 `SubmissionGroupId`、`AgentResultData` 多格式路径字段均为向后兼容可选字段；旧项目与只读旧 `stage/gate/manifest` 节点继续保留。
- **版本同步**：`Directory.Build.props`、桌面版本兜底、MCP 版本兜底、前端默认版本与关于页统一为 `0.7.0`。
- **合成验证**：`dotnet build Apeiform.slnx -c Release` 0 警告 0 错误；`node scripts/verify-v070.mjs` 通过，覆盖批量解析、提示词、扇出/提交组、吸附/命名/导出源码、响应式队列、零 `innerHTML`、`:root` 外 0 硬编码色；`scripts/verify-v070-blender.ps1 -RunBlenderSynthetic` 输出 `V070_SYNTHETIC_PASS`（真实 Blender）：3 模块批量队列注入首个失败后自动重试一次并全部建节点、0.25m 网格吸附/贴地、3 张贴图复用不重复建节点且绑定 `M_Apeiform_PBR`、验收导出 GLB/FBX/.blend/预览并回写、Count=3 无 `{{count}}` 渠道扇出 3 个单图任务且编号提示各匹配一个模块。
- **真实端到端演示（原预算 4 回合，最终 8/4，超支 4）**：在 `Design_Docs/ui-0.7.0/demo-project` 隔离示例项目，产品内 Codex `gpt-6-luna` 先完成批量建模、材质、组装、验收导出 4 个回合。初审返工追加：第 5 回合材质首次运行成功，但 Agent 会话历史复用了旧贴图，预览仍是旧拼图贴图，判定 B4 不通过；第 6 回合重置会话并显式传入新石材资源 ID 后通过；第 7 回合按 0.1m 网格重新组装，实测 `4.8×1.6×3.5m`，墙段相接、台阶居中贴墙；第 8 回合重新验收导出。部分自动化启动按钮/渠道加载失败发生在回合开始前，没有创建任务，不计入真实回合。图片方面，原演示成功 6 张（Seedream 5.5，1K/JPEG），另有 1 个 `unknown / submission-interrupted` 请求可能重复计费；初审返工仅使用最便宜可用 Seedream 5.0 Flash 最小 1K/JPEG，新生成 front、left、A01 与左侧修正共 4 张（首次 left 仍被模型画成正立面，单独补生 1 张 90° 侧视图）。累计成功图片 10 张、未知请求 1 个（至少 11 次请求，新增付费 4 张）；供应商未返回实际金额字段，`actualCost=null`，不伪造费用。返工期间未使用本地 ComfyUI/Krea 生图。
- **实机证据**：`Design_Docs/ui-0.7.0/` 保存 16 张最终状态整窗 `1270×810 REAL` 截图（无重叠全景 `00-full-canvas-REAL.png`、整体/多视图/模块拆分/建模/材质/组装/验收各步节点特写，以及设置添加表单底部间距）、`final-project-inspect.json`（26 节点、40 连线、11 个图片任务、13 个 Blender 任务、4 个最新 Agent 结果、0 节点重叠、0 哈希标题、0 旧阶段节点）、`PRODUCT_FILES.md`、`OPERATION_LOG.md` 与 8 张 Blender 实际渲染 `blender-previews/*.png`。演示项目与证据均在本地忽略目录，未提交。
- **初审阻断修复**：批量建模子调用不再发送未闭合的运行中工具卡；Plan、拒绝和跨画布前置失败均 fail-closed，全部失败返回明确失败而不是成功；结果节点自动避让占用区，画布与演示布局无重叠；旧模块任务输出记入隐藏列表，重开项目不再出现覆盖新模块图的幽灵节点；多视图提示词与回填校验要求单图、槽位与标签一致；模型结果节点与 Agent 运行区域完整显示路径和按钮；程序化无缝石材替换旧拼图贴图，材质预览改为真实浅灰石材观感。
- **复审零成本修复**：演示预览导出按任务创建时间升序遍历，最新任务最后写入，避免倒序旧任务覆盖新图；已重新同步 `material-A01/A02/A03`、`assembly`、`acceptance` 5 张预览并核对大小、时间与 SHA-256。材质复用已有贴图且覆盖已有产物时，权限卡标题包含“覆盖”，使前端风险提示正确标为 L2。
- **后续测试渠道策略（2027-01-01 16:25 用户指令）**：收尾复查确认本次隔离数据已清理、无本地 ComfyUI/Krea 进程或 8188 监听、演示项目无活动生成任务。后续真实演示/冒烟脚本的隔离数据目录只复制已添加 API 渠道并过滤 `comfyui`/`comfy-v2`，图片生成一律使用最便宜可用 API 渠道、最小数量与尺寸；费用或未知扣点继续如实写入 CHANGELOG 与验收报告。Blender 无头轻量操作可继续，脚本不杀用户其他进程。
- **遗留/说明**：本机免费 Krea2 工作流对 8GB VRAM 的模型初始化不稳定，未纳入正式演示；图片渠道实际费用字段仍由供应商决定，Apeiform 继续显示未知而不伪造金额。未新增 UE5/Unreal 或混元预设改动。

## v0.6.9

- **节点体系简化**：画布添加菜单只保留文本、图片、图片生成器、多视图、多视图生成器、三维生成器、模型、视频、视频生成器、Agent、分组 11 个用户语言入口；移除 `stage`（生产阶段）、`gate`（人工确认门）、`manifest`（资产清单）节点和“一键创建模板”的 UI 创建路径，旧节点禁止复制/粘贴生成新实例。
- **新增 Agent 节点**：节点内提供任务类型（Blender 建模 / 模块组装 / 材质制作 / 自由任务）、任务说明、本地 Agent 渠道与模型选择、运行/停止、状态进度和结果摘要；输入来自连入或选中的图片/多视图/模型/文本源节点，运行后自动新建并连接现有图片/模型/视频/文本结果节点，源节点不被修改；重跑保留旧结果节点。
- **Blender 建模改由 Agent 节点触发**：通过现有会话渠道适配器和 Apeiform MCP 调用 `apeiform_blender_model_item`，内部自动创建并维护隐藏的 Manifest 数据条目（仅保存模板参数、尺寸、导出与预览引用，不再作为画布节点展示）；模型结果节点显示预览图、导出路径与实测尺寸，继续复用 Blender 5.2 参数化模板、隔离执行、备份、审计、权限卡与回合撤销。
- **MCP 目录同步收紧**：停用并移除 `apeiform_list_stages_and_gates`、`apeiform_manifest_list`、`apeiform_manifest_get`、`apeiform_instantiate_workflow_template`、`apeiform_manifest_write_item` 的可达入口；`apeiform_create_nodes` 不再允许 `stage` / `gate` / `manifest`，新边不再允许 `gate`；Blender 建模工具新增 `agentNodeId` 用于在同一回合内新建并连接模型结果节点，保留 L1/L2 覆盖与 L3 任意 Python 权限卡边界。
- **旧项目兼容策略**：不迁移、不删除旧项目中的 `stage` / `gate` / `manifest` 节点及其字段；打开时以“旧版节点（只读）”展示，隐藏创建/审批/清单编辑入口，原数据完整保留。Manifest 后端表和审计继续保留，作为 Blender 建模内部参数与结果存储。
- **模块组装/材质制作真实工具链**：新增 `apeiform_blender_assemble_models` 与 `apeiform_blender_apply_materials`。组装在隔离无头 Blender 中导入多个源模型、保留层级并施加每件位置/旋转/缩放、导出 GLB/FBX、渲染预览、入库并新建 `AgentResult` 模型节点；材质复用现有图片生成渠道生成 PBR 贴图（或接收已有贴图资产），贴图入库后创建图片节点组，再经 Blender Principled BSDF 真实绑定、导出、入库并新建模型节点。无渠道/生成失败/Blender 失败均诚实报错，不伪造节点；覆盖已有目标升 L2 权限卡。
- **设置中心扁平化**：五分类内容均使用展开/折叠分组；生成渠道/API 的列表、添加、编辑、删除、启停直接在“生成渠道 / API”面板内联完成；本地 Agent 渠道与 Blender 组件同样内联管理，移除生成渠道和组件确认的二级对话框（保留原生确认与文件选择器）。
- **生成渠道启停与实机修复**：`ProviderProfile` 新增 `Enabled`（旧配置缺省迁移为启用），列表提供内联编辑/启停/删除，停用渠道拒绝新任务；providers 概览初始化和刷新必渲染，打开生成渠道标签/展开区时刷新，内联区默认展开；组件确认面板按触发表单动态挂载到当前 Tab/分组，Tab 2 与 Tab 5 均立即可见。
- **Agent 运行可靠性与旧节点只读**：运行前强制保存 Agent 节点、源连线、内部 Manifest 与 `runId`，重跑兜底严格按 `itemId` + 完成时间（建模）或 `runId` + 模板类型（组装/材质）过滤，严禁复用历史导出；停止/取消与项目切换不再跨画布回写；渠道/模型新增“跟随会话面板（默认）”，运行不覆写面板选择。旧 `stage/gate/manifest` 节点右键禁用复制/剪切/重命名、`beginRename` 拦截、MCP `update_node` 拒绝修改，旧 Manifest 卡片和回合摘要移除失效引导与清单术语。
- **MCP 清理与单次日志**：移除全部停用工具的定义、校验器和 Handler，`list_nodes` 返回 `agent`/`agentResult`，画布概览不再返回 manifests；`blender_model_item` 单次调用只写一条 opLog；并发删除 Agent 节点使用 `FirstOrDefault` 安全处理；版本兜底全部改为 `0.6.9`。
- **命名与文案**：主菜单、Agent 节点、旧节点降级提示、设置分组和渠道不可用原因统一为用户语言；T3 Code / Antigravity / DSH / OpenCode / Claude Code 按实际能力标注不可用原因，只有支持每会话 MCP 注入且已就绪的渠道可选运行。
- **返工第 2 轮（前端与通知）**：`providers.available/canRun/localWorkflows` 过滤已停用渠道，设置统计卡即时刷新且不再计入停用渠道；生成器渠道下拉与已注册工作流不再出现停用渠道；概览删除首次提示写入可见 `#provider-list-feedback`，删除按钮取消右推并改为柔和危险次级按钮；编辑/启停按钮改为带边框次级按钮；修复“多视图生成器”命名、Agent 空闲进度条隐藏与原生白色轨道、默认节点标题接入 locale；清理 `apeiform_create_nodes` 旧节点不可达分支，并为组装/材质建结果节点补发 `canvas.saved` 实时事件。
- **验证**：`dotnet build Apeiform.slnx -c Release` 0 警告 0 错误；`node --check` 全部 Web ES 模块通过；`scripts/verify-v069.ps1 -RunSynthetic` 通过，覆盖 11 项菜单断言、旧项目 `stage/gate/manifest` 节点重开不丢数据、旧 provider 默认启用迁移、Agent 节点持久化、MCP 移除/新增目录断言、设置无二级入口断言；`scripts/verify-v069-blender.ps1 -RunBlenderSynthetic` **真实 Blender 通过**：两个合成 GLB 实际组装导出入库并建 Agent 连线模型节点，三张合成贴图实际绑定 Principled BSDF、导出、入库并建贴图节点组+模型节点。实机 `REAL` 截图均为整窗 `1270×810` 存 `Design_Docs/ui-0.6.9/`，旧 `SYNTHETIC` 与失败截图已删除。
- **真实冒烟（总预算 4/2，已用 4/4，第 4 回合通过）**：前两次独立 harness 回合因未启动后台服务/旧 Debug MCP 失败；第 3 个回合因内部条码 `MYCN...` 非法失败（已修为 `A####`）。返工第 2 轮协调者追加第 4 个受控回合，先在真实应用中完成零额度预检：后台命名管道存活、`Apeiform.Mcp.exe` initialize/tools/list 返回 0.6.9 工具目录、临时项目图片+文本源节点连入 Agent 节点、渠道固定 Codex `gpt-6-luna`、权限模式 Auto-Safe；运行前 `await save()` 生效并生成合法条码 `A4869`。Codex 实际调用 `apeiform_blender_model_item(agentNodeId=...)` → Blender 5.2 导出 `modeling/modules/A4869/A4869.glb` 与预览图 → 自动创建并连接模型结果节点（预览、导出路径、实测 `2×0.4×3.5m` 可见）→ Agent 节点状态“已完成”；`scripts/smoke-v069.ps1 -ConfirmValidation` 输出 `SMOKE_VALIDATION_PASS`（result node `ace02dfe-3449-40da-afc5-75f1808b605d`）。预算超支 2 回合已如实记录，临时项目验完清理。
- **遗留**：模块组装/材质制作已由本地真实 Blender 合成验证通过，但尚未执行真实 Agent 回合；真实冒烟预算已耗尽，不再追加。

## v0.6.8

> 终审加固（Kimi 3.1 Pro 终审 3 项恢复日志加固全闭环，**0 新增真实模型回合**，全量零额度合成验证扩充至 **30/30** 通过）：
> - **恢复日志仅相对路径 + 身份/哈希/代次校验 + 异常隔离**：恢复日志升级至 `SchemaVersion=1`（含 `JournalId`/`Generation`/`ProjectId`/`TaskId`），彻底移除 `FinalAbsolutePath`/`BackupAbsolutePath`，仅存项目相对路径（备份源限定 `modeling/backups/`）及预期当前产物与预期备份 SHA-256；重放时拒收任何含绝对路径字段、版本不符、跨项目 `ProjectId`、任务身份不匹配、路径越界或命中符号链接/联结目录（ReparsePoint）的日志并移入 `blender-recovery/quarantine/` 隔离留痕，零文件修改。
> - **按项目串行恢复 + 产物哈希冲突保护 + 代次校验删日志**：新增按项目串行化锁 `_recoveryLocks[manifestPath]`（与统一项目锁 `WithProjectAsync` 固定单序嵌套、所有文件恢复/核验/对账/删日志均在锁内完成），消除后台恢复与建模提交并发竞态；恢复前比对磁盘当前文件 SHA-256 与日志 `ExpectedCurrentSha256` 及备份 `ExpectedBackupSha256`，若目标已被新文件替换或备份哈希失配，保留日志与新文件不覆盖并记录 `rollback_conflict`；删除日志前复核磁盘 `(JournalId, Generation)` 一致。
> - **条件终态对账 + 审计幂等去重**：`ProjectStore` 新增 `GetBlenderModelingTask`、`TryReconcileBlenderModelingTaskTerminalState`（条件 `UPDATE ... WHERE status IN (...)` 且校验 `manifest_id`/`item_code`/`blend_rel_path` 身份，绝不覆盖已 `succeeded` 等终态）与 `AppendBlenderModelingAuditIdempotent`（按 `(JournalId, Generation, action, outcome)` 派生确定性 UUID + `INSERT OR IGNORE` 幂等去重）。
>
> 复审二轮修复（Kimi 3.1 Pro 复审 3 项残留 + 1 建议全闭环，**0 新增真实模型回合**，全量零额度合成验证扩充至 **30/30** 通过）：
> - **B1 残留（`execute_python` 审批目标快照）**：新增 `BlenderPythonApprovalSnapshot`；`McpToolExecutor.HandleBlenderExecutePythonAsync` 审批前在项目锁内采集目标 `.blend` 存在性/大小/SHA-256 并随权限卡展示，`ExecutePythonAsync` 在创建备份/执行前重验快照，若审批与执行期间文件出现、消失或内容漂移一律 fail-closed 抛 `mcp_approval_stale`；`useLiveBridge=true` 时在工具目录与权限卡明确标注后端无法绑定或核验交互式 Blender 窗口内当前打开场景、不能提供审批前后一致性保证。
> - **B2 残留（回滚 fail-closed + 恢复日志与自动恢复）**：Step 3 改为诚实的**逐文件原子替换 + 尽力回滚**，绝不吞掉回滚异常；任一文件回滚失败即落盘待恢复日志（`blender-recovery/task-<id>.json`）、将任务与审计标记为 `rollback_failed` 并抛出 `blender_rollback_in_doubt` 逐项报告每个未恢复路径与对应备份路径；新增 `RecoverPendingJournalsAsync` 在打开项目、查询任务及启动新建模时自动重放恢复并写 `rollback_recovered` 审计，仅当全部文件还原且 SQLite 对账成功后删除恢复日志；前端阶段节点状态徽标同步支持 `rollback_failed` / `cancelled`。
> - **I1 残留（终态持久化真实返回值与 `terminal_persist_failed`）**：`PersistTerminalFailureAsync` 改为 3 次重试并返回真实持久化结果（不再吞错、不再无条件置 `terminalWritten=true`）；重试仍失败时落盘待恢复日志并向调用方明确抛出 `terminal_persist_failed`，后续打开项目/查询任务时经 `RecoverPendingJournalsAsync` 自动将遗留 `running` 记录对账为真实终态；文档不再宣称「彻底消除全部僵尸任务」。
> - **建议项（`stageNodeId` 阶段类型与清单绑定校验）**：`ValidateStageNodeOwnership` 补齐校验 `stageType == "asset_production"`（不符拒 `invalid_stage_node`）且 `stage.ManifestId` 非空并与目标清单一致（为空或不符拒 `mcp_manifest_mismatch`），与现有桌面生产节点 UI 及工作流模板完全兼容。
>
> 审查修复（Kimi 3.1 Pro 只读审查 3 阻断 + 5 重要 + 1 建议全闭环，**0 新增真实模型回合**，全量复跑零额度合成验证 `B01`–`B15` + 审查反例 `R01`–`R12` 共 **27/27** 全部通过）：
> - **阻断 B1（审批后状态漂移绕过）**：`McpToolExecutor.HandleBlenderModelItemAsync` 在审批前采集条目 `Revision`、`ContentSha256`、已确认态及全部目标文件指纹（`BlenderFileFingerprint`）构成 `BlenderModelingApprovalSnapshot`；`BlenderModelingService.RunModelingAsync` 在 Step 1（运行 Blender 前）与 Step 3（替换文件/回写 Manifest 前同一项目锁内）双重重验，凡审批与最终提交间出现条目并发修改、转为已确认或磁盘新增/变更目标文件均 fail-closed 抛出 `mcp_approval_stale`（0 产物落盘、0 清单回写），要求重新发起 L2 权限卡。
> - **阻断 B2（预览 PNG 覆盖保护缺口 + 失败残留旧导出复用）**：将 `.blend`、导出模型（`.glb`/`.fbx`）与预览 PNG 全部统一纳入覆盖检测与 L2 升级门控（仅存在预览 PNG 亦阻断静默 L1 覆盖）；每次建模运行写入独立临时目录（`blender-temp/stage-<taskId>/`），由后端校验返回 `taskId` 与全部产物 SHA-256 后方对既有目标执行 `CreateNew` 备份并逐文件原子替换（`AtomicPromoteFile`）带尽力回滚（回滚失败 fail-closed 转 `rollback_failed`/`blender_rollback_in_doubt` 并留存待恢复日志），失败/中断绝不复用旧导出或残留预览并清理临时目录。
> - **阻断 B3（L3 任意 Python 权限边界诚实标注与完整展示）**：彻底移除对 L3 任意 Python 执行的「受控/隔离」误导表述，在工具目录、权限卡、操作日志、前端 `agent-pane.mjs`/`locale.mjs` 与文档中统一明确标注「**等同本机当前桌面用户完整权限执行不受限 Python 代码（无 OS 沙箱隔离）**」，静态扫描明确降格为**仅作审批提示、非安全防护边界**；修复 `agent-pane.mjs` 中 `inferToolRisk` 归类（`apeiform_blender_execute_python` → `L3`、覆盖/已确认建模 → `L2`、只读工具 → `L0`），权限卡新增高危边界警示框、高危命中显著提示并**完整未截断**展示整段待执行 Python 代码。
> - **重要 I1（任务终态持久化与失败恢复）**：将 `RunModelingAsync` 持久化 `running` 之后的全部建模/后处理/提交逻辑包裹于统一 `try/catch/finally`，经 `PersistTerminalFailureAsync`（最多 3 次重试并返回真实写入结果）落盘 `failed`/`cancelled`/`rollback_failed` 终态与审计；重试仍失败时落盘待恢复日志供后续/打开项目自动对账，并明确抛出 `terminal_persist_failed`（不吞错、不伪造已落盘）。
> - **重要 I2（取消/超时整树终止进程 + 桥接超时说明）**：显式持有 `ManagedProcessLifetime.Own(proc)` 返回的 `SafeFileHandle` JobObject 句柄，取消/超时/异常时调用 `TerminateProcessTree` 终止整棵 Blender 进程树并回收句柄；`BlenderMcpBridgeClient` 与权限卡/工具描述同步注明实时桥接客户端超时不会撤销已在 Blender 中启动执行的代码。
> - **重要 I3（备份防碰撞 `CreateNew` + 双重 SHA-256）**：`BackupFileCreateNew` 改为 `{safeBase}_{yyyyMMdd_HHmmss_fff}_{taskId8}_{rand8}{ext}` + `FileMode.CreateNew`（冲突重试），校验备份文件 SHA-256 与原文件预读哈希一致并复核原文件未在复制期间被并发改写；导出与预览覆盖前同样执行备份。
> - **重要 I4（审计按画布隔离，Schema v13）**：项目库无损升级至 **Schema v13**，`blender_modeling_audit` 新增 `canvas_id` 列及索引并迁移回填既有 v12 记录；`ListBlenderModelingTasks` 严格按 `canvas_id` / `manifest_id` / `stageNodeId` 过滤审计，`ExecutePythonAsync` 同步持久化 `canvasId`，消除跨画布审计混入。
> - **重要 I5（`blender-mcp` 真实版本核验）**：废除硬编码 `v1.0.3` 显示，`DetectBlenderMcpInstalledAsync` 优先读取 `uv tool list` 或只读读取 `.dist-info/METADATA` 获取真实版本，无法核验时诚实显示「已安装（版本未核验）」。
> - **建议项（`stageNodeId` 归属校验）**：新增 `BlenderModelingService.ValidateStageNodeOwnership`，`HandleBlenderListTasksAsync`、`HandleBlenderModelItemAsync`（权限卡之前）及后端 `RunModelingAsync`/`ListTasksAsync` 统一校验 `stageNodeId` 归属绑定画布、节点类型为 `stage` 且 `stageType == "asset_production"`、`stage.ManifestId` 非空且与目标 `manifestId` 一致（违规分别拒 `mcp_canvas_mismatch` / `invalid_stage_node` / `mcp_manifest_mismatch`）。

- **Blender MCP 选型结论与零额度实测**（[BlenderMcpBridgeClient.cs](src/Apeiform.Backend/Blender/BlenderMcpBridgeClient.cs)、[BlenderModelingService.cs](src/Apeiform.Backend/Blender/BlenderModelingService.cs)、[AgentComponentManager.cs](src/Apeiform.Backend/Agents/AgentComponentManager.cs)）：
  - **选定路线：Blender Lab 官方 MCP（`https://projects.blender.org/lab/blender_mcp @ v1.0.3`，GPL-3.0-or-later，需 Blender 5.1+）+ Apeiform 隔离无头 Blender 5.2 参数化模板执行**；不采用社区 `mcp-for-blender`（`v2.7.1`，非官方且混杂 Poly Haven / Sketchfab / Hyper3D 外部服务与遥测开关）；明确不接入 UE5。
  - **零额度实测证据（本机 Blender 5.2.0 LTS，隔离临时 `BLENDER_USER_RESOURCES` 目录，0 修改用户 Blender 配置）**：官方扩展 `mcp` 1.0.0 在隔离目录安装成功（`STATUS Installed "mcp"`），`blender --background --online-mode --command blender_mcp --host 127.0.0.1 --port 19876` TCP 桥接就绪，官方 `blender-mcp --transport stdio` 握手通过并暴露 **26 个工具**（含 `execute_blender_code` / `execute_blender_code_for_cli` / `get_objects_summary` / `get_object_detail_summary` / `get_blendfile_summary_*` / `render_thumbnail_to_path` / `render_viewport_to_path` / `get_python_api_docs` / `search_api_docs` 等），只读查询 `get_objects_summary` 与 `get_blendfile_summary_datablocks` 实测返回完整场景与数据块摘要。
  - **零静默改配置与官方白名单安装**：所有 Apeiform 探测与无头建模进程均通过 `--factory-startup` + 临时隔离 `BLENDER_USER_RESOURCES` 运行，绝不修改用户 `%APPDATA%\Blender Foundation\Blender\5.2`；官方 `blender-mcp` CLI 安装/更新纳入 v0.6.6 白名单（`uv tool install --force --from git+https://projects.blender.org/lab/blender_mcp.git@v1.0.3#subdirectory=mcp blender-mcp`），须经桌面原生确认弹窗核销 60s 一次性摘要票据；若用户需在交互式 Blender 窗口启用官方扩展，设置页明确给出手动一步指引。
- **新增 Blender 5.2 参数化定制建模闭环与 SQLite Schema v13 留痕**（[Blender.cs](src/Apeiform.Contracts/Blender.cs)、[BlenderTemplateScripts.cs](src/Apeiform.Backend/Blender/BlenderTemplateScripts.cs)、[ProjectBlender.cs](src/Apeiform.Storage/ProjectBlender.cs)、[ProjectStore.cs](src/Apeiform.Storage/ProjectStore.cs)、[SqliteDatabase.cs](src/Apeiform.Storage/SqliteDatabase.cs)、[AgentChannelRegistryStore.cs](src/Apeiform.Storage/AgentChannelRegistryStore.cs)）：
  - 支持 6 类参数化建筑/模块模板（`wall_segment` 墙段、`arch_wall` 拱门墙段、`pillar` 柱体、`steps` 台阶、`window_wall` 窗洞墙段、`box_block` 灰盒体块），按 Manifest 条目三维尺寸（支持 `m`/`cm`/`mm` 换算）、枢轴约定（`bottom_center`/`bottom_left_back`/`center`/`origin`/`custom` + 偏移）与材质槽自动构建网格与 UV、在独立临时目录本地 EEVEE 渲染预览图、导出 GLB/FBX、实测包围盒尺寸与枢轴误差，经 `taskId` 与全产物 SHA-256 核验后逐文件原子替换入库（带尽力回滚与回滚失败待恢复日志）并回写 Manifest 条目 `assetId`/`fileRefs`/`status`（推进至 `review`，保留已确认条目保护）。
  - 覆盖已有 `.blend`/导出/预览 PNG 前强制生成防碰撞 `CreateNew` 备份副本（`modeling/backups/<name>_<timestamp>_<taskId8>_<rand8><ext>`）并双重校验 SHA-256 一致；项目库无损升级至 **Schema v13** 新增 `blender_modeling_task` 与无级联删除、按画布隔离的追加式 `blender_modeling_audit`；所有路径经 `StoragePaths.ValidateProjectRelativeFileRef` 统一拦截路径穿越、NTFS ADS、设备名、符号链接及 `.apeiform/*`、`outputs/*` 受保护目录；MCP 桥接仅允许回环地址（`127.0.0.1` / `localhost`）。
- **扩充 Apeiform 本机 stdio MCP 工具至 19 项与 L1/L2/L3 分级门控**（[McpToolCatalog.cs](src/Apeiform.Backend/Mcp/McpToolCatalog.cs)、[McpToolExecutor.cs](src/Apeiform.Backend/Mcp/McpToolExecutor.cs)、[CodexAdapter.cs](src/Apeiform.Backend/Agents/CodexAdapter.cs)、[Program.cs](src/Apeiform.Mcp/Program.cs)、[BackendHost.cs](src/Apeiform.Backend/BackendHost.cs)、[ServiceState.cs](src/Apeiform.Backend/ServiceState.cs)、[BackendClient.cs](src/Apeiform.Backend/BackendClient.cs)）：
  - 在 v0.6.7 14 工具基础上新增 5 个 `apeiform_blender_*` 工具（均启用 `additionalProperties: false` 严格校验、四元组授权绑定与 `stageNodeId` 归属校验）：`apeiform_blender_status`（L0）、`apeiform_blender_inspect_blend`（L0）、`apeiform_blender_list_tasks`（L0，按画布隔离审计）、`apeiform_blender_model_item`（新建 L1 / 覆盖已有 `.blend`/导出/预览 PNG 或修改已确认 Manifest 条目升 L2 强制权限卡，且提交前重验审批快照防状态漂移）、`apeiform_blender_execute_python`（L3 **等同本机当前桌面用户完整权限的不受限任意 Python 执行，无 OS 沙箱隔离**：Plan 禁止，Ask 与 Auto-Safe 均强制弹权限卡完整展示未截断代码、权限边界与仅作提示的 6 类静态风险命中，改前自动备份 `.blend`）。
- **画布建模节点联动与设置页 Blender 配置（主界面 0 新增配置入口）**（[MainWindow.Bridge.cs](src/Apeiform.Desktop/MainWindow.Bridge.cs)、[index.html](src/Apeiform.Desktop/Web/index.html)、[node-editor.mjs](src/Apeiform.Desktop/Web/node-editor.mjs)、[agent-pane.mjs](src/Apeiform.Desktop/Web/agent-pane.mjs)、[settings-pane.mjs](src/Apeiform.Desktop/Web/settings-pane.mjs)、[app.mjs](src/Apeiform.Desktop/Web/app.mjs)、[style.css](src/Apeiform.Desktop/Web/style.css)、[locale.mjs](src/Apeiform.Desktop/Web/locale.mjs)）：
  - 画布「资产生产（`asset_production`）」阶段节点内置紧凑 Blender 定制建模面板，可直接选择关联 Manifest 条目、参数化模板与 GLB/FBX 格式发起建模，并展示任务状态、实测尺寸/枢轴校验徽标、本地渲染截图预览与导出文件路径；覆盖已有文件二次确认。
  - 「设置 → 本地 Agent 渠道」新增 Blender 5.2 与官方 MCP 小节（路径自动检测/浏览、仅本机回环主机/端口、执行模式、官方 `blender-mcp` 白名单安装更新与手动扩展说明），「关于与更新」组件表同步纳入 `blender-mcp` 并如实显示核验版本。样式全量走 `21_UI_DESIGN_SYSTEM.md` 令牌（`:root` 外 0 硬编码色值、0 `innerHTML`）。
- **各渠道支持程度诚实标注**：
  - **`ChatGPT / Codex`**（`codex app-server`）：已端到端验证通过本机 stdio MCP 驱动 Blender 5.2 定制建模闭环。
  - **`T3 Code`** / **`Antigravity`**（经 T3 Code）：协议预留，当前未接入 Apeiform MCP 自动注入（仍可经桌面 UI 生产节点手动触发 Blender 建模）。
  - **`DSH (DeepSeek Harness)`**：私有 headless 沙箱，不接入 Apeiform MCP。
  - **`OpenCode`**（ACP 协议预留，本机未登录未实测）、**`Claude Code`**（未订阅/未接入）。
- **验证与实测冒烟**：
  - `dotnet build src/Apeiform.Desktop/Apeiform.Desktop.csproj` **0 警告 0 错误**；`:root` 外 0 硬编码色值；0 `innerHTML`；全量 `.mjs` 语法通过；用户 Blender 5.2 配置目录前后对比 0 改动。
  - 零额度合成验证套件（`B01`–`B15` 回归 + `R01`–`R15` 审查反例，共 **30/30** 全部通过）：覆盖既有全部 15 项及 15 组审查反例（`R01`–`R09` 一轮审查全覆盖、`R10` `execute_python` 审批漂移与实时桥接无一致性保证、`R11` 回滚失败 `rollback_failed`/`blender_rollback_in_doubt` 与恢复、`R12` 终态写库故障 `terminal_persist_failed` 与对账、`R13` 篡改恢复日志含绝对路径/越界目标/非备份源/跨项目/损坏备份隔离拦截、`R14` 4 路并行恢复串行幂等去重与恢复期间新文件冲突不覆盖、`R15` 旧恢复日志对已 `succeeded` 任务条件跳过不覆盖终态与幂等审计）。
  - **真实建模冒烟**（Codex `gpt-6-luna`，临时项目隔离并已清理，总计消耗 **2 / 2** 回合，未超预算；审查修复阶段 0 新增真实模型回合）：
    - 第 1/2 回合暴露 `BlenderModelingService` 与 `AgentSessionManager` 并发打开同一项目库的 `project_busy` 锁竞争，据此将 `BlenderModelingService` 统一接入 `AgentSessionManager.WithProjectDirectAsync` 共享项目锁；
    - 第 2/2 回合端到端 **PASS**（耗时约 52s）：Agent 经 Apeiform MCP 读取 Manifest 条目 `A01 拱门墙段`（2×0.4×3.5m，`bottom_left_back`）并调用 `apeiform_blender_model_item` + `apeiform_blender_inspect_blend`，真实落盘 `.blend`、`modeling/modules/A01/A01.glb` 与 EEVEE 预览 PNG，实测 `2.0×0.4×3.5m`、`pivotVerified=True`、`188 tris`，Manifest 自动回写 `review` 状态与资产/文件引用；随后对 Agent 生成的 `.blend` 执行覆盖校验确认生成备份副本，临时目录清理确认 `TEMP_CLEANED=True`。
  - 真实 Blender 渲染图与合成 UI 截图存本地 `Design_Docs/ui-0.6.8/`（不提交）。
- **本阶段遗留**：
  - 交互式 Blender 窗口内实时拼装同步（多实例排布/吸附/双向同步 `Assembly_Main`）与 Apeiform 拼装视口留待后续阶段；当前 `live_bridge` 桥接支持只读检视与 L3 权限卡任意 Python 执行（本机桌面用户完整权限、无 OS 沙箱，无法绑定/核验交互窗口内当前打开场景亦不提供审批前后场景一致性保证，客户端超时不撤销已启动代码），参数化模板建模默认走隔离无头 Blender 5.2 以保障零干扰用户配置与确定性输出。
  - 非 Codex 渠道（T3 Code / Antigravity / OpenCode）的 MCP 自动注入尚待各自协议面支持后补齐。

## v0.6.7

> 终审修复（Kimi 3.1 Pro 终审退回 2 阻断 + 4 重要项，**0 新增真实模型回合**，合成验证扩充至 `S01`–`S31` 并全部通过）：
> - **阻断 #1（画布节点跨画布 Manifest 引用）**：新增 `ProjectStore.ValidateGraphManifestOwnership`，`SaveAgentCanvasMutation` 前置校验与 `agent_journal` 提交事务内双重校验结果图中 **全部** `Manifest.ManifestId` / `Stage.ManifestId` / `Gate.ManifestId` 均归属绑定画布（跨画布或无归属一律 `mcp_canvas_mismatch`；本回合即将在绑定画布新建的清单允许）；MCP `create_nodes` / `update_node` 在权限卡之前前置核验 `manifest.manifestId` / `stage.manifestId` / `gate.manifestId`。
> - **阻断 #2（撤销检查后写入竞态）**：`UndoAgentCanvasTurn` 重构为两阶段——`PrepareUndoInTransaction` 在 `BEGIN IMMEDIATE` 事务内**重新读取并校验**快照 `undone`/`invalidated`、画布修订与内容、受影响清单摘要、更晚回合守卫，然后以条件更新 `SET undone=1 WHERE id=? AND undone=0 AND invalidated=0` 预占并断言影响行数 = 1，同时写入可恢复的 `canvas_intent`（journal）；随后推进画布文件并幂等应用 journal。并发撤销仅一方成功（另一方 `agent_undo_already_done`），并发 Manifest 写入在提交时被重算的摘要捕获；文件推进失败时仅当 intent 已被回滚才释放预占，崩溃由 `Recover()` 原子完成。
> - **重要 #3（全项目摘要误伤）**：撤销漂移摘要改为**仅受影响清单**的摘要（新增列 `after_manifest_digest_scope`，新快照 `affected`，旧快照保留 `project` 口径）；无关清单的改动不再阻塞非强制撤销，且作用域恢复不会触碰它们。
> - **重要 #4（全局 code UNIQUE 冲突）**：作用域恢复前检测快照条目编码是否已被**受影响集合之外**的清单占用，命中则抛出可审计的 `agent_undo_conflict`（指明占用清单与编码）而非裸 SQLite 约束异常；预占随之释放，0 部分应用，编码释放后可重试成功。
> - **重要 #5（UI 失效态）**：`agent-pane.mjs` 读取 `AgentTurnCanvasChangeRecord.Invalidated`，渲染「已失效」徽标与说明、禁用撤销按钮且不绑定点击；撤销成功后重新拉取 `agents.canvas.history` 同步更晚回合的失效态；`locale.mjs` 补齐中英文案，仍 0 `innerHTML`、0 硬编码色值。
> - **重要 #6（文档口径）**：`README.md` / `PROJECT.md` 同步为最终规则（会话+画布级累计删除预算且撤销不重置、Manifest 作用域恢复、快照失效态阻止链式回滚）；本日志首轮条目标注「已被二轮修复替代」保留迭代历史。
> - **终审三轮（撤销锁窗口 + 3 重要，0 新增真实回合）**：**阻断**——撤销预占后到 Manifest 恢复提交之间的窗口关闭：所有画布 / Manifest 写入入口（`WriteTransaction` / `WriteCanvas` / `SaveAgentCanvasMutation` / `SaveAgentManifestItemMutation`）在 `Recover()` 之前识别已预占撤销（`canvas_intent` 内 `kind=undo` journal）并拒绝 `agent_undo_in_progress`（可重试），不再替撤销隐式完成恢复后叠加写入；恢复提交前在同一事务再次校验预占状态与受影响清单摘要（journal 记录 `expectedAffectedDigest` 与摘要口径），不一致即拒绝覆盖；恢复期（`Recover()`）遇此冲突不再永久卡死项目，而是**放弃该撤销**：同一事务还原画布文件、释放预占、删除 intent、追加 `manifest_turn_undo_abandoned` 审计，项目保持可打开且并发写入保留。**重要**——快照读取器改为按列名绑定（`SqliteDatabase.Statement` 新增列名解析），不再依赖数字下标；预占释放失败不再 `catch {}` 吞错，改为 `save_in_doubt` 并附诊断码；编码冲突改为在预占**之前**独立事务预检并写入 `manifest_turn_undo_blocked` 审计（零预占、零部分应用、零 `ui_undo_turn`）；`CHANGELOG` 残留「回合累计」口径改为会话+画布。新增 `S32`（预占窗口内 agent/UI Manifest 写入被拒、`Recover()` 完成撤销、提交前摘要漂移触发放弃并留痕）、`S33`（按列名读取 + 真实 v10→v11 快照迁移后 `after_graph_json` 逐字节保持、`project` 口径标记、内容相同仅修订提升不误报并成功撤销）、`S34`（编码冲突独立审计、快照未预占），**34/34 通过**。
> - **终审四轮（1 重要 + 1 建议，0 新增真实回合）**：**重要**——纯 Manifest 回合在会话面板补齐撤销入口：`agent-pane.mjs` 卡片渲染与撤销按钮条件纳入 `manifestItemsChangedCount` / `createdManifestIds` / `affectedManifestIds`（覆盖「仅新建空清单、尚无条目」场景），实时合并路径同步携带两个清单 ID 数组，`locale.mjs` 新增 `agentChangeManifests` 中英文案；**建议**——两条预占释放条件 `UPDATE` 改为 `ExecuteChanges` 并断言影响行数 = 1，未命中时追加 `manifest_turn_undo_release_failed` 审计（交互路径在独立事务留痕，放弃路径在放弃事务内留痕）；`save_in_doubt` 文案改为建议备份项目并检查审计日志，不再承诺重新打开即可修复。新增 `S35`（对出厂卡片/按钮守卫表达式求值 7 组合成摘要：纯 Manifest 条目回合、纯新建空清单、仅受影响清单均有卡片+可点击撤销；节点回合不变；空回合无卡片；已撤销/已失效无可用撤销；存储层确认纯 Manifest 回合可端到端撤销）、`S36`（两处条件释放断言与失败审计、无裸 `catch {}`、文案非承诺式、正常撤销不产生失败审计），**36/36 通过**。
> - **合成验证新增**：`S28`（create_nodes / update_node 的 stage & gate 跨画布 / 无归属 `manifestId` 负例、自有画布引用正例、存储层直写拦截）、`S29`（同一回合两路并发撤销仅一方成功且仅一条 `ui_undo_turn` 审计；更晚回合写入同清单后旧回合撤销在提交时被拒）、`S30`（无关清单改动后非强制撤销成功且改动保留；编码被占用时明确 `agent_undo_conflict`、0 部分应用、释放后重试成功）、`S31`（UI 失效态静态断言），**31/31 通过**。

> 二轮修复（Kimi 3.1 Pro 复审反例闭环，**0 新增真实模型回合**，全部经零额度合成验证 `S01`–`S27` 复核）：
> - **反例 #1（Manifest 跨画布绑定）**：MCP `apeiform_manifest_list` / `apeiform_manifest_get` / `apeiform_manifest_write_item` / 模板实例化 `manifestId` 全部限制到令牌绑定的授权画布（新增 `ListManifestsForCanvas` / `GetManifestForCanvas` / `RequireManifestOwnedByCanvas`）；跨画布清单一律 `mcp_canvas_mismatch`，无 `canvas_id` 归属的既有清单 fail-closed（不默认全项目可见：读取视为 `manifest_missing`、写入/模板引用 `mcp_canvas_mismatch`），写入事务内再次核验归属；Agent 新建清单强制归属当前画布。UI 侧 `manifest.list` 仍为全项目视图。
> - **反例 #2（撤销完整性）**：(a) 撤销改为**仅恢复本回合受影响清单集合**（新增快照列 `affected_manifest_ids_json`），不再删除全项目清单与条目，其他会话 / 后续回合 / 用户对无关清单的改动完整保留，`manifest_turn_undo` 审计按受影响清单逐条追加；(b) 漂移判定在画布修订之外增加 Manifest 全项目摘要比对与"更晚未撤销且含 Manifest 改动的回合"非最新守卫（纯 Manifest 回合 `beforeRevision==afterRevision` 不再误判无漂移），非强制撤销一律拒绝 `agent_undo_conflict`，仅认证 UI `ForceIfModified` 可覆盖且覆盖时仍只做作用域恢复；画布漂移改为内容比对（后续撤销仅提升修订号、内容相同时不误报）；(c) 强制撤销更早回合后，同会话同画布的所有更晚快照标记 `invalidated=1`（新增列 `invalidated` / `invalidated_at` 与 `AgentTurnCanvasChangeRecord.Invalidated`），链式回滚即使 force 也拒绝 `agent_undo_invalidated`，重复撤销拒绝 `agent_undo_already_done`。
> - **反例 #5（累计删除预算跨回合绕过）**：删除预算由单 `turnId` 改为**授权会话 + 画布级持久基线**（新增表 `agent_canvas_delete_budget`，含 `deleted_count` 与 `baseline_node_count`），跨回合 / 跨 turnId 分批删除累计校验，撤销删除**不退还**额度，事务内（`agent_journal` 回放路径）再次校验并核销；核销规则：会话内累计上限 5 个节点且不得达到画布一半，撤销不重置，新开会话获得新额度；L2 删除权限卡标题明示本会话累计删除数与上限。
> - **重要 #4（v11 迁移索引）**：v10→v11 迁移在重命名旧表前显式 `DROP INDEX` 旧索引名，避免 SQLite 索引名随旧表保留导致 `CREATE INDEX IF NOT EXISTS` 空转、新表缺索引；迁移后断言 `sqlite_master` 中两个索引均绑定到新表。
> - **重要 #3（原子性文件回滚）**：`StoragePaths.TryDelete` 改为返回真实结果（I/O 失败返回 `false`），画布首存回滚失败时不再误判已恢复，保留 `canvas_intent` 供 `Recover()`；若文件已被更早尝试推进而旧字节不可得，保留 intent 并报 `save_in_doubt`。
> - **重要 #9（Ask 审批后漂移）**：`SaveAgentManifestItemMutation` 的 `mcp_approval_stale` 守卫扩展到 Ask 模式——凡权限决策基于"未确认条目"签发（Auto-Safe 自动 L1 或 Ask 对未确认条目的权限卡），目标在审批与提交之间变为已确认 / 被删除时 fail-closed（`mcp_approval_stale` / `revision_conflict` / `manifest_missing`）。
> - **合成验证**：新增 `S22`（跨画布 / 无归属清单的列表、详情、写入、模板引用负例，UI 全项目视图不受影响）、`S23`（作用域撤销保留用户对无关清单的并发改动与后续新建清单）、`S24`（双回合交错：旧回合在更新回合活动时被拒、最新优先撤销成功、重复撤销被拒、强制撤销旧回合后新快照失效且链式撤销被拒）、`S25`（跨回合 3+3 删除被拒、撤销后继续删除被拒、新会话获得新额度、L2 卡明示累计数）、`S26`（v10→v11 索引重建 `sqlite_master` 断言 + `TryDelete` 锁定文件返回 false）、`S27`（Ask 批准后目标变已确认 / 被删除均 fail-closed），**27/27 通过**。

> 审查修复（Kimi 3.1 Pro 只读审查 5 阻断 + 4 重要项全闭环，全部经零额度合成验证 `S01`–`S21` 复核）：
> - **阻断 #1（严格画布绑定）**：`McpToolExecutor.ResolveBoundCanvas` 彻底禁止调用方传入非绑定 `canvasId`（跨画布读写一律拒绝 `mcp_canvas_mismatch`）；未绑定画布的令牌由服务端选定主画布并锁定回 `McpSessionGrant`，不再信任调用方指定画布。
> - **阻断 #2（一键撤销含 Manifest 快照恢复）**：`agent_canvas_turn_snapshot` 新增 `before_manifests_json` 与 `after_manifest_digest`，`UndoAgentCanvasTurn` 在同一原子提交中精确恢复回合前画布图与 Manifest 状态（新建清单、新增条目、修改条目均完整还原，检测回合后手工改清单冲突），同时 `manifest_audit_log` 严格追加式不抹除任何历史并追加 `manifest_turn_undo` 审计记录。**【已被二轮修复替代】** 首版为全项目清单全量恢复，现改为仅恢复本回合受影响清单（作用域恢复）并使用受影响清单摘要做漂移判定，见下方"二轮修复"反例 #2 / #3。
> - **阻断 #3（单事务原子性）**：通过 `canvas_intent.agent_journal_json` 将画布更新、关联清单创建/恢复、回合快照与 `agent_canvas_op_log` 合并为同一 `database.Transaction` 提交；交互失败时回滚 SQLite 与磁盘画布 JSON（0 残留），硬崩溃后由 `Recover()` 原子重放完整日志；`SaveAgentManifestItemMutation` 同事务原子提交条目+审计+快照+操作日志。已通过真实 SQLite `BEFORE INSERT ON agent_canvas_op_log` 触发器故障注入验证 0 残留回滚。
> - **阻断 #4（去级联删除、追加式留痕）**：项目库无损升级至 **Schema v11**，重建 `agent_canvas_turn_snapshot` 与 `agent_canvas_op_log` 移除所有 `ON DELETE CASCADE` 外键（保留不可变 `session_id`/`turn_id`/`canvas_id`），删除会话或画布不再销毁审计日志与节点所有权证据，支持 v10→v11 无损迁移。
> - **阻断 #5（批量删除预算）**：累计追踪删除计数并校验累计上限 5 节点且不得达到/超过画布一半（前置检查 + 最终保存事务内双重校验），阻断多次小批删除清空画布。**【已被二轮修复替代】** 首版仅按单 `turnId` 累计，可跨回合绕过；现为授权会话+画布级持久预算（`agent_canvas_delete_budget`，撤销不重置），见下方"二轮修复"反例 #5。
> - **重要 #6（存储层统一路径校验）**：在 `StoragePaths.ValidateProjectRelativeFileRef` 统一禁止整个 `.apeiform/*` 与 `outputs/*` 受保护目录、NTFS ADS（`:`）、尾部点号/空格、Windows 保留设备名及符号链接/联结目录，`ProjectManifests.ValidateFileRefs` 全量复用。
> - **重要 #7（Ask 严格逐批确认）**：移除 Ask 模式 MCP 权限卡的 `allow_always` 与会话级 L1 跨批放行缓存，Ask 模式所有画布/清单写改动严格逐批弹窗确认（仅 `allow_once` / `reject_once`）。
> - **重要 #8（四元组授权绑定）**：`McpSessionGrant` / `McpGrantInfo` 补齐 `ChannelId`，正式强制校验 `(projectManifestPath, sessionId, channelId, canvasId)` 四元组，渠道不匹配直接拒绝 `mcp_channel_mismatch` 且切渠道自动吊销旧会话令牌。
> - **重要 #9（审批到执行间事务边界重校验）**：`HandleDeleteNodesAsync`、`HandleDisconnectEdgesAsync` 与 `SaveAgentManifestItemMutation` 在最终项目锁与提交事务内重新校验节点归属、受保护状态、累计删除预算与 Manifest 已确认状态，发生并发漂移时 fail-closed 拒绝（`mcp_approval_stale` / `revision_conflict`）。

- 新增 **Apeiform 本机 stdio MCP 服务器**（[Apeiform.Mcp.csproj](src/Apeiform.Mcp/Apeiform.Mcp.csproj)、[Program.cs](src/Apeiform.Mcp/Program.cs)、[McpToolCatalog.cs](src/Apeiform.Backend/Mcp/McpToolCatalog.cs)、[McpToolExecutor.cs](src/Apeiform.Backend/Mcp/McpToolExecutor.cs)、[Apeiform.Desktop.csproj](src/Apeiform.Desktop/Apeiform.Desktop.csproj)、[build-release.ps1](scripts/build-release.ps1)）：
  - 实现标准 MCP JSON-RPC 2.0 over **仅本机 stdio** 传输（`initialize`、`ping`、`tools/list` 含标准 `annotations`、`tools/call`、`resources/list`、`prompts/list`，`server/discover` 按标准返回 `-32601`），**0 开放网络端口**；启动时拒绝任何包含 `token`/`secret` 的命令行参数（退出码 2），仅从进程环境变量 `APEIFORM_MCP_TOKEN` 读取一次短期令牌并立即清除，绝不写入日志、命令行或磁盘明文。
  - 暴露 14 个 `apeiform_*` 工具覆盖画布与节点读取（总览/列表/详情/选中）、节点增删改（类型/参数/坐标）、连线增删、Manifest 读写（列表/详情/增改条目）、生产阶段与确认门状态只读查询、流程模板实例化（`modular_mini` / `modular_full`）与分画布任务队列查询；全部工具采用 `additionalProperties: false` 严格 Schema 校验，内建参数注入防护、存储层统一路径穿越/NTFS ADS/`.apeiform/*`/`outputs/*` 防护、会话+画布级累计删除预算防护（撤销不重置）以及写入内容敏感凭据脱敏。
- 新增 **正式 Agent 四元组授权与通道认证**（[Mcp.cs](src/Apeiform.Contracts/Mcp.cs)、[McpAuthManager.cs](src/Apeiform.Backend/Mcp/McpAuthManager.cs)、[PipeProtocol.cs](src/Apeiform.Backend/PipeProtocol.cs)、[BackendClient.cs](src/Apeiform.Backend/BackendClient.cs)、[BackendHost.cs](src/Apeiform.Backend/BackendHost.cs)、[ServiceState.cs](src/Apeiform.Backend/ServiceState.cs)）：
  - 沿用 `v0.6.5` 帧级 `HMAC-SHA256` 与 256 槽 RFC 6479 单调滑窗防重放机制，新增 `McpTokenId` / `McpSequence` / `McpProof` 帧头认证；每个短期令牌（默认 20 分钟、上限 60 分钟，纯内存保存，撤销/释放时 `ZeroMemory`）严格四元组绑定 `(projectManifestPath, sessionId, channelId, canvasId)`，跨项目、跨渠道、跨画布访问与重放帧一律拒绝，MCP 令牌禁止调用任何 UI 特权接口或 `manifest.gate.decide`。
  - 确认门（`G1–G8`）仅允许用户在桌面端手动审批，Agent 禁止通过 MCP 或画布更新冒充自批（`SaveAgentCanvasMutation` 原子核验门状态防篡改）；Agent 修改已确认 Manifest 条目时必须经 L2 权限卡批准并强制回退 `pendingApproval=true` / `review` 态。
- 新增 **画布操控权限分级、SQLite Schema v11 单事务留痕与完整一键撤销**（[ProjectCanvasHistory.cs](src/Apeiform.Storage/ProjectCanvasHistory.cs)、[ProjectStore.cs](src/Apeiform.Storage/ProjectStore.cs)、[StoragePaths.cs](src/Apeiform.Storage/StoragePaths.cs)、[ProjectManifests.cs](src/Apeiform.Storage/ProjectManifests.cs)、[AgentChannelRegistryStore.cs](src/Apeiform.Storage/AgentChannelRegistryStore.cs)）：
  - 项目库无损升级至 **Schema v11**（`canvas_intent` 新增 `agent_journal_json`，新增无级联删除的追加式 `agent_canvas_turn_snapshot`（含 `before_manifests_json`、`after_manifest_digest`、`cumulative_deleted_count`）与 `agent_canvas_op_log` `STRICT` 表），渠道注册表无损升级至 **Schema v5**（新增 `registry_setting` 持久化 `mcp_enabled` 总开关）。
  - 权限模式严格对齐既有 `Plan / Ask / Auto-Safe`（以服务端会话持久化模式为准）：
    - **Auto-Safe**：L1 画布内新增/修改节点、连线、填参数、实例化模板默认放行，单事务同步写入画布/清单/回合快照/操作审计，支持一键原子撤销本回合全部画布与 Manifest 改动（同时追加式保留原有审计历史）；L2 高风险动作（删除已有用户节点、删除清单/已批准确认门、覆盖已确认 Manifest 条目）及 Shell/文件系统写入仍弹权限卡并在执行事务内重校验防并发漂移。
    - **Plan**：仅放行 L0 只读工具，拒绝所有画布与 Manifest 写操作，零落盘。
    - **Ask**：全部画布与 Manifest 写操作严格逐批经权限卡由用户确认（仅提供 `allow_once` / `reject_once`，不提供跨批 `allow_always`，参数 SHA-256 哈希绑定，超时默认拒绝）。
- 新增 **对话框联动、画布实时高亮与设置页 MCP 管理**（[agent-pane.mjs](src/Apeiform.Desktop/Web/agent-pane.mjs)、[settings-pane.mjs](src/Apeiform.Desktop/Web/settings-pane.mjs)、[canvas-editor.mjs](src/Apeiform.Desktop/Web/canvas-editor.mjs)、[canvas-render.mjs](src/Apeiform.Desktop/Web/canvas-render.mjs)、[node-editor.mjs](src/Apeiform.Desktop/Web/node-editor.mjs)、[app.mjs](src/Apeiform.Desktop/Web/app.mjs)、[index.html](src/Apeiform.Desktop/Web/index.html)、[style.css](src/Apeiform.Desktop/Web/style.css)、[locale.mjs](src/Apeiform.Desktop/Web/locale.mjs)、[MainWindow.Bridge.cs](src/Apeiform.Desktop/MainWindow.Bridge.cs)）：
  - Agent 调用 MCP 操控画布时，会话面板实时渲染带 `MCP` 徽标、风险等级与增量摘要的工具卡，画布无损保持视口实时刷新并以视觉边框高亮新增/修改节点；回合结束生成可折叠改动摘要卡（新增/修改/删除节点与连线数、Manifest 变更数、可点击定位节点胶囊、一键「撤销本回合全部改动」按钮与已撤销态标记）。
  - 主界面与会话侧栏保持 0 新增配置入口；MCP 总开关、stdio/0 端口状态、6 渠道诚实支持矩阵与活跃令牌列表（单条撤销/全部撤销）收拢至「设置 → 本地 Agent 渠道」。样式严格遵循 `21_UI_DESIGN_SYSTEM.md` 设计令牌（`:root` 外 0 硬编码色值、0 `innerHTML`）。
- **渠道接线与各渠道 MCP 支持程度诚实标注**（[CodexAppServerClient.cs](src/Apeiform.Backend/Agents/CodexAppServerClient.cs)、[CodexAdapter.cs](src/Apeiform.Backend/Agents/CodexAdapter.cs)、[AgentSessionManager.cs](src/Apeiform.Backend/Agents/AgentSessionManager.cs)）：
  - 选定 **`ChatGPT / Codex`**（官方 `codex app-server --listen stdio://`）作为本阶段端到端真实验证渠道：零额度实测确认可通过 `-c mcp_servers.apeiform.*` 与 `env_vars` 仅在进程内存中向子进程注入本机 stdio MCP 服务器（不修改用户 `config.toml`，不落命令行/磁盘），且可为 `apeiform` 服务器单独配置 `default_tools_approval_mode="approve"` 使调用进入 Apeiform 后端权威门控，同时保持 shell/文件/第三方 MCP 严格受 `approvalPolicy="untrusted"` + 用户审批门控。
  - 其余渠道诚实标注：**T3 Code**（协议预留/未接入 MCP 自动注入，且无远端中断）、**Antigravity**（底层经 T3 Code 官方 provider 触达，能力与 T3 一致）、**DSH (DeepSeek Harness)**（私有 headless 沙箱，不接入 Apeiform MCP）、**OpenCode**（ACP 协议预留，本机未登录未实测）、**Claude Code**（未订阅/未接入）。
- **验证与实测冒烟**：
  - `dotnet build src/Apeiform.Desktop/Apeiform.Desktop.csproj` **0 警告 0 错误**；`:root` 外 0 硬编码色值；0 `innerHTML`；所有前端 `.mjs` 语法通过。
  - 可复跑合成验证套件（36 项 `S01`–`S36`，其中 `S22`–`S27` 为二轮修复新增、`S28`–`S31` 为终审修复新增、`S32`–`S34` 为终审三轮新增、`S35`–`S36` 为终审四轮新增）：stdio MCP 协议握手与工具列表、Schema/注入/路径穿越/批量删除拦截、令牌零落盘/零日志/防命令行传入、跨项目/跨渠道/跨画布访问与重放帧拒绝、未绑定画布服务端锁定、确认门绕过与改已确认条目强制待确认、Auto-Safe 自动放行与画布+Manifest 完整快照一键撤销（含追加式 `manifest_turn_undo` 审计保留）、SQLite 触发器故障注入单事务全回滚、无级联删除审计留存与 v10→v11 无损迁移、会话+画布级累计删除预算（撤销不重置）、存储层统一 `.apeiform/*`/`outputs/*`/NTFS ADS/设备名拦截、事务边界并发漂移重校验（`mcp_approval_stale` / `revision_conflict`）、Plan 零落画布、Ask 严格逐批弹卡（0 `allow_always`）、MCP 总开关/撤销令牌生效、选中节点同步，**36/36 全部通过**。
  - **真实冒烟**（模型 `gpt-6-luna`，临时项目隔离并已完全清理，总消耗 **2 / 2** 回合，未超预算）：
    - 第 1/2 回合暴露 Codex 0.180.0 在 `approvalPolicy="untrusted"` 下对未设 `default_tools_approval_mode` 的 MCP 工具触发审批拒绝（`OP_LOG_COUNT=0`），据此补齐标准 MCP `annotations`、`mcp_servers.apeiform.default_tools_approval_mode="approve"` 与 `apeiform` 非 URL elicitation 处理；
    - 第 2/2 回合端到端 **PASS**（耗时 30.6s）：Agent 按一句话指令自动实例化 `modular_mini` 模板并新建清单「欧式拱门小立面清单」、添加正向提示词节点「欧式石拱提示词」并连线至概念图阶段、写入条目 `A01 一层拱门墙段`（2×0.4×3.5m，`planned`），落盘 **6 节点 + 4 连线 + 1 清单（1 条目）+ 3 条操作审计**，确认门 `G4` 严格保持 `pending`；执行 `agents.canvas.undoTurn` 一键撤销后画布精确恢复至回合前空图（`nodes=0, edges=0, exactGraphMatch=True`），临时项目清理确认 `deleted=True`。
  - 合成数据 UI 截图保存于本地 `Design_Docs/ui-0.6.7/`（含 `SYNTHETIC` 标注，不提交）。

## v0.6.6

> 审查修复（Kimi 3.1 Pro 三轮只读审查退回项全闭环）：
> - 第一轮（3 阻断 + 6 重要 + 1 建议）：① T3/Antigravity 声明 `SupportsCancel=false` 禁止假停止；② T3 `waitingForInput` 落地独立 `waiting` 状态（绝不发 `Completed`），续发前阻断运行中/等待态；③ 移除 T3/Antigravity 硬编码伪实时清单，端口开放不等同登录，区分 `t3-thread-observed`（`Verified=true`）与未验证参考目录；④ DSH Plan 走真只读 `--permission-mode read-only --approval-policy never`，Ask 诚实标注私有沙箱策略（非 Apeiform 权限卡、无法隔离 `.apeiform/` 与 `outputs/`）；⑤ 废除组件执行前端可伪造 `confirmed` 布尔，改由 Desktop 原生 WinForms 确认弹窗核销 60s TTL + `PlanDigestSha256` 一次性票据；⑥ 统一前后端发送前 fail-closed 校验并移除 Antigravity 虚构回退账号；⑦ DSH 非零退出保留文本并落盘 `partial` 失败态；⑧ `t3 usage limits` 不读邮箱、持久化仅存不可变账号 ID，注册表清理历史 PII；⑨ 项目库无损升级至 Schema v9 新增 `agent_session_channel_anchor(session_id, channel_id)` 按渠道保存续接锚点；⑩ 组件状态与按钮诚实标注 `installed/missing` 与「安装 / 更新」。
> - 第二轮（B1–B3 阻断 + I1–I3 重要 + 文档一致性）：**B1** `T3CodeAdapter` 续发前校验 `t3 thread show` 返回可信可识别状态，超时/非零/无效 JSON/unknown 一律 `t3-state-unverified` fail-closed 阻断；**B2** 删除活跃 T3/Antigravity 会话默认拒绝（`agent-delete-active-remote-blocked`）且绝不伪造/落盘 `cancelled`；**B3** 零额度确认 `t3 v0.1.18` 无全局模型枚举子命令，建立 `verified`/`catalog_confirmed`/`catalog-unverified` 三态诚实区分；**I1** Codex 要求实时 `model/list` 非空方标 `ready`，发送端统一校验实际生效模型（含会话既有 `modelId`）；**I2** `agents.components.plan` 改为纯只读预览（0 票据签发），票据签发拆至 Desktop 原生确认后独占调用的内部 `agents.components.issueTicket` 接口；**I3** `UpdateSessionModeAsync` 切换渠道/模型前走统一门控，失败回滚前端选择器；统一文档 Schema v9 口径。
> - 第三轮（B2/B3 最终阻断闭环）：**B3 加固** 从 `AgentChannelSaveRequest` 与 `AgentChannelRegistryStore.Save` 彻底移除目录确认写入入口；新增服务端实时计算的 `agents.channels.catalog.plan/issueTicket/apply` 原生确认+单次 60s 票据流程（`issueTicket` 仅 Desktop 内部可调，不暴露给 WebView2），仅接受服务端计算的白名单 `(channelId, accountId, modelSlug)` 三元组并严格按三元组匹配（杜绝裸 slug 跨账号/跨渠道串用），注册表升级 **Schema v4** 自动作废旧版未绑定账号记录并诚实提示重新确认；**B2 加固** 彻底废除 `ForceDeleteLocalRecordOnly` 布尔字段，改为 Desktop 原生确认后经内部 `agents.sessions.delete.plan/issueTicket` 签发并核销绑定 `(ManifestPath, SessionId, ChannelId, ActiveTurnId, PlanDigestSha256)` 的 60s 单次删除票据，默认删除活跃远端会话仍阻断。

- 重构 **分类设置中心与极简主界面**（[index.html](src/Apeiform.Desktop/Web/index.html)、[settings-pane.mjs](src/Apeiform.Desktop/Web/settings-pane.mjs)、[app.mjs](src/Apeiform.Desktop/Web/app.mjs)、[style.css](src/Apeiform.Desktop/Web/style.css)、[locale.mjs](src/Apeiform.Desktop/Web/locale.mjs)）：
  - 将原扁平设置弹窗重构为左栏五分类设置中心：**通用**、**本地 Agent 渠道**、**生成渠道 / API**、**存储与路径**、**关于与更新**；原散落在会话面板顶部的渠道探测、状态矩阵、模型刷新等配置控件统一收拢至设置页，主画布与会话侧栏保持极简。
  - 全部新增样式严格遵循 `21_UI_DESIGN_SYSTEM.md` 设计令牌，`:root` 外 0 硬编码色值；纯 DOM 构建零 `innerHTML`，既有 Markdown/XSS 防护无回退。
- 新增 **统一 SQLite 渠道注册表（Schema v4）与项目库 Schema v9 无损迁移**（[Agents.cs](src/Apeiform.Contracts/Agents.cs)、[AgentChannelRegistryStore.cs](src/Apeiform.Storage/AgentChannelRegistryStore.cs)、[ProjectStore.cs](src/Apeiform.Storage/ProjectStore.cs)、[ProjectAgents.cs](src/Apeiform.Storage/ProjectAgents.cs)）：
  - 在应用数据目录新增 SQLite WAL 渠道注册表（`agent-registry.sqlite`，Schema v4），统一持久化渠道类型、显示名、启用开关、默认渠道/模型、账号选择、组件版本、严格按 `(channelId, accountId, modelSlug)` 三元组绑定的原生确认目录模型列表（`confirmed_models_json`，迁移时自动作废旧版未绑定条目）与零额度脱敏探测缓存；绝不存储或读取任何 Agent 凭证文件，亦不持久化邮箱或账号显示名。
  - 既有 `codex` 无损迁移为 `ChatGPT / Codex`（保留全部旧会话与 `external_session_id`），`opencode`（待 `opencode auth login`）与 `claude`（未订阅/未接入）保留在注册表中并诚实标注状态。
  - 项目数据库无损升级至 Schema v9：为 `agent_message` 新增可空 `channel_id`、`channel_name`、`model_id` 列支持每条历史消息永久保留渠道标注，并新增 `agent_session_channel_anchor(session_id, channel_id)` 表按渠道保存外部续接锚点，跨渠道来回切换无损恢复 resume。
- 新增 **四渠道五步向导接入与官方适配器**（[T3CodeAdapter.cs](src/Apeiform.Backend/Agents/T3CodeAdapter.cs)、[AntigravityAdapter.cs](src/Apeiform.Backend/Agents/AntigravityAdapter.cs)、[DshAdapter.cs](src/Apeiform.Backend/Agents/DshAdapter.cs)、[CodexAdapter.cs](src/Apeiform.Backend/Agents/CodexAdapter.cs)、[AgentCliDetector.cs](src/Apeiform.Backend/Agents/AgentCliDetector.cs)、[AgentSessionManager.cs](src/Apeiform.Backend/Agents/AgentSessionManager.cs)）：
  - **T3 Code**：通过官方 `t3.cmd` CLI 与本地桌面服务（端口 3773）接入，零额度读取版本、`t3 usage limits`、`t3 usage tokens` 与真实 Provider/模型列表；通过 stdin（`-`）向 `t3 thread start`/`send` 派发并轮询 `t3 thread show --json` 实现流式增量与结果回收；未运行时诚实提示并支持一键启动桌面版（交互会话直接启动、Session 0 通过一次性交互计划任务启动并删除任务，启动超时诚实降级为手动提示）。
  - **Antigravity**：在设置页独立渠道呈现，支持实时读取本机已登录账号与对应模型列表，底层严格经 T3 Code 官方 provider 触达（不碰独立私有 `language_server.exe` 协议、不读凭证文件）；T3 Code 未添加或未运行时诚实阻断并引导先配置 T3 Code。
  - **DSH (DeepSeek Harness)**：经官方 `dsh --profile headless --json -` 接入，零额度脱敏解析 `dsh --profile headless --dump-config` 发现 12 个模型（默认 `group/glm-5.3-flash`），非默认模型通过临时无 BOM UTF-8 `--patch` overlay 切换（带严格正则防 YAML 注入并在结束后清理）；支持 `--session-id` 续接与内部 `pwsh` 工具崩溃容错；全部子进程绑定 Windows JobObject。
  - **ChatGPT / Codex**：保留既有 `codex app-server` 实时模型列表、ChatGPT 登录态探测与 `Plan / Ask / Auto-Safe` 权限门控，无损迁移旧会话。
- 新增 **白名单化组件版本检测与确认弹窗更新流程**（[AgentComponentManager.cs](src/Apeiform.Backend/Agents/AgentComponentManager.cs)、[ServiceState.cs](src/Apeiform.Backend/ServiceState.cs)、[MainWindow.Bridge.cs](src/Apeiform.Desktop/MainWindow.Bridge.cs)、[BackendClient.cs](src/Apeiform.Backend/BackendClient.cs)）：
  - 新增 `agents.channels.*` 与 `agents.components.plan/execute` 接口，全量受后端 HMAC-SHA256 UI 通道认证保护。
  - 仅允许官方来源命令白名单（`t3 update --yes`、`npm install -g @openai/codex@latest`、`npm install -g opencode-ai@latest`、`winget install/upgrade Anthropic.ClaudeCode`），前端禁止传入任意命令；执行前强制弹出来源与命令摘要确认框，支持失败日志与重试及干跑演练模式（`dryRun: true`，不修改本机已装软件）。
- 新增 **对话框下方渠道/模型切换器**（[agent-pane.mjs](src/Apeiform.Desktop/Web/agent-pane.mjs)）：
  - 在会话面板输入框下方提供紧凑渠道、模型与权限模式选择器，仅列出设置页中已添加且启用的渠道；切换即时生效于新回合，历史消息展示逐条渠道/模型徽标；未启用任何渠道时展示引导条一键跳转「设置 → 本地 Agent 渠道」。
- **验证与有限实测冒烟**：
  - `dotnet build src/Apeiform.Desktop/Apeiform.Desktop.csproj` 0 警告 0 错误；`:root` 外 0 硬编码色值；0 `innerHTML`。
  - 零额度自动化回归测试（`T01`–`T11`：注册表 v3 迁移与 PII 清洗、Schema v9 按渠道续接锚点与 `waiting`/`partial` 状态、6 渠道实时零额度诚实探测、组件预览零签发与一次性票据防篡改/防重放、统一 fail-closed 门控与 Codex 空列表/旧 `session.modelId` 阻断、`T3` `unknown` 状态 `t3-state-unverified` 阻断、活跃 T3 删除拒伪造取消、B3 冷启动 `catalog-confirmed` 全流程、切渠道门控拒绝、Named Pipe HMAC 鉴权）全部通过。
  - 有限真实回合冒烟（共消耗 2 个极短回合，总预算 ≤3，临时项目与临时 T3 项目均已清理）：① `Antigravity`（经 T3 Code 本机已配置账号 / `gemini-helium`）回复 `APEIFORM_T3_OK`，流式与 `external_session_id` 及消息归属落盘通过；② `DSH`（默认 `group/glm-5.3-flash`）回复 `APEIFORM_DSH_OK`，JSONL 流式与 `session-*` 落盘通过。
  - 合成数据 UI 截图存本地 `Design_Docs/ui-0.6.6/`（不提交）。

## v0.6.5

> 审查修复（Kimi 3.1 Pro 两轮只读审查退回项全闭环）：① Desktop 启动后台经 stdin（非命令行/非明文文件）注入 32 字节随机密钥，IPC 帧级 `HMAC-SHA256` 绑定单调递增 `UiSequence` 与 256 槽滑窗防重放（永久拒绝过期淘汰旧序号，同密钥多 `BackendClient` 共享原子序号，只读重试生成新 `RequestId`/`UiSequence`）；② 严格区分「UI 当前项目」与「Agent 显式授权项目」，未认证连接禁止调用 `projects.open`/`projects.create`/`service.shutdown`、全部 `agents.*`（含审批与事件流）、`images.encodeRgba`/`models.convert`/媒体写接口等 UI 特权方法，且本阶段无显式 Agent 授权时 fail-closed 拒绝全部未认证 `manifest.*` 访问（正式授权将于 `v0.6.7` MCP 阶段接入）；即使存在显式绑定，无 UI 证明连接仍忽略载荷 `Source`、禁审批/禁删已确认/禁 `overwrite` 导入且写入强制 Agent 门控；③ 条目增 `revision` 与 `contentSha256`，更新/删除原子 `WHERE revision=?` 校验，审批绑定修订号与内容哈希防 TOCTOU（`approval_stale`）；④ 删除分离依赖影响已确认兄弟条目时拒绝 Agent 操作（`agent_detach_confirmed_forbidden`），UI 路径逐条写入 `item_detach_ref` 审计；⑤ 确认门限定 `G1–G8`、服务端核验画布节点与权威 `fromStatus`、经 `canvas_intent.audit_json` 原子提交并以完整请求摘要（`canvasId`/`gateNodeId`/`gateCode`/`decision`/`note`/`manifestId`，`manifest_audit_log.request_digest`）校验幂等冲突（`request_id_conflict`）；⑥ 审计表改为追加式无级联删除并存 `manifest_name_snapshot`（SQLite 升级至 Schema v7）；⑦ 材质槽 `linkedCode` 纳入存在性/环路校验、删除阻断/分离与改名重映射，`fileRefs` 复用 `StoragePaths` 尾随点/空格与 ReparsePoint 校验；⑧ `service.status` 握手公开 UI 认证能力，连接无密钥旧服务时明确失败而非静默降级。全部验证通过（后端/IPC 25 项 + 前端/静态 5 项）。

- 新增 **模块化建模资产清单（Manifest）数据模型与 SQLite Schema v7 持久化**（[Manifest.cs](src/Apeiform.Contracts/Manifest.cs)、[ProjectManifests.cs](src/Apeiform.Storage/ProjectManifests.cs)、[ProjectStore.cs](src/Apeiform.Storage/ProjectStore.cs)、[SqliteDatabase.cs](src/Apeiform.Storage/SqliteDatabase.cs)）：
  - **完整条目结构**：支持 A（主结构）/ B（次构件）/ M（道具与材质）类别自动编号（`A01`/`B01`/`M01`）与项目内全局唯一约束、名称与子类别、条目级 `revision` 与规范化 `contentSha256`、三维尺寸（长/宽/高 + `m`/`cm`/`mm` 单位）、枢轴约定与偏移、材质槽（`tileable`/`trim_sheet`/`unique`，`linkedCode` 纳入依赖图校验）、来源路线（本地库/在线/CC0/定制建模/图生 3D）与许可字段（许可类型/作者/来源链接/许可链接）、完整状态机（`planned`/`concept`/`orthographic`/`generating`/`modeling`/`review`/`approved`/`assembled`/`exported`）、条目依赖关系、Blender 拼装预留变换（位置/旋转/缩放）、关联项目资产、关联画布节点 ID 与经 `StoragePaths` 校验的相对路径文件引用。
  - **无损 Schema 迁移、追加式审计与脱敏 JSON 导入导出**：`ProjectStore` 自动将旧项目（Schema v1–v6）无损升级至 Schema v7，新增 `modular_manifest`、`manifest_item`、`manifest_audit_log`（追加式无级联删除，保留历史、`manifest_name_snapshot` 与幂等 `request_digest`）及 `canvas_intent.audit_json`，完整保留原有画布、资产、任务与 Agent 会话历史；导出 JSON 自动执行凭证/密钥正则脱敏，导入执行 `schemaVersion=1`、体积/深度/全字段及依赖与材质槽环路校验，支持 `reject` / `skip` / `overwrite`（仅 UI 通道允许）/ `rename`（自动重编号并重映射依赖与材质槽）四种冲突处理策略。
- 新增 **后端 `manifest.*` 跨项目隔离 IPC 与通道级 UI 鉴权门控**（[ManifestManager.cs](src/Apeiform.Backend/Manifests/ManifestManager.cs)、[PipeProtocol.cs](src/Apeiform.Backend/PipeProtocol.cs)、[ServiceState.cs](src/Apeiform.Backend/ServiceState.cs)、[BackendHost.cs](src/Apeiform.Backend/BackendHost.cs)、[BackendClient.cs](src/Apeiform.Backend/BackendClient.cs)、[Program.cs](src/Apeiform.Desktop/Program.cs)、[MainWindow.cs](src/Apeiform.Desktop/MainWindow.cs)、[MainWindow.Bridge.cs](src/Apeiform.Desktop/MainWindow.Bridge.cs)）：
  - 暴露 `manifest.list` / `get` / `create` / `update` / `delete` / `nextCode`、`manifest.item.get` / `create` / `update` / `delete` / `decide`、`manifest.exportJson` / `importJson`、`manifest.gate.decide` / `audit.list` 共 15 个接口（为后续 MCP Server 打底），沿用「项目清单路径 + 资源 ID」复合键校验并严格区分 UI 当前项目与 Agent 显式授权项目（本阶段无显式 Agent 授权机制，默认 fail-closed 拒绝未认证通道全部 `manifest.*` 与 UI 特权方法，正式授权于 `v0.6.7` MCP 接入）。
  - **不可伪造的通道级身份裁决**：Desktop 启动后台服务时通过 `--ui-auth-stdin` + 标准输入管道注入一次性 32 字节随机密钥（绝不落命令行、日志或磁盘文件），`BackendClient` 对每帧计算 `HMAC-SHA256(version|requestId|uiSequence|method|payloadSha256)` 并在服务端配合 256 槽单调滑窗 `UiReplayGuard` 恒定时间验签（只读重试生成新 `RequestId`/`UiSequence`）；无有效 UI 证明的连接一律按 `agent` 处理（完全忽略载荷 `Source="ui"` 声明）。
  - **强校验、乐观并发与原子确认门**：后端权威拦截编号冲突、依赖与材质槽 `linkedCode` 自/直接/间接环路及缺失目标、非正/NaN/无穷大尺寸或非正缩放、在线与 CC0 许可字段缺失或非 HTTP(S) 链接、文件引用尾随点/空格与 ReparsePoint 联结目录；条目更新/删除采用原子 `WHERE revision=?` 乐观并发检查，审批绑定 `expectedRevision` 与 `expectedContentSha256` 防 TOCTOU（`approval_stale`）；确认门限定 `G1–G8`、服务端读取画布节点权威 `fromStatus` 并通过 `canvas_intent.audit_json` 与画布保存统一事务原子提交、按完整请求摘要幂等去重；删除被依赖或被材质槽引用的条目默认阻止，Agent 不得借分离修改已确认兄弟，UI 分离逐条审计。
- 新增 **画布工作流节点、显式连线、一键模块化流程模板与 Agent 上下文联动**（[Canvas.cs](src/Apeiform.Contracts/Canvas.cs)、[ProjectCanvasGraph.cs](src/Apeiform.Storage/ProjectCanvasGraph.cs)、[canvas-model.mjs](src/Apeiform.Desktop/Web/canvas-model.mjs)、[canvas-render.mjs](src/Apeiform.Desktop/Web/canvas-render.mjs)、[canvas-editor.mjs](src/Apeiform.Desktop/Web/canvas-editor.mjs)、[node-editor.mjs](src/Apeiform.Desktop/Web/node-editor.mjs)、[workflow-template.mjs](src/Apeiform.Desktop/Web/workflow-template.mjs)、[manifest-pane.mjs](src/Apeiform.Desktop/Web/manifest-pane.mjs)、[agent-pane.mjs](src/Apeiform.Desktop/Web/agent-pane.mjs)、[app.mjs](src/Apeiform.Desktop/Web/app.mjs)、[index.html](src/Apeiform.Desktop/Web/index.html)、[style.css](src/Apeiform.Desktop/Web/style.css)、[locale.mjs](src/Apeiform.Desktop/Web/locale.mjs)）：
  - **极简主界面原则**：顶栏、画布工具栏、右侧浮钮组、底栏、会话面板与设置页均保持 0 新增按钮；仅在既有「添加节点」菜单并入 `manifest`/`stage`/`gate` 三类节点与 1 个一键流程模板入口；所有清单批量配置、全字段编辑、JSON 导入导出、受影响依赖二次删除确认与留痕均收纳于节点详情弹窗。
  - 画布新增 `manifest`（清单总览卡）、`stage`（七阶段生产节点）、`gate`（G1–G8 人工确认门，与上游阶段联动且原子提交留痕）及向后兼容的显式 `edges[]`（`workflow`/`gate` 语义连线）；一键模板可重复实例化且独立隔离互不污染；Agent 会话面板支持附带选中 Manifest 条目与工作流节点摘要（沿用截断、脱敏与大小上限）。全部样式严格复用 `21_UI_DESIGN_SYSTEM.md` 令牌，`:root` 外零硬编码色值，纯 DOM 构建零 `innerHTML`。
- **验证与截图（100% 合成数据，零真实模型回合）**：
  - `dotnet build src/Apeiform.Desktop/Apeiform.Desktop.csproj` 0 警告 0 错误。
  - 可重复验证脚本（需显式 `--run`）：后端/存储/IPC 25 项（`T01`–`T25`，含未认证 Agent 审批/事件流/媒体写拒绝、同密钥双客户端交替认证、无密钥旧服务握手拒绝、未授权 `manifest.*` fail-closed、单调滑窗旧序号重放拦截、Agent 分离删除已确认兄弟拦截与 UI 逐条审计、确认门完整请求摘要幂等冲突拦截、TOCTOU 过期审批拒绝、旧 Schema v3/v4/v5→v7 迁移与中途失败回滚、并发自动编号）及前端/静态审计 5 项（`F01`–`F05`）全部通过。
  - 合成数据 UI 截图保存于本地 `Design_Docs/ui-0.6.5/`（不提交）。
- **本阶段遗留与边界说明**：
  - 本阶段未接入 UE5、未接入 Blender 5.2 MCP（Manifest `transform` 字段已预留）、未重构设置页、未交付独立 `src/Apeiform.Mcp` stdio 服务与正式 Agent 项目授权（按路线留待 `v0.6.6` 设置中心、`v0.6.7` MCP 与 `v0.6.8` Blender MCP）。
  - 未进行真实模型回合冒烟与真实桌面安装器打包实测（本阶段验证为合成数据 + 进程内/Named Pipe + Headless Edge 渲染）。
  - 独立使用 `--service` 启动且不注入 `--ui-auth-stdin` 的后台进程不提供桌面 UI 认证能力，仅可用于后续显式授权的 Agent 通道；Desktop 连接此类既有进程会明确报错，需退出旧后台进程后由 Desktop 自动重启并注入内存密钥，不会静默降级为半可用 UI。手工验证：先以 `--service --data-dir <测试目录>` 独立启动，再打开同数据目录的 Desktop，应出现退出旧后台进程的明确提示。

## v0.6.4

> 审查修复（Neon 只读审查退回项 #1–#13）：权限模式改用 `approvalPolicy=untrusted` 全量审批并由 Gate 裁决；Auto-Safe 路径判定改为 fail-closed（完全限定 + ReparsePoint + 受保护目录排除）；模式/模型切换先独占回合锁再落库；回合失败/进程退出落盘为 `error` 而非 completed；会话级放行契约对齐 `allow_always` 且仅限工作区内写入；入站帧改 Channel 单消费者串行；`turn/completed` 早到竞态与取消串话修复；模型切换重开线程生效；审批/工具载荷统一脱敏；补发 Completed 事件。以上均以伪 app-server 协议层验证（30 项通过），未再消耗真实回合。

- 新增 **Codex 渠道端到端对话（官方 `codex app-server` JSON-RPC over stdio）**：
  - **协议绑定与子进程托管**：先以 `codex app-server generate-json-schema` / `generate-ts` 生成 0.180.0 协议定义并据此实现 [CodexAppServerClient.cs](src/Apeiform.Backend/Agents/CodexAppServerClient.cs)（`initialize` → `initialized`，`thread/start` / `thread/resume` / `turn/start` / `turn/interrupt` / `model/list` 请求，服务端通知与 `item/*/requestApproval` 服务端请求响应）；启动前以 `codex app-server --print-startup-config` 校验 `appServerVersion`。子进程沿用既有 JobObject 托管与硬超时（握手 15s、回合确认 30s、回合上限 10 分钟、中断 8s），退出时零残留；Apeiform 不读取、不缓存任何 CLI 凭证，登录态仅经官方 CLI/app-server 使用。
  - **会话续接与事件归一**：Codex `thread.id` 持久化到 `agent_session.external_session_id`，下次回合经 `thread/resume` 续接（失效时回退新建线程）；工作目录绑定项目路径。`item/agentMessage/delta` → `TextDelta`、`item/reasoning/summaryTextDelta|textDelta` → `ThinkingDelta`、`turn/plan/updated` → `Plan`、`item/started|completed`（`commandExecution` / `fileChange` / `mcpToolCall`）→ `ToolCallStart|Result`、`turn/completed` → `Completed`（`interrupted` → `cancelled`）、`error` → `Error`；入站帧按服务端顺序串行分发（审批请求除外，避免阻塞后续增量）。
  - **真实模型列表与不可用模型处理**：`model/list` 经协议零额度获取，面板直接展示真实列表（本机为 `gpt-6-luna` 默认 / `gpt-5.6-luna`），默认选中渠道默认模型；本机实测确认被当前登录账号拒绝的 `gpt-6.2-sol`（`model/list` 仍会列出）在创建会话、切换模型与打开运行时三处均以 `agent-model-unavailable` 前置拦截，错误文案中的可选列表实时取自 `model/list`，不让用户发消息后才撞墙。
  - **审批请求映射到权限卡**：`item/commandExecution/requestApproval` 与 `item/fileChange/requestApproval` 映射为面板权限卡（内部 GUID、规范化参数 JSON 的 SHA-256 绑定、`allow_once` / `allow_always`（仅工作区内文件写入提供）/ `reject_once` 选项，超时默认拒绝），决策回传为 `accept` / `acceptForSession` / `decline`；Shell 命令永不允许会话级放行。`item/tool/requestUserInput`、`mcpServer/elicitation/request` 等未支持的交互请求一律拒绝，不自动作答。
- 新增 **真正生效的 Plan / Ask / Auto-Safe 权限模式**（[CodexPermissionGate.cs](src/Apeiform.Backend/Agents/CodexPermissionGate.cs)）：三模式映射为 Codex `sandbox` + `approvalPolicy` + `approvalsReviewer=user`（绝不走 `auto_review`，绝不设 `never`）并由 PermissionGate 裁决：**Plan** = `read-only` 沙箱，命令与写入在弹卡前即被策略硬拒绝；**Ask** = `workspace-write` 沙箱，命令与所有写入逐次审批；**Auto-Safe** = `workspace-write` 沙箱，仅项目工作区内写入自动放行（记录审计事件），命令与工作区外写入仍逐次审批。模式持久化到会话（新增 `agents.sessions.mode` 接口与 `ProjectStore.UpdateAgentSessionSettings`），面板提供模式选择器并按渠道 `permissionModes` 诚实禁用不支持的选项（`opencode` 仅 Ask、`claude` 全部禁用并说明未实现）；切换模式在下一回合生效（沙箱策略绑定于线程启动）。
- 完善 **Claude stream-json 适配器接口预留**：按实测结论补齐 `claude --help` 零额度能力探测（`--output-format stream-json` / `--input-format`），面板继续诚实标注「未订阅 / 未接入」，禁止真实回合。
- **截图**：`Design_Docs/ui-0.6.4/`（Codex 可用态、权限模式选择器、消息流；其中消息流为合成桥接数据，文件名已标注）。
- **真实回合冒烟证据**：以最便宜可用模型 `gpt-6-luna` 在临时项目目录完成端到端回合：回复 `APEIFORM_OK`，事件序列 `TextDelta ×3`，耗时约 9.2s，`external_session_id` 与两条消息正确落盘；Plan 模式下的写文件请求被策略阻断（`permission_denied_by_policy`，探测文件未写入），命令项 `status=failed`。三模式审批路径仅以伪 app-server 做协议层验证（`approvalPolicy=untrusted` 对真实 Codex 沙箱内命令的拦截行为**未经真实回合验证**，审查要求禁发真实回合）（Plan 零弹卡硬拒绝、Ask 命令与写入均弹卡、Auto-Safe 工作区内写入自动放行而命令与工作区外写入弹卡、增量顺序 `ABCDEF`）。
- **本阶段遗留与风险**：`opencode` 仍待用户 `auth login`（保持现状）；`claude` 未订阅且无 ACP，仅探测；`codex app-server` 协议标注 experimental，Codex 升级后可能需要重新生成 Schema 对齐；冒烟过程中一次脚本误操作导致额外消耗 1 个 Plan 模式回合（未产生写入），详见任务汇报。

## v0.6.3

- 新增 **Agent 会话面板 UI（独立可展开/收起侧栏窗口）**：
  - **面板开关、让位布局与宽度记忆**：在顶栏与画布右侧工具条新增 Agent 会话入口按钮（支持 `Ctrl+Shift+A` 快捷键与运行脉冲点/待审批角标）；展开时主工作区自动让位（不遮挡画布工具栏、节点编辑与资产/任务面板），支持左边缘拖拽调节宽度（`340px–720px`）并持久化到 `Preferences`（[Preferences.cs](src/Apeiform.Desktop/Preferences.cs)）；全部样式严格使用 `v0.6.2` 设计系统令牌（含 `--agent-*` 语义令牌，零硬编码色值/阴影/圆角）。
  - **本机 Agent 渠道探测与诚实状态呈现**：对接 `agents.providers` 与 `agents.models`（[MainWindow.Bridge.cs](src/Apeiform.Desktop/MainWindow.Bridge.cs)、[agent-pane.mjs](src/Apeiform.Desktop/Web/agent-pane.mjs)），如实呈现本机 `opencode` / `codex` / `claude` 的零额度探测结果（未安装 / 未登录 / 待确认登录 / 可用 / 执行未实现）；对 `opencode` 未登录/未知态提供终端 `opencode auth login` 一键复制引导，对 `codex` / `claude` 明确标注「执行适配器未实现，下一阶段接入」并禁止发起回合；模型列表支持超时降级提示；权限模式如实呈现当前后台唯一支持的「每次询问 · 默认拒绝」（不伪造未生效的 `Plan` / `Auto-Safe` 选项）。
  - **项目级多会话管理（SQLite 恢复）**：支持新建、切换、内联重命名（新增最小后端接口 `agents.sessions.rename`：[Agents.cs](src/Apeiform.Contracts/Agents.cs)、[ProjectAgents.cs](src/Apeiform.Storage/ProjectAgents.cs)、[AgentSessionManager.cs](src/Apeiform.Backend/Agents/AgentSessionManager.cs)、[ServiceState.cs](src/Apeiform.Backend/ServiceState.cs)）与带二次确认弹窗的删除会话，历史消息持久化至项目 SQLite 并在重启后自动恢复。
  - **安全消息流、思考/计划/工具调用卡片与停止回合**：新增纯 DOM 零 `innerHTML` Markdown 渲染器（[markdown-safe.mjs](src/Apeiform.Desktop/Web/markdown-safe.mjs)），支持代码块（含一键复制）、标题、列表、引用、加粗/斜体/行内代码，所有原始 HTML 标签按纯文本转义并拦截 `javascript:`/`data:` 等非 HTTP(S) 链接；支持轮询 `agents.sessions.events` 流式输出、可折叠思考过程块、执行计划卡片（扩展 ACP `session/update` `plan` 事件解析：[AcpClient.cs](src/Apeiform.Backend/Agents/AcpClient.cs)）、可折叠工具调用卡片、错误/超时提示与一键重试，以及停止回合按钮（`agents.sessions.cancel`）。
  - **权限审批卡（防重放与超时默认拒绝）**：工具执行前在输入区上方置顶弹出权限请求卡，展示工具名、风险徽标、参数摘要、请求号与 `ArgumentsSha256` 摘要及倒计时；批准/拒绝通过 `agents.sessions.permission` 回传请求号与参数哈希，前端与后端双重防重复提交；超时（后端 `permission_timeout` 事件或本地倒计时到期）自动锁定为「已超时 · 默认拒绝」。
  - **画布选中节点上下文附带**：支持一键附带当前画布选中节点摘要（节点类型/标题/关键参数截断至安全上限，脱敏且不包含凭证），发送前可逐条移除，发送后在用户消息气泡中持久展示并注入本轮 Agent 提示词上下文。
- **本阶段遗留与未验证项（如实记录）**：
  - 本机 `opencode` 处于零凭证未登录状态，**尚未完成真实模型对话的端到端（E2E）回合验证**（已验证 UI 渲染、桥接编译、零额度探测、错误/超时降级、安全 Markdown XSS 防护及合成流/工具卡/权限卡渲染）。
  - `codex`（`codex app-server`）与 `claude`（`stream-json`）执行适配器、`Apeiform.Mcp` 工具桥、真正生效的 `Plan` / `Auto-Safe` 权限策略及 Blender 5.2 拼装工作流顺延至后续小阶段。
  - 连线悬停高亮与独立 `.ico` 图标为既有已知遗留，不在本阶段范围内。

## v0.6.2

- 完成 **UI 设计系统与全局视觉重构（深色唯一主题「静默精密的暗房工作台」）**：
  - **全量 CSS 设计令牌体系**：在 [style.css](src/Apeiform.Desktop/Web/style.css) 建立完整的语义 CSS 变量体系（覆盖背景四阶 `#0E0F12`/`#14161A`/`#1B1E24`/`#232730`、凹陷输入底 `#111317`、纯暗媒体舞台 `#090A0C`、半透明发丝线三阶边框、四级中性文字、精密钴蓝主强调色 `#3566DF`/`#5B8AF5`/`#7AA2FF`、正交低饱和 Success/Warning/Error/Info 状态色、节点类别色、连线色、中英文字族与等宽字体栈、4px 间距阶梯、5 级圆角、分级阴影、过渡动效、z-index 层级，以及为 `v0.6.3` Agent 会话面板预留的 `--agent-*` 语义令牌）；移除半成品浅色主题分支并对旧配置静默归一至深色。
  - **画布、节点与连线视觉重塑**：在 [canvas-render.mjs](src/Apeiform.Desktop/Web/canvas-render.mjs)、[node-editor.mjs](src/Apeiform.Desktop/Web/node-editor.mjs) 与 [index.html](src/Apeiform.Desktop/Web/index.html) 中废除跨层硬编码绿灰常量，统一从 CSS 令牌解析，消除低/高缩放切换跳色；升级双层缩放自适应点阵网格、节点顶部 2px 类别微色条、左右端口锚点、运行中呼吸脉冲与失败红框、正/负向文本角色胶囊、按输入类型分色的贝塞尔连线（含终点圆点、选中高亮降噪与运行中数据流虚线动画）。
  - **界面壳层、浮层面板与基础控件统一**：升级无边框顶栏、品牌标识（[icon.svg](src/Apeiform.Desktop/Web/icon.svg)）、标签页栏、毛玻璃浮岛画布工具栏、右侧资产/任务浮层抽屉、分段控制器、任务多态状态徽标（[tasks-pane.mjs](src/Apeiform.Desktop/Web/tasks-pane.mjs)）与自定义平滑进度条、渠道/设置对话框等宽参数输入框、四语义 Toast（提升至 `--z-toast` 避免被侧栏遮挡）、全局细暗色定制滚动条及完整基础控件五态（补齐此前缺失的 `.danger` 与 `.checkbox-field` 样式）。
  - **3D/图片/视频工具与桌面壳层色系同步**：收拢 [index.html](src/Apeiform.Desktop/Web/index.html)、[providers-pane.mjs](src/Apeiform.Desktop/Web/providers-pane.mjs)、[image-tools.mjs](src/Apeiform.Desktop/Web/image-tools.mjs) 与 [video-tools.mjs](src/Apeiform.Desktop/Web/video-tools.mjs) 中的静态内联样式与旧硬编码颜色；同步 [model-viewport.mjs](src/Apeiform.Desktop/Web/model-viewport.mjs) 3D 视口背景/网格/线框及 [MainWindow.cs](src/Apeiform.Desktop/MainWindow.cs)、[MainWindow.Chrome.cs](src/Apeiform.Desktop/MainWindow.Chrome.cs) 窗口与 WebView2 默认底色，消除启动绿闪。

## v0.6.1

- 新增 **Agent 渠道地基（纯后端与存储层，无前端 UI）**：
  - **Agent 契约与事件模型**：在 [Agents.cs](src/Apeiform.Contracts/Agents.cs) 新增渠道描述（`AgentProviderInfo`、含 `AuthState{LoggedIn,LoggedOut,Unknown}` 与官方登录命令提示）、会话与消息结构（`AgentSession`、`AgentMessage`、`AgentSessionHistory`）、流式事件（`TextDelta`、`ThinkingDelta`、`ToolCallStart/Update/Result`、`PermissionRequest`、`Status`、`Completed`、`Error`）及带参数摘要（`ArgumentsSha256`）的权限决策模型（`AgentPermissionDecision`）。
  - **本机 CLI 零额度探测器**：在 [AgentCliDetector.cs](src/Apeiform.Backend/Agents/AgentCliDetector.cs) 实现对 `opencode`、`codex`、`claude` 的 PATH 与常见安装路径（含 WindowsApps 与 WinGet 安全定位）探测，单项探测强制 ≤4s 超时，仅执行 `--version` 与 `codex login status` 等零额度只读命令，绝不读取任何凭证文件、绝不发送模型请求；无法确认的登录态统一上报 `Unknown`。
  - **ACP stdio JSON-RPC 2.0 客户端核心**：在 [AcpClient.cs](src/Apeiform.Backend/Agents/AcpClient.cs) 与 [AgentProcessLauncher.cs](src/Apeiform.Backend/Agents/AgentProcessLauncher.cs) 实现子进程工作目录绑定、`.cmd` 包装解包/转义与 JobObject 生命周期托管，完整支持 `initialize`（保留初始化能力协商结果并读取程序集版本）、`session/new`、`session/prompt`（默认 4 分钟硬超时，低于客户端 IPC 超时）、`session/cancel`、`session/close`（按 `SupportsClose` 能力协商触发）、`session/request_permission`（内部 GUID 隔离请求号、默认拒绝、校验会话归属与参数 SHA-256 防篡改）以及 `session/update` 通知归一；`initialize` / `session/new` 设硬超时（≤15s），超时立即终止子进程并返回「未登录/无响应」错误；进程异常退出时发出错误事件并清理资源。
  - **适配器与会话管理**：在 [OpenCodeAdapter.cs](src/Apeiform.Backend/Agents/OpenCodeAdapter.cs) 基于 ACP 核心实现 `opencode acp` 接入及带 5s 超时保护与严格模型 ID 格式校验的模型列表查询；[CodexAdapter.cs](src/Apeiform.Backend/Agents/CodexAdapter.cs) 与 [ClaudeCodeAdapter.cs](src/Apeiform.Backend/Agents/ClaudeCodeAdapter.cs) 提供探测器与未实现骨架预留（拒绝创建未实现适配器会话）；[AgentSessionManager.cs](src/Apeiform.Backend/Agents/AgentSessionManager.cs) 管理多会话生命周期、同会话并发拦截（`agent_turn_busy`）、项目锁互斥与 `project_busy` 重试写回、事件缓冲、回合取消与后台退出清理。
  - **SQLite Schema v4 最小会话存储**：在 [ProjectStore.cs](src/Apeiform.Storage/ProjectStore.cs) 与 [ProjectAgents.cs](src/Apeiform.Storage/ProjectAgents.cs) 完成 v3 → v4 无损迁移，新增 `agent_session` 与 `agent_message` 两张 `STRICT` 表，支持会话创建、列表、历史查询与级联删除，保留旧项目全部画布、资产与任务数据。
  - **后台命名管道接口**：在 [BackendHost.cs](src/Apeiform.Backend/BackendHost.cs)、[ServiceState.cs](src/Apeiform.Backend/ServiceState.cs) 与 [BackendClient.cs](src/Apeiform.Backend/BackendClient.cs) 保持 PipeProtocol v3 向后兼容，绕过任务调度串行锁暴露 `agents.providers`、`agents.models`、`agents.sessions.list/create/history/delete/send/cancel/events/permission` 方法；`agents.sessions.send` 默认 `WaitForCompletion = false`，推荐配合 `agents.sessions.events` 轮询获取流式事件与权限请求。
- **本阶段未交付项（留待后续小阶段）**：
  - 桌面端 UI 设计系统与全局视觉重构（计划 `v0.6.2`）及独立 Agent 会话浮层 UI 与渠道设置界面（顺延至 `v0.6.3`）。
  - Codex（`app-server`）与 Claude Code（`stream-json`）实际会话执行适配器（当前仅探测与接口预留）。
  - Apeiform 自有 MCP Server、画布上下文注入、工具调用审计表与模块化 Manifest / Blender 拼装工作流（顺延至后续小阶段）。
  - 既有 API Key 渠道凭证存储迁移（本阶段未改动既有明文存储逻辑）。

## v0.6.0

- 新增 **阶段 06 视频与音频系统（本地 LGPL v3 FFmpeg 工具链 + 全流程媒体编辑工作台）**：
  - **严格合规 FFmpeg LGPL v3 打包与硬件加速回退**：随应用分发 `BtbN/FFmpeg-Builds` 固定版本 LGPL v3 共享库（`ffmpeg.exe`、`ffprobe.exe`、7 个 DLL 与 `FFMPEG-LICENSE.txt`，剔除 `ffplay.exe` 与任何 GPL 模块），并在「设置」面板提供 FFmpeg 状态核验与可选可执行文件覆盖路径（[MediaCodec.cs](src/Apeiform.Backend/MediaCodec.cs)、[Preferences.cs](src/Apeiform.Desktop/Preferences.cs)、[build-release.ps1](scripts/build-release.ps1)）。
  - **静帧优先视频卡片、音频波形卡片与 HTTP `Range` / 代理流服务**：画布视频卡默认显示 `?poster=1` 缩略首帧且不创建解码器；支持「点击播放 / 悬停播放且离开释放」全局设置、音量/进度/前后帧步进及 `?proxy=1` 720p 本地代理流；[MainWindow.Previews.cs](src/Apeiform.Desktop/MainWindow.Previews.cs) 新增 2 MiB 分块 HTTP `206 Partial Content` / `416` 字节流按需读取并即时释放文件句柄；画布与检视窗绘制真实音频振幅波形（[node-editor.mjs](src/Apeiform.Desktop/Web/node-editor.mjs)）。
  - **统一视频生成器、首尾帧节点与多模型能力矩阵**：新增 `keyframe-pair` 结构节点（支持从资产栏或画布卡片拖拽图片绑定首帧/尾帧）；新增 [video-capabilities.mjs](src/Apeiform.Desktop/Web/video-capabilities.mjs) 适配 Seedance、Wanx、Kling、Runway/Sora、ComfyUI 与通用适配器动态显隐时长、分辨率、比例、帧率、音频开关、运动强度及延展/超分/插帧参数；`CustomJsonApi` 与「生成渠道」新增火山/阿里/可灵/通用视频预设及 `{{firstFrame?}}`/`{{lastFrame?}}`/`{{video?}}`/`{{audio?}}`/`{{mask?}}` 与视频 URL 标量下载支持。
  - **独立编辑/延展工作流、关键帧遮罩追踪与局部增强**：新增播放器抽帧（当前/首尾/指定时间与帧号/等距多帧）、关键帧画笔涂抹遮罩与基于 SAD 块匹配的本地位移传播追踪（`videos.trackMask`，可导出遮罩 PNG 与遮罩视频）、粗剪拼接工作台（`videos.roughCut`，支持入出点裁剪、重排、单条/全局静音与变速，不含复杂转场特效）、本地 FFmpeg 超分/插帧（`videos.enhanceLocal`）与独立非破坏视频编辑/延展节点（[video-tools.mjs](src/Apeiform.Desktop/Web/video-tools.mjs)）。
  - **音轨提取、非破坏格式转码、同步双视频对比与安全删档**：支持提取 WAV/MP3/FLAC/OGG/M4A 音轨及 MP4/MOV/MOV ProRes 422/WebM/MKV/GIF 非破坏转码；多选 2 个视频支持并排与分割滑块同步对比及 **B 视频时间偏移（`-10s..+10s`）**；节点右键新增「删除本地资产文件…」（`assets.inspectDelete` / `assets.delete`），强制校验进行中任务与画布/历史引用确认，优先移入系统回收站并绝不删除外部引用模式源文件（[ProjectAssets.cs](src/Apeiform.Storage/ProjectAssets.cs)）。
  - **并发控制与全量无付费验收**：后台通过 2 槽位 `_mediaGate` 并发隔离（不阻塞常规项目与任务指令）及 SQLite 锁自动重试，在零付费条件下通过 `P06-01..P06-12` 全部后端 `lavfi`、Named-Pipe IPC、Node 双语/能力矩阵与 Headless Edge UI 截图验收及 `测试安装060` 隔离打包实测（[ACCEPTANCE.md](.agent/test-reports/phase06/v0.6.0/ACCEPTANCE.md)）。

## v0.5.10

- 新增 **项目列表删除与点击左上角返回项目页**：
  - 在欢迎页「最近项目」列表每行右侧新增移除按钮（`×`），可一键从最近列表移除已添加项目，完全保留本地项目文件夹与数据（[RecentProjects.cs](src/Apeiform.Backend/RecentProjects.cs)、[app.mjs](src/Apeiform.Desktop/Web/app.mjs)）。
  - 将左上角 `Apeiform` 标识升级为可点击按钮（`#brand-home`），打开项目后点击可先自动保存并一键返回项目选择界面（[index.html](src/Apeiform.Desktop/Web/index.html)）。
- 新增 **生成节点内显示渠道实时余额并区分货币与积分**（[CustomJsonApi.cs](src/Apeiform.Backend/CustomJsonApi.cs)、[providers-pane.mjs](src/Apeiform.Desktop/Web/providers-pane.mjs)、[node-editor.mjs](src/Apeiform.Desktop/Web/node-editor.mjs)）：
  - 在图片生成、模型生成、多视图生成、视频生成节点内展示当前选中 API 渠道的余额与手动刷新按钮（`↻`，60 秒缓存并发去重）。
  - 自动区分 **积分余额**（如 Tripo3D / Meshy 与 `PTS`/`CRD` 积分单位，展示「积分余额 XXX 积分」，并修正预设币种为 `PTS`）与 **货币余额**（展示货币符号与标准币种代码，如 `¥120.50 CNY` / `$1.20 USD`）。
- 修复 **3D 四边面模型线框模式对角线问题并新增右上角网格统计**：
  - 在 [model-viewport.mjs](src/Apeiform.Desktop/Web/model-viewport.mjs) 中新增流式四边面拓扑识别 `analyzePrimitiveTopology`，重构 `ensureWireVao` 抑制共面凸四边面对角线渲染，使四边面模型（以及立方体等规整四边面几何体）在线框与材质+线框模式下均显示真实四边面边线；同时保护纯三角面模型与大面数雕刻模型不误合并且性能流畅。
  - 在 3D 预览节点右上角新增半透明悬浮统计框（`.model-viewport-stats`），实时展示 **四边面数 / 三角面数 / 顶点数**，并在 3D 检视与属性面板同步显示拆分后的四边面与三角面计数。

## v0.5.9

- 修复 **Tripo3D 智能 UV（`smart_uv`）报错 `The request body is malformed` 及外部导入/跨渠道模型后处理兼容性**（[ProviderHttp.cs](src/Apeiform.Backend/ProviderHttp.cs)、[CustomJsonApi.cs](src/Apeiform.Backend/CustomJsonApi.cs)）：
  - 在 `ProviderHttp` 新增 Tripo v3 安全域名白名单映射（`tripo3d.ai` → `https://openapi.tripo3d.ai/v3/`、`tripo3d.com` / `tripo3d.cn` → `https://openapi.tripo3d.com/v3/`），保持既有 v2 渠道配置零改动无缝兼容。
  - 将 **智能 UV（`smart_uv`）** 路由至 Tripo v3 `POST /v3/mesh/uv`（发送 `{"input": "<task_id 或 file_token>", "model": "default", "bake": <bool>}`），并将 **组件拆分（`segment`）** 路由至 `POST /v3/mesh/segment`（移除生模 `model_version` 参数）。
  - 当所选 3D 模型无同渠道 `RemoteTaskId`（本地导入或跨渠道模型）时，自动通过 `POST /v3/files` 上传换取 `file_token` 并走对应 v3 后处理接口（`models/texture`、`models/convert`、`animations/rig`、`animations/retarget`）；保留同渠道 v2 上游 `RemoteTaskId` 的原链路兼容。
  - `Submit` / `Poll` / `GetResults` 兼容 v3 任务 ID（`v3:` 前缀追踪并在下游链式调用自动剥离）、轮询 `/v3/tasks/{task_id}` 及 `output.model_url` 下载解析。

## v0.5.8

- 新增 **3D 检视与属性：骨骼动画播放与绑骨测试**（[model-viewport.mjs](src/Apeiform.Desktop/Web/model-viewport.mjs)、[model-tools.mjs](src/Apeiform.Desktop/Web/model-tools.mjs)）：
  - 支持解析 glTF 2.0 `skins`、`animations`（`STEP` / `LINEAR` / `CUBICSPLINE`）与 `JOINTS_0`/`WEIGHTS_0`，实现 WebGL2 GPU 蒙皮渲染与透视骨骼线框叠加（`显示骨骼`）。
  - 内置动作片段选择、播放/暂停、进度条拖动、倍速与循环开关；针对已绑骨资产提供内置测试姿态（挥手、行走、脊柱扭转）及单关节 X/Y/Z（`-90°..+90°`）实时旋转测试与一键重置姿态。
- 新增 **弹窗窗口可拖动与自由缩放**（[dialog-window.mjs](src/Apeiform.Desktop/Web/dialog-window.mjs)、[style.css](src/Apeiform.Desktop/Web/style.css)）：
  - 「查看大图」、「3D 检视与属性」及所有工作弹窗支持按住标题栏自由拖拽位置（双击标题栏复位），拖拽右下角手柄自由调整窗口大小，画布与 3D 视口随窗口尺寸自适应重绘。
- 优化 **三维生成器组件拆分参数与模型工具栏交互**：
  - 在 `组件拆分`（`segment`）任务下新增 **拆分粒度**（`simple` / `balanced` / `detailed`）与 **按连通分量拆分网格**（`splitByConnectivity`）参数面板并同步映射至 Tripo3D（`segmentation_granularity`、`split_by_connectivity`）及自定义 JSON 模板占位符（`{{segmentGranularity}}`、`{{splitByConnectivity}}`）。
  - 将模型节点的 9 项快捷操作（3D 检视与属性、格式转换、纹理、高模细分、重拓扑、骨骼绑定、动画生成、组件拆分、智能 UV）移至单选模型节点正上方的浮动图标工具栏，彻底精简右键菜单。
  - 修复右键 **「选中相关节点」** 与 **「选中树」** 遗漏被右键节点本身的问题，选中结果现包含目标节点自身。
- 优化 **资产浏览器筛选与自动识别导入**：
  - 移除「导入文件」对「导入类型」的绑定限制，选择文件默认支持全部受支持的媒体格式并在本地自动推断资产类型（图片/模型/视频/音频）；原类型下拉菜单调整为 **「显示类型」** 筛选器（默认为 **「全部」**，切换后按所选类型过滤列表）。

## v0.5.7

- 优化 **任务与历史菜单分离及实时进度/预计耗时**：
  - 任务栏（**任务**）仅显示当前正在排队、等待依赖或执行中的任务，展示进度条、百分比/阶段、已用时间与基于远端反馈和历史同类别平均耗时的预计剩余时间（ETA）；所有已结束任务（无论成功、失败、部分完成或取消）统一归入 **历史** 菜单。
- 新增 **3D 渠道预设与协议支持**：
  - 在 3D 生成渠道预设中新增 **「腾讯 HY（混元 3D）」**（内置腾讯云 AI3D `TC3-HMAC-SHA256` 请求签名、`SecretId:SecretKey` 鉴权提示与目录识别，支持混元 3D Pro 3.1/3.0 与极速版）和 **「Tripo3D 国内版」**（`https://api.tripo3d.com/v2/openapi/`，CNY，补全模型清单）。
- 完善 **三维生成器任务类型、模型能力矩阵与条件参数显示**：
  - 依据所选模型动态切换可用任务类型，新增 **组件拆分（`segment`）**、**动画生成（`animate`）** 与 **智能 UV（`smart_uv`）**，并在右键模型菜单同步补全相应入口。
  - 新增 **贴图尺寸**（`1024` / `2048` / `4096`）、**高清材质**（`hdTexture`），以及骨骼绑定（骨骼类型/规范）、动画预设、UV 自动烘焙、组件分阶段拆分/后处理等条件参数；参数仅在对应任务与模型支持时显示（例如骨骼绑定下隐藏生成贴图、拓扑类型与面数上限，纹理生成下隐藏拓扑类型与面数上限）。
- 修复 **非生成类 3D 任务报错 `Map all selected inputs to the request template.`**：
  - 在任务筛选、上游远端任务 ID（`RemoteTaskId`）自动传播与多任务协议准备阶段完善模型资产输入处理：Tripo3D 与 Tripo3D 国内版支持 `texture_model`、`convert_model`、`animate_rig`、`animate_retarget`、`mesh_segmentation`、`smart_uv`、`refine_model` 全流程（自动复用上游任务 ID 或上传模型换取 `file_token`），并同步补充 Meshy、腾讯 HY 及通用自定义 JSON API 3D 后处理映射兜底。

## v0.5.6

- 统一 **多视图节点与多视图生成节点布局**：
  - 将原先模式 1（5 视角）与模式 2（10 视角）合并为单一全部 10 视角展开网格；多视图图片默认展示全部 10 个视角槽位，未填充视角保持空白仅显示角标；多视图生成节点直接展示 10 个视角勾选框，按勾选结果生成并回填至目标多视图对应槽位（向下兼容读取旧版画布数据）。
- 改造 **图片节点悬浮编辑工具栏**：
  - 选中单张图片/遮罩节点时，在节点正上方居中弹出图标工具栏（预览、编辑、绘制遮罩、超清放大、扩图、去背景、格式转换），多选或未选中时隐藏；移除右键菜单中的图片编辑项，精简右键菜单。
- 新增 **右键菜单导航与文件定位功能**：
  - 新增 **「浏览本地文件」**（调用 Windows 资源管理器打开并选中对应资产文件）、**「选中相关节点」**（一键选中当前节点直接依赖的上级节点）与 **「选中树」**（沿依赖链递归选中生成本资产用到的所有上游节点）。

## v0.5.5

- 新增 **三维生成器任务拆分与多视图生成选项**：
  - 将模型生成任务拆分为 **「文生 3D」（`text_to_model`）** 与 **「图生 3D」（`image_to_model`）**；仅在「图生 3D」模式下显示 **「多视图生成」** 复选框（默认不勾选，不勾选为单视图生 3D，勾选为多视图生 3D）。
  - **不支持视角自动忽略与历史过滤**：当所选生成模型不支持部分视角时（如 Tripo3D 不支持顶视图、底视图与各类 45° 斜视角），在任务冻结与执行阶段直接忽略不支持视角，不上传也不写入任务输入记录，因此**生成历史与属性面板**中不会显示被忽略的视角，保留的视角均附带中文视角标签。
- 新增 **Tripo3D 图生 3D / 多视图生 3D 完整协议接入与模板兼容增强**：
  - 支持先通过 Tripo `POST upload`（`multipart/form-data`）上传参考图换取 `file_token`，再自动按单视图（`image_to_model` + `file`）或多视图（`multiview_to_model` + `[front, left, back, right]`）提交任务。
  - 当模板引用 `{{prompt}}` 但本次仅提供图片无文本输入时自动省略 `"prompt"` 字段（图文皆空仍拦截报错）。
- 优化 **JSON API HTTP 提交稳定性与错误诊断**（[ProviderHttp.cs](src/Apeiform.Backend/ProviderHttp.cs)、[CustomJsonApi.cs](src/Apeiform.Backend/CustomJsonApi.cs)）：
  - POST JSON 统一使用显式 `Content-Length`；非 2xx 响应提取并脱敏（`[redacted]`）上游真实错误码/描述附带展示；在提交阶段对未计费的偶发 HTTP `404`/`429` 自动退避重试最多 2 次。

## v0.5.4

- 修复 **API 渠道运行「多视图生成」与图生图报 `Map all selected inputs to the request template.`（`api-input-unmapped`）的问题**：
  - 后端 [CustomJsonApi.cs](src/Apeiform.Backend/CustomJsonApi.cs) 新增可选及数组形式的数据 URI/Base64 占位符（`{{image}}`、`{{images}}`、`{{assets}}`、`{{assetUri:N}}`、`{{asset:N?}}`、`{{assetUri:N?}}`），并在检测到已保存的图片类 API 模板未声明文件占位符时自动为参考图注入标准 `image` 字段（0 图省略、单图 Data URI、多图数组）。
  - 更新 [providers-pane.mjs](src/Apeiform.Desktop/Web/providers-pane.mjs) 内置图片 API Key 预设及默认图片模板以显式包含 `{{image}}`，并同步更新 [locale.mjs](src/Apeiform.Desktop/Web/locale.mjs) 模板提示与 [model-tools.mjs](src/Apeiform.Desktop/Web/model-tools.mjs) 多图兼容校验。

## v0.5.3

- 新增 **多视图节点（`多视图`）**：
  - 采用展开的正方形平面插槽布局，支持 **模式 1（正、顶、底、左、右 5 视角）** 与 **模式 2（模式 1 + 左侧 45°、右侧 45°、斜上 45°、斜下 45°、背 10 视角）** 切换并保留已有视角图像。
  - 支持从 **画布内图片节点**、**资产浏览器** 或 **本地外部文件** 直接拖放到指定视角插槽（悬停即刻高亮，支持写入空插槽或覆盖已有图片，外部文件保留引用/克隆选择），点击插槽右上角 `×` 可单独移除该视角图片。
  - 可直接作为参考输入连接至 3D 生成器或 ComfyUI 多图工作流（按规范视角顺序自动展开），并在「生成历史与属性」面板中将单个或多个视角提取导出为普通 `图片` 节点。
- 新增 **多视图生成节点（`多视图生成`）**：
  - 支持基于参考图片单选或批量勾选目标视角，通过 **API Key 渠道、本地 ComfyUI 工作流、登录订阅或本地模拟** 为不同角度并发/队列生成多视图，并自动按对应视角写入目标多视图节点插槽（支持 ComfyUI 跨槽位输入绑定与 `FrozenInput.Slot` 唯一约束）。

## v0.5.2

- 修复 **3D 视口交互、表单排版与菜单高亮**：
  - 修复 3D 结果与资产节点鼠标拖拽/滚轮缩放未触发画面实时重绘的问题（补全 `bindOrbitControls` 参数并引入 `requestAnimationFrame` 合帧、全局拖拽捕获与清帧重绘，限定画布背景 `<canvas>` 选择器）。
  - 修复「生成贴图」等 `.check-label` 复选框被表单网格规则覆写导致与文本垂直错位的问题。
  - 修复 Tab 添加节点面板边框高亮锁定在首项 `文本` 以及右键菜单悬停高亮不明显的问题，统一悬停与键盘方向键的选中高亮状态。
- 重构 **媒体类型节点命名、资产拖放与外部引用/克隆**：
  - 将「资产」面板按钮移至画布右下浮动工具区「任务」按钮左侧；取消资产面板复选框，改为拖放添加并为 3D 模型生成 WebGL2 缩略图。
  - 将画布所有资产与生成结果节点统一按具体媒体类型命名与预览（`图片`、`模型`、`视频`、`音频`、`遮罩`，去除 `结果节点`/`资产节点` 标签）。
  - 新增画布节点复制、剪切与粘贴（`Ctrl+C` / `Ctrl+X` / `Ctrl+V` 与右键菜单，兼容分组结构并支持将已生成产物复制为独立资产节点）。
  - 新增从系统直接拖入外部媒体文件到画布自动建点；项目外文件支持选择 **引用（直接指向外部路径不复制，支持旧版项目数据库向后兼容自动迁移）** 或 **克隆（复制到项目目录）**。
- 新增 **生成历史与属性溯源按钮**：
  - 在生成的画布节点右上角增加仅选中时显示的悬浮纯图标按钮，点击可展开查看文件属性、生成渠道/模型/参数及参考输入清单，支持勾选单一项或多项直接导出为独立画布复用节点。

## v0.5.1

- 优化 **3D 结果与资产节点视口清晰度与加载速度**：
  - `ModelCodec.BuildPreview` 对原生 `.glb` 始终采用本地二进制直传路径（不再通过 JSON Base64 编码中转），画布卡片直读二进制并结合 TypedArray 零拷贝解包与惰性线框索引/缓冲创建，大幅缩短首帧等待时间并展示加载提示；3D 检视器弹窗按需惰性读取并缓存 `models.inspect` 数据。
  - 引入 HiDPI 动态画布尺寸与 `ResizeObserver`（按实际显示尺寸与设备像素比至少 `1.5×` 超采样，卡片上限 `1536`、检视器上限 `2048`），配合 `EXT_texture_filter_anisotropic` 各向异性过滤、sRGB 转线性、ACES 色调映射与真实 PBR（ORM 金属度/粗糙度/AO + 屏幕空间切线法线贴图 + 自发光贴图）采样，显著提升模型预览锐度与材质还原度。
- 新增 **API Key 渠道「识别可用模型」功能（支持保存前与保存后）**：
  - 新增只读通道 `providers.discoverModels`（支持草稿与复用已保存密钥），增强 `CustomJsonApi.Diagnose` 兼容 `/models`、`v1/models`、`display_name`、`models/` 前缀清洗及无 `/models` 接口厂商（Tripo3D / Meshy 3D）余额/连通验证后的官方模型目录补全。
  - 在设置「模型列表」内提供 **识别可用模型** 按钮与可选/可搜索候选面板（筛选、全选、清空、复选框、已添加标识及一键加入列表），并在新建空模型列表渠道保存后自动触发一次识别。

## v0.5.0

- 完成**阶段 05 — 三维资产系统**：
  - **自研 C# 3D 解析与非破坏转换引擎**（`ModelCodec`，`models.inspect` / `models.preview` / `models.convert`）：支持 GLB 2.0、嵌入式 glTF 2.0、OBJ、STL（ASCII/二进制）与 USDZ/USDA（64 字节对齐未压缩 ZIP）读取与导出；提供 10 项模型能力审计矩阵与包围盒/材质/贴图统计；内置 `apeiform` / `blender` / `maya` / `3dsmax` / `unreal` / `unity` DCC 坐标系与单位预设，转换保留原资产不变；强制拦截未确认有损导出（`model-convert-lossy`）及 FBX/USDC/3MF/Draco 本地处理（`model-convert-unsupported`），并提供独立厂商手动付费转换节点流程（永不自动发起付费转换）。
  - **共享离屏 WebGL2 实时 3D 视口**：画布三维资产节点卡片支持指针悬停激活交互与离开冻结末帧（默认 Maya 键位，可在设置中切换 3ds Max / Blender，`F` 重置视角），3D 检视与属性弹窗支持 8 种显示模式（PBR、灰模、线框、线框+着面、法线、UV、通道贴图与顶点色）、HDRI 环境光旋转/亮度/背景模式切换及仅预览贴图附件（不修改原模型资产）。
  - **多视图生成与审核工作台**：支持 6 个正交预设与自定义视角，单按钮 AI 补齐缺失视角、单视角重跑、逐项通过/拒绝审核与批量重生成未通过项，并在目标 3D 渠道/工作流槽位映射不一致时显式拦截与二次确认后提交生成组。
  - **3D 生成参数与渠道实调兼容**：三维生成器节点支持操作类型、目标格式、拓扑类型、面数限制、贴图开关及官方单价估算展示；内置 Tripo3D（国际版实调验证）与 Meshy 3D API Key 预设，完善存储域名下载白名单、`user/balance` 余额诊断、`{{taskType|text_to_model}}` 默认覆盖与 `pbr_model,model,base_model` 多键回退解析。
- 修复 `run(...)` 执行期间 `canEdit()` 阻塞程序化添加画布节点、`submitAndWait` 完成后未刷新项目资产表及多视图目标通道切换时 `mv-3d-model` 与兼容校验时序错位等问题。

## v0.4.2

- 修复画布内 ComfyUI 工作流节点交互与可调参数校验：
  - 将工作流折叠分组标题 `<summary>`、下拉选项与卡片滚动条纳入画布节点内交互豁免，解决参数组无法首次点击展开与滚动条拖拽异常，并补充窄卡片自适应排版。
  - 将「输入槽位与当前匹配」拆分为就地刷新，避免跨节点多选/切换选中瞬间重建工作流表单导致 `<select>` 下拉框与折叠状态丢失。
  - `ComfyWorkflow` 参数校验结合 `object_info` 字段类型识别浮点字段，支持默认值无小数点的浮点参数（如 `KSampler.cfg`、`denoise`）在画布内输入小数覆盖值。
- 修复本机 ComfyUI 静默无头自启与调用报错问题：
  - 非离线模式下保留原安装目录的 `models/` 与 `custom_nodes/`，同时隔离 `input/`、`output/`、`user/`、`scratch/` 与前端根目录并传入 `--disable-auto-launch`，以纯后台无窗口 Python API 方式运行，避免拉起桌面版 UI（离线模式继续保持全沙箱隔离与禁用自定义节点）。
  - 仅从本机安装配置提取白名单显存/精度优化参数（如 `--fp8_e4m3fn-text-enc`）传递给无头服务，将启动超时提升至 120 秒并区分超时错误与捕获 stderr 尾部；在读取节点信息、测试连接与浏览远程工作流时按需自动静默启动本地实例，并放宽长耗时任务的轮询与 IPC 超时阈值。

## v0.4.1

- 重构本地 ComfyUI 工作流节点可用性与参数编辑体验：
  - 注册页每个字面输入提供「节点内编辑」「从画布绑定」「沿用默认值」三种来源；节点内编辑支持置顶常用参数、隐藏单字段或整组，并保留单字段恢复默认（`↺`）、画布撤销/重做与项目重开独立持久化（多个同模板画布实例互不影响且不改写注册模板）。
  - 节点连线与未知自定义类型在工作流内以只读方式保留原值与拓扑来源，并保持种子等 64 位大整数的字符串级精确输入与提交序列化；依赖节点缺失或当前实例缺少模型/枚举值时精确提示出问题的 `#节点ID.字段`。
- 升级正负提示词与参考图分类映射及提交前校验：
  - 自动按采样器 `positive`/`negative` 上游区分同名 `CLIPTextEncode` 角色（需用户确认）；新版绑定按 `positive` / `negative` / `image` / `mask` / `model` / `video` / `audio` 分别筛选编号，支持每槽位“必填 / 缺省沿用默认值”，并在画布生成器表面实时展示每个槽位解析到的具体画布节点。
  - 老注册工作流继续沿用旧索引语义兼容提交，可在注册页手动切换为新版分类编号；提交前拦截缺失必填、错类型与未映射输入，并把冻结输入、槽位解析、实例参数与实际执行图一起写入任务快照供回查。
- 完善工作流多终点并行采集与结果契约：
  - 注册页支持添加、移除、排序多个正式输出终点（如 `#20 主图`、`#21 放大图`）及显示名；一次提交仅发送一次 `/prompt`，按终点配置顺序采集各终点的多个正式输出（临时 `PreviewImage` 仅保留会话内预览）。
  - 面向工作流任务开放“只追加”动态占位展开并维持单任务 8 个正式结果硬上限与严格媒体类别校验：单终点缺失或下载/格式失败时保留已入库结果并标记部分成功与缺失终点；超 8 个结果时明确报错并拒收本批。

## v0.4.0

- 新增品牌应用图标与任务栏/托盘/标签页/安装向导图标（`apeiform.ico` / `icon.svg`），并在安装向导中提供可选“创建桌面快捷方式”（首次安装默认勾选，覆盖升级默认保留用户习惯不强制重设）。
- 修复点击画布空白区域后舞台外框出现绿色聚焦高亮的问题。
- 重构本地 ComfyUI 工作流导入与实例管理：
  - 新增本机 ComfyUI 安装路径自动扫描（`Comfy Desktop` / 标准目录），创建本地 ComfyUI 渠道时自动预填 Python 路径、入口脚本、包目录及按需启停等待时长，并完整保留用户手工修改能力。
  - 导入工作流默认识别全部节点与字段，并支持在设置内勾选忽略指定节点或指定字段；被忽略项不会显示在画布生成器卡片内，其余字段（含嵌套映射）均可在画布内直接编辑。
  - 支持连接本机/运行中 ComfyUI 拉取 `/object_info` 节点定义，在设置绑定区与画布生成器卡片内直接呈现真实下拉候选项（如 `UnetLoaderGGUF` 的 GGUF 模型列表）及数值约束（最小值/最大值/步长）。
- 完成**阶段 04 — 图片系统**：
  - 文本节点支持角色标记（普通 / 正向 / 负向提示词），并在 API Key 模板（`{{prompt}}` / `{{negativePrompt}}` / `negative_prompt`）与 ComfyUI 工作流绑定中独立传递。
  - 图片资产节点右键菜单与多选工具栏新增独立弹窗能力：**高清预览与双图对比**（并排 + 分屏滑块）、**遮罩浮层编辑器**（画笔、橡皮、矩形、多边形、套索、颜色容差分割，撤销/重做/反选/清空与复用）、**自然语言改图**（历史提示词、可选遮罩及全局“自动生成编辑辅助节点”开关 + 手动提取节点）、**图片超分**（传统局部插值、AI 超分、细节重建，2K/4K/2x/4x/自定义锁定宽高比）、**扩图**（上右下左边距扩展 + 遮罩联合提交）、**背景移除**（本地透明抠图或 AI 渠道）以及**本地格式转换**（PNG / JPEG / WebP / 真实未压缩 TIFF / 半浮点 scanline EXR，保留原文件并对 EXR 明确提示非多通道真实 HDR）。

## v0.3.3

- 创建文本节点后默认聚焦提示词输入框；节点重命名功能移入节点右键菜单，支持回车确认与 Esc 撤销。
- 支持所有非折叠画布节点自由独立调整宽高，内部文本框、参数控件、工作流表单与图片预览随节点尺寸自适应布局。
- 结果节点同时与生成该结果的全部输入节点和生成器节点连线。
- 图片生成器（JSON API）暴露比例、尺寸（含 1K/2K/4K 与自定义像素）、输出格式、画质、随机种子与水印参数，并完善后端参数映射与结果扩展名适配。
- 生成渠道 API Key 表单新增单一下拉预设（自定义默认兼容配置、阿里、千问、字节、OpenAI、Google AI Studio），预填常用请求/响应与高级选项默认值，并统一为 `Authorization` 请求头自动补全 `Bearer ` 前缀；细化 HTTP 404（`provider-not-found`）等错误映射与主流云存储 URL 下载支持。
- 资产浏览器改用缩略图网格展示当前资产，鼠标悬停或聚焦缩略图时弹出包含尺寸、大小、路径、状态和哈希的详情浮窗。

## v0.3.2

- API Key 表单把密钥输入框放在服务地址下方。使用 OpenAI 图片预设时，输入焦点直接移到密钥。
- 检查连接后可将发现的模型填入独立的「模型列表」。表单会提示再次保存，配置错误时保留待修改的密钥输入。

## v0.3.1

- 生成渠道按图片、模型和视频分别管理。每页先显示已添加渠道，再从列表下方选择登录订阅、API Key 或本地 ComfyUI。
- 本地 ComfyUI 工作流保存后会以独立名称出现在画布添加节点菜单。
- 窗口控制移入紧凑的应用菜单栏。项目下拉菜单包含保存，任务和生成使用画布右上角的图标，添加节点只有一个可见按钮。

## v0.3.0

- 选择节点类型后立即放入画布。名称、文本、资产关联和生成参数常驻节点，单击即可编辑。Tab 添加菜单在鼠标处打开，靠近画布边缘时自动调整位置。
- Windows 安装器改为分步向导，支持选择原安装目录覆盖升级。保留项目和设置，并在安装中断后恢复程序文件。
- 增加按媒体类别隔离的渠道账户、自定义 JSON API、OpenAI 图片配置预设和 ComfyUI 工作流。模型由用户手选。
- 本地 ComfyUI 支持工作流导入、输入映射、正式输出选择、按需启停、WebSocket 进度及原任务查询。
- 后台保存远端任务号和执行快照。已记录的任务号可用于续查。删除账户后历史、产物和费用保留，原渠道重跑停用。
- 费用统计按画布、账户、模型和币种显示已知金额及未知项。Comfy API v2 为实验入口，云端账户和计费验收待完成。

## v0.2.0

- 新增无限画布、节点编排、按选择顺序提交参考、分组和撤销重做。
- 新增独立模拟任务、按画布显示队列、优先级、暂停、取消和手动重跑。项目切换和托盘运行期间继续调度。
- 模拟结果以 PNG、GLB 或 WebM 写入项目共享资产库。结果占位保留原有位置；任务记录包含冻结的提交输入和工程化错误状态。
- 自动迁移 v0.1.0 项目索引，保留旧画布与资产引用。升级后的项目使用 v0.2.0 或兼容后续版本打开。

## v0.1.0

- 首次交付 Apeiform Windows x64 桌面基础。
- 支持创建和打开项目文件、最近项目、画布名称和画布关联资产，提供手动保存及可配置自动保存。
- 按项目建立分类共享资产库，重复文件按内容校验复用，打开项目时检查文件变化。
- 提供独立后台服务、托盘入口、SQLite 索引及画布修订恢复。
- 提供 Windows x64 安装包、便携包和 SHA-256 校验清单。
