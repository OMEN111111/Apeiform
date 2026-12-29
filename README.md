# Apeiform

Apeiform 是面向本地项目的 Windows 独立创作工作站，提供画布、节点编排、分画布任务队列、图片工具、三维资产检视转换、基于 LGPL FFmpeg 的音视频处理工作流、内嵌式本机 Agent 会话窗口，以及模块化建模资产清单（Manifest）与生产阶段工作流节点。`v0.6.6` 在 `v0.6.5` 之上交付 **设置中心分类重构、统一 SQLite Agent 渠道注册表、四渠道向导接入与对话框底部切换器**：将设置重构为左栏五分类设置中心（通用、本地 Agent 渠道、生成渠道/API、存储与路径、关于与更新），主操作界面与会话面板保持极简（渠道增删启停更新统一收拢至设置页）；新增应用级 SQLite WAL 渠道注册表（`agent-registry.sqlite` Schema v4，无损迁移既有 Codex 为 `ChatGPT / Codex`，仅持久化不可变账号 ID 不落盘邮箱/显示名，支持经 Desktop 原生票据确认的账号绑定冷启动目录模型，保留 `OpenCode`/`Claude Code` 诚实状态标注，项目库无损升级 Schema v9 记录逐条消息的渠道/模型归属及按 `(session_id, channel_id)` 保存外部续接锚点）；新增五步渠道添加向导并接入 **T3 Code**（官方 `t3` CLI 与本地 3773 桌面服务、真实验证 `usage limits` 与已观测模型、无远端中断时诚实禁用停止并单独呈现等待交互状态）、**Antigravity**（独立渠道呈现与 SamediH/21 账号选择，底层严格经 T3 Code 官方 provider 触达，不碰私有协议、不读凭证文件）、**DSH (DeepSeek Harness)**（headless CLI 零额度发现 12 模型与 `--patch` overlay 切换、Plan 走真只读、Ask 诚实标注私有策略、非零退出标 partial/error 并容错内部 `pwsh` 异常）及 **ChatGPT / Codex**（官方 `codex app-server` + 三态权限门控）；新增白名单化官方组件版本检测与 Desktop 原生一次性确认票据安装/更新流程（支持干跑演练）；会话输入框下方新增紧凑渠道/模型/权限模式切换栏（严格 fail-closed 校验），仅列设置中已启用渠道，切换立即生效于新回合且历史保留渠道标注。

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

## 本机 Agent 会话与设置中心

点击顶栏「设置」进入五分类设置中心，在「本地 Agent 渠道」通过五步向导（检测 → 组件 → 登录引导 → 验证 → 完成）添加、启停、设默认或更新本机渠道：`T3 Code`（官方 `t3` CLI / 桌面版 3773 端口）、`Antigravity`（独立渠道呈现与 SamediH/21 账号选择，底层经 T3 Code 官方 provider 触达）、`DSH (DeepSeek Harness)`（headless CLI，零额度读取 12 模型并以 `--patch` overlay 切换）、`ChatGPT / Codex`（官方 `codex app-server`，支持 Plan / Ask / Auto-Safe 权限门控），并保留 `OpenCode`（待 `opencode auth login`）与 `Claude Code`（未订阅/未接入）的诚实状态标注。点击顶栏「Agent 会话」或按 `Ctrl+Shift+A` 打开极简侧栏，在输入框下方直接切换已启用渠道、模型与权限模式（即时生效于新回合，历史保留逐条渠道标注）；未启用任何渠道时提供一键跳转设置页入口。Apeiform 绝不存储、不读取任何 Agent 凭证文件，组件安装/更新严格走官方白名单命令与执行前确认弹窗。

## 运行环境

已验证 Windows 11 x64。应用包自带 .NET 桌面运行时和 SQLite。安装程序使用系统 .NET Framework 4.8，WebView2 控件使用 Microsoft Edge WebView2 Evergreen Runtime。缺失时可从 [Microsoft WebView2 下载页](https://developer.microsoft.com/microsoft-edge/webview2/)安装。

## 源码和发布

使用 .NET 10 SDK 和 PowerShell 7。在项目根目录运行 `dotnet build src/Apeiform.Desktop/Apeiform.Desktop.csproj`。运行 `pwsh -File scripts/build-release.ps1` 生成 Windows x64 安装和便携包，输出在 `artifacts/`。

[项目说明](PROJECT.md) · [更新日志](CHANGELOG.md) · [Apache-2.0](LICENSE) · [第三方许可](THIRD_PARTY_NOTICES.md)
