# Apeiform

Apeiform 是面向本地项目的 Windows 独立创作工作站，提供画布、节点编排、分画布任务队列、图片工具、三维资产检视转换、基于 LGPL FFmpeg 的音视频处理工作流、内嵌式本机 Agent 会话窗口，以及模块化建模资产清单（Manifest）与生产阶段工作流节点。`v0.6.5` 在 `v0.6.4` 之上引入 **Manifest 一等公民数据模型、生产阶段节点、人工确认门与一键流程模板**：SQLite 无损升级至 Schema v7 持久化 A/B/M 资产条目（含自动编号与项目内唯一校验、修订号乐观并发、尺寸/枢轴/材质槽引用环路/来源与许可/依赖/Blender 预留变换/关联画布节点与路径安全校验）及追加式审计留痕（删除清单仍保留历史）；UI 通道由桌面端通过 stdin 注入一次性 32 字节随机密钥并在每帧以「单调序号 + HMAC-SHA256」证明身份（滑窗防重放永久拒绝过期旧序号），服务端严格按通道赋予 actor 并区分「UI 当前项目」与「Agent 显式授权项目」（本阶段无显式 Agent 授权机制，未认证通道默认 fail-closed 拒绝 `projects.open` 与全部 `manifest.*` 访问，正式授权将于 `v0.6.7` MCP 阶段接入）；审批绑定修订号与内容哈希防 TOCTOU，确认门原子联动画布与留痕并校验完整幂等请求摘要；画布遵循极简主界面原则，仅在既有「添加节点」菜单并入新节点与一键流程模板入口。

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

## 本机 Agent 会话

点击顶栏「Agent 会话」或按 `Ctrl+Shift+A` 打开侧栏。在「本地 Agent 渠道」选择已安装并登录的本机 CLI：`Codex`（官方 `codex app-server`，需已 `codex login`）可端到端对话，模型列表经协议实时读取；`OpenCode`（原生 ACP，需 `opencode auth login`）；`Claude Code` 仅探测未接入。发送前请选择权限模式：**Plan** 只读（禁止命令与写入）、**Ask** 逐次审批（默认，命令与写入均弹卡）、**Auto-Safe** 仅自动放行经校验的项目工作区内写入（不含 .apeiform/、outputs/、符号链接与工作区外路径），命令与其他写入始终弹出审批卡，超时默认拒绝。三模式均向 Codex 下发 `approvalPolicy=untrusted`（全量审批），确保沙箱内命令也必须经 Apeiform 权限卡。模式与模型绑定到会话并持久化。Apeiform 不读取、不缓存任何 CLI 凭证。

## 运行环境

已验证 Windows 11 x64。应用包自带 .NET 桌面运行时和 SQLite。安装程序使用系统 .NET Framework 4.8，WebView2 控件使用 Microsoft Edge WebView2 Evergreen Runtime。缺失时可从 [Microsoft WebView2 下载页](https://developer.microsoft.com/microsoft-edge/webview2/)安装。

## 源码和发布

使用 .NET 10 SDK 和 PowerShell 7。在项目根目录运行 `dotnet build src/Apeiform.Desktop/Apeiform.Desktop.csproj`。运行 `pwsh -File scripts/build-release.ps1` 生成 Windows x64 安装和便携包，输出在 `artifacts/`。

[项目说明](PROJECT.md) · [更新日志](CHANGELOG.md) · [Apache-2.0](LICENSE) · [第三方许可](THIRD_PARTY_NOTICES.md)
