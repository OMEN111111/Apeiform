# Apeiform

`v0.6.9` 聚焦**模块化建模流程简化**：画布添加菜单收敛为文本、图片、图片生成器、多视图、多视图生成器、三维生成器、模型、视频、视频生成器、Agent、分组 11 个用户语言入口；新增 Agent 节点，直接读取连入或选中的图片/多视图/模型/文本源节点，以现有本地 Agent 会话渠道与 Apeiform MCP 执行 Blender 建模、模块组装、材质制作和自由任务，并把结果自动落为并连接现有图片/模型/视频/文本节点；Blender 建模不再绑定生产阶段节点，内部资产清单数据仅由 Agent 节点自动维护。旧项目的 `stage` / `gate` / `manifest` 节点保留原数据并以只读“旧版节点”展示，不迁移、不删除；MCP 目录移除 5 个旧阶段/确认门/清单/模板入口，仍保留 Blender 5.2 参数化建模、备份、审计、权限卡与撤销能力。设置中心五分类全部使用展开/折叠分组，生成渠道和 API、本地 Agent 渠道、Blender 组件都在设置面板内直接管理，不再进入二级页面或弹窗。

模块组装与材质制作提供真实后端/MCP 工具链：组装在隔离无头 Blender 中导入多个源模型并按位置/旋转/缩放拼装导出；材质复用现有图片渠道生成贴图或接收已有贴图，经 Principled BSDF 绑定、导出并入库，自动创建贴图节点组与模型节点。生成渠道支持真实启停（旧配置默认启用），设置列表内联完成编辑、启停、删除与两步确认。


## 安装和使用

1. 在 [GitHub Releases](https://github.com/OMEN111111/Apeiform/releases) 获取 Windows x64 安装包或便携压缩包。下载同版的 `SHA256SUMS.txt` 核对 SHA-256。
2. 安装版运行对应版本的安装程序，按向导选择文件夹并确认安装。升级时先从托盘完全退出 Apeiform，再选择原安装文件夹并点击「覆盖安装」。也可用 `--install-to <绝对路径>` 安装至新建、空白或已有 Apeiform 安装文件夹。便携版解压到可写目录并保留 `portable.txt`。两种版本都从 `Apeiform.exe` 启动，设备需要 Microsoft Edge WebView2 Runtime。应用包内置经过 SHA-256 校验的 LGPL v3 FFmpeg 动态库（`tools/ffmpeg/`，`FFMPEG-LICENSE.txt`），也可在「设置」中指定本机兼容 `ffmpeg.exe` 并切换画布视频点击/悬停播放方式。
3. 用「项目」菜单新建或打开现有 `project.apeiform`。点击画布工具栏的「+」，或将鼠标移到画布上按 Tab，选择节点类型。单击节点上常驻的名称、文本、资产或生成参数即可编辑。按住 Ctrl 增减选区，拖动空白处框选。框选先从上到下，同高从左到右。
4. 手动选择模型，再选择提示词或素材和生成器。画布右上角的闪电图标提交生成，旁边的列表图标打开任务面板。同类生成器各自创建任务。本地模拟的费用为零。
5. 在「项目」菜单内手动保存，或在设置中调整自动保存间隔。标题栏的关闭键收起窗口到托盘；「项目」菜单中的退出可关闭后台。

项目文件、画布和资产写入所选项目目录。安装版偏好和最近项目存于 `%LOCALAPPDATA%\Apeiform`，便携版存于 `UserData`。安装目录内的 `Uninstall-Apeiform.cmd` 移除安装文件。卸载保留项目和应用数据。建议先从托盘退出应用再卸载。

覆盖安装按 Apeiform 安装清单替换程序文件，保留项目、应用设置和目录内其他文件。覆盖过程中断时，再次对同一目录运行安装器会先恢复上次安装，再继续升级。

新版首次打开旧项目会升级项目索引并保留已有资产、画布和任务。升级后的项目需使用执行过升级的版本或兼容后续版本打开。升级应用前请先退出旧版托盘后台。

## 渠道与 ComfyUI

打开「设置 → 生成渠道」，先选图片、模型或视频。在已添加渠道列表下方点击「添加渠道」，再选择登录订阅、API Key 或本地 ComfyUI 工作流。API Key 用于配置服务地址、密钥和请求映射。登录订阅页提供官方入口，应用内订阅连接和生成仍待验证。配置的认证值以明文存入当前用户的本地应用目录，项目和任务历史使用账户标识。

配置 OpenAI 图片渠道时，选择「图片 → 添加渠道 → API Key → OpenAI 图片预设」，在服务地址下方粘贴 API Key 并保存。点击「检查连接」，添加发现的模型，再保存一次。回到画布，在图片生成器节点中选择该渠道和模型。服务商未提供模型列表时，可在「模型列表」手填其模型 ID。

本机 ComfyUI 可连接已运行的实例。也可指定现有 Python、`main.py` 和回环地址，由 Apeiform 管理该实例。导入 ComfyUI 导出的 API 格式工作流后设置输入映射，并在存在多个正式输出时手选入库终点。保存后，每个工作流会按名称出现在画布添加菜单中，添加时自动绑定对应渠道和工作流。

自定义 JSON API 支持请求模板、模型查询、异步任务和结果字段映射。渠道服务负责计费。统计只汇总服务明确报告或配置定价可计算的金额，未知项单独显示。OpenAI 图片预设和 Comfy API v2 尚待实际远端账户验收。

## 本机 Agent 会话、MCP 画布操控与设置中心

点击顶栏「设置」进入五分类设置中心，在「本地 Agent 渠道」通过五步向导（检测 → 组件 → 登录引导 → 验证 → 完成）管理本机渠道，并在同页控制「Apeiform 本机 MCP 服务器与项目授权」（总开关、仅本机 stdio / 0 网络端口状态、19 工具、各渠道 MCP 支持矩阵及活跃短期令牌撤销）与「Blender 5.2 与官方 MCP 建模接入」（路径自动检测/浏览、仅本机回环桥接配置、隔离无头/桥接执行模式、只读检测用户扩展且绝不静默改动配置、官方 `blender-mcp` 白名单安装/更新）：`ChatGPT / Codex`（官方 `codex app-server`，已端到端验证通过本机 stdio MCP 搭建画布工作流、驱动 Blender 5.2 按 Manifest 条目定制建模/渲染/导出/回写、三态权限门控与一键撤销）、`T3 Code`（官方 `t3` CLI / 桌面版 3773 端口，无远端中断，MCP 注入待后续接入）、`Antigravity`（底层经 T3 Code 官方 provider 触达，能力边界与 T3 一致）、`DSH (DeepSeek Harness)`（headless CLI 私有沙箱，不接入 Apeiform MCP），并保留 `OpenCode`（待 `opencode auth login`）与 `Claude Code`（未订阅/未接入）的诚实状态标注。点击顶栏「Agent 会话」或按 `Ctrl+Shift+A` 打开极简侧栏，Agent 通过 MCP 操控画布或驱动 Blender 建模时实时显示工具卡、改动摘要与预览缩略图；画布「资产生产」阶段节点可直接触发或查看 Blender 建模任务状态、尺寸/枢轴校验、渲染截图与导出文件路径；确认门审批仅允许用户在桌面端操作。Apeiform 绝不存储、不读取任何 Agent 凭证文件，组件安装/更新严格走官方白名单命令与桌面原生确认弹窗（一次性 60s 票据）。

## 运行环境

已验证 Windows 11 x64。应用包自带 .NET 桌面运行时和 SQLite。安装程序使用系统 .NET Framework 4.8，WebView2 控件使用 Microsoft Edge WebView2 Evergreen Runtime。缺失时可从 [Microsoft WebView2 下载页](https://developer.microsoft.com/microsoft-edge/webview2/)安装。

## 源码和发布

使用 .NET 10 SDK 和 PowerShell 7。在项目根目录运行 `dotnet build src/Apeiform.Desktop/Apeiform.Desktop.csproj`。运行 `pwsh -File scripts/build-release.ps1` 生成 Windows x64 安装和便携包，输出在 `artifacts/`。

[项目说明](PROJECT.md) · [更新日志](CHANGELOG.md) · [Apache-2.0](LICENSE) · [第三方许可](THIRD_PARTY_NOTICES.md)
