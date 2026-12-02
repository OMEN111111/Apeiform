# Apeiform

Apeiform 是面向本地项目的 Windows 独立创作工作站。`v0.2.0` 增加了可平移和缩放的画布、节点编排、按画布查看的任务队列和本地模拟生成流程。

## 安装和使用

1. 在 [GitHub Releases](https://github.com/OMEN111111/Apeiform/releases) 获取 Windows x64 安装包或便携压缩包。下载同版的 `SHA256SUMS.txt` 核对 SHA-256。
2. 安装版运行 `Apeiform-v0.2.0-win-x64-setup.exe`，也支持 `--install-to` 指定新建或空目录。便携版解压到可写目录，保留 `portable.txt`。两种版本都从 `Apeiform.exe` 启动，设备需要 Microsoft Edge WebView2 Runtime。
3. 新建项目或打开现有 `project.apeiform`。从节点菜单添加文本、资产和模拟生成器，按住 Ctrl 增减选区，拖动空白处框选。框选顺序从上到下，同高从左到右。
4. 在模拟生成器中手动选择模型，再选择提示词或素材和生成器，点击「生成」。同类生成器各自创建任务，当前画布的队列显示进度、结果和零费用。后台在切换画布和托盘运行时继续处理。
5. 在项目中手动保存，或在设置中调整自动保存间隔。使用菜单或托盘的退出命令关闭后台。

项目文件、画布和资产写入所选项目目录。安装版偏好和最近项目存于 `%LOCALAPPDATA%\Apeiform`，便携版存于 `UserData`。安装目录内的 `Uninstall-Apeiform.cmd` 移除安装文件。卸载保留项目和应用数据。建议先从托盘退出应用再卸载。

首次用 v0.2.0 打开 v0.1.0 项目时，会升级项目索引并保留已有资产与画布。升级后的项目需使用 v0.2.0 或兼容后续版本打开。升级应用前请先退出旧版托盘后台。

## 运行环境

已验证 Windows 11 x64。应用包自带 .NET 桌面运行时和 SQLite。安装程序使用系统 .NET Framework 4.8，WebView2 控件使用 Microsoft Edge WebView2 Evergreen Runtime。缺失时可从 [Microsoft WebView2 下载页](https://developer.microsoft.com/microsoft-edge/webview2/)安装。

## 源码和发布

使用 .NET 10 SDK 和 PowerShell 7。在项目根目录运行 `dotnet build src/Apeiform.Desktop/Apeiform.Desktop.csproj`。运行 `pwsh -File scripts/build-release.ps1` 生成 Windows x64 安装和便携包，输出在 `artifacts/`。

[项目说明](PROJECT.md) · [更新日志](CHANGELOG.md) · [Apache-2.0](LICENSE) · [第三方许可](THIRD_PARTY_NOTICES.md)
