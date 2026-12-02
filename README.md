# Apeiform

Apeiform 是面向本地项目的 Windows 独立创作工作站，提供画布、节点编排、分画布任务队列和本地模拟生成。`v0.3.0` 新增渠道账户、自定义 JSON API 和本地 ComfyUI 接入。

## 安装和使用

1. 在 [GitHub Releases](https://github.com/OMEN111111/Apeiform/releases) 获取 Windows x64 安装包或便携压缩包。下载同版的 `SHA256SUMS.txt` 核对 SHA-256。
2. 安装版运行对应版本的安装程序，按向导选择文件夹并确认安装。升级时先从托盘完全退出 Apeiform，再选择原安装文件夹并点击「覆盖安装」。也可用 `--install-to <绝对路径>` 安装至新建、空白或已有 Apeiform 安装文件夹。便携版解压到可写目录并保留 `portable.txt`。两种版本都从 `Apeiform.exe` 启动，设备需要 Microsoft Edge WebView2 Runtime。
3. 新建项目或打开现有 `project.apeiform`。将鼠标移到画布并按 Tab，在该处选择节点类型；也可以用工具栏的「添加节点」。单击节点上常驻的名称、文本、项目资产或生成参数即可编辑。缩小浏览全图时显示节点摘要，放大即可操作字段。按住 Ctrl 增减选区，拖动空白处框选。框选先从上到下，同高从左到右。
4. 在模拟生成器中手动选择模型，再选择提示词或素材和生成器，点击「生成」。同类生成器各自创建任务，当前画布的队列显示进度、结果和零费用。后台在切换画布和托盘运行时继续处理。
5. 在项目中手动保存，或在设置中调整自动保存间隔。使用菜单或托盘的退出命令关闭后台。

项目文件、画布和资产写入所选项目目录。安装版偏好和最近项目存于 `%LOCALAPPDATA%\Apeiform`，便携版存于 `UserData`。安装目录内的 `Uninstall-Apeiform.cmd` 移除安装文件。卸载保留项目和应用数据。建议先从托盘退出应用再卸载。

覆盖安装按 Apeiform 安装清单替换程序文件，保留项目、应用设置和目录内其他文件。覆盖过程中断时，再次对同一目录运行安装器会先恢复上次安装，再继续升级。

新版首次打开旧项目会升级项目索引并保留已有资产、画布和任务。升级后的项目需使用执行过升级的版本或兼容后续版本打开。升级应用前请先退出旧版托盘后台。

## 渠道与 ComfyUI

从「项目」打开「渠道与账户」。在媒体类别下保存一个账户，填写实例地址，然后在生成器上手选账户和模型。配置的认证值以明文存入当前用户的本地应用目录，项目和任务历史使用账户标识。

本机 ComfyUI 可连接已运行的实例。也可在应用中指定现有 Python、`main.py` 和回环地址，由 Apeiform 启动和关闭它管理的实例。导入 ComfyUI 导出的 API 格式工作流后，选定输入映射。工作流有多个正式输出时，手选一个或多个入库终点，并设置相应的画布输出数量。临时预览用于查看进度。

自定义 JSON API 支持请求模板、模型查询、异步任务和结果字段映射。渠道服务负责计费。统计只汇总服务明确报告或配置定价可计算的金额，未知项单独显示。OpenAI 图片预设和 Comfy API v2 尚待实际远端账户验收。

## 运行环境

已验证 Windows 11 x64。应用包自带 .NET 桌面运行时和 SQLite。安装程序使用系统 .NET Framework 4.8，WebView2 控件使用 Microsoft Edge WebView2 Evergreen Runtime。缺失时可从 [Microsoft WebView2 下载页](https://developer.microsoft.com/microsoft-edge/webview2/)安装。

## 源码和发布

使用 .NET 10 SDK 和 PowerShell 7。在项目根目录运行 `dotnet build src/Apeiform.Desktop/Apeiform.Desktop.csproj`。运行 `pwsh -File scripts/build-release.ps1` 生成 Windows x64 安装和便携包，输出在 `artifacts/`。

[项目说明](PROJECT.md) · [更新日志](CHANGELOG.md) · [Apache-2.0](LICENSE) · [第三方许可](THIRD_PARTY_NOTICES.md)
