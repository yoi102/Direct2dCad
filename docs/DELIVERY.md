# 分发与 GitHub Release

当前版本 `0.2.2`（2026-12-06 发布），仅提供 Windows x64。WPF 版与 Avalonia 版各有独立的 MSI 安装器和便携 ZIP，两者使用不同的安装身份（UpgradeCode），可以同时安装：

- **WPF 版**：.NET 11 自包含发布，程序目录随包包含 .NET 与 Windows Desktop 运行时，不要求目标电脑预先安装 .NET Desktop Runtime。
- **Avalonia 版**：NativeAOT 发布，不引用 WPF，也不需要 .NET 运行时。

两个 MSI 都提供安装目录选择页，创建开始菜单与桌面快捷方式，程序、MSI 属性及快捷方式都使用项目图标。

两个 MSI 还会把各自的版本加入 `.d2cad` 文件的“打开方式”，双击图纸即可用它打开；默认程序由 Windows 和用户决定（第一次双击时选择），所以两个版本同时安装、卸载其中一个都不会弄坏另一个的关联。卸载不删除用户的设置、恢复副本和图纸。

## 下载

GitHub Release 页面：[Direct2dCad 0.2.2](https://github.com/yoi102/Direct2dCad/releases/tag/0.2.2)。

- [Direct2dCad-Wpf-0.2.2-win-x64.msi](https://github.com/yoi102/Direct2dCad/releases/download/0.2.2/Direct2dCad-Wpf-0.2.2-win-x64.msi) / [ZIP](https://github.com/yoi102/Direct2dCad/releases/download/0.2.2/Direct2dCad-Wpf-0.2.2-win-x64.zip) — WPF 版；ZIP 解压后运行 `Direct2dCad.exe`。
- [Direct2dCad-Avalonia-0.2.2-win-x64.msi](https://github.com/yoi102/Direct2dCad/releases/download/0.2.2/Direct2dCad-Avalonia-0.2.2-win-x64.msi) / [ZIP](https://github.com/yoi102/Direct2dCad/releases/download/0.2.2/Direct2dCad-Avalonia-0.2.2-win-x64.zip) — Avalonia 版；ZIP 解压后运行 `Direct2dCad.Avalonia.exe`，原生 DLL 与 EXE 保持同目录。
- [SHA256SUMS.txt](https://github.com/yoi102/Direct2dCad/releases/download/0.2.2/SHA256SUMS.txt) — 校验发布文件。

MSI 内部产品版本由发布版本推导（`scripts/delivery/ReleaseVersion.ps1`）：`0.minor.patch` 对应 `1.(minor-1).patch`，因此 `0.2.2` 的 ProductVersion 是 `1.1.2`，并高于此前所有 MSI，MajorUpgrade 会替换旧安装。`ARPVERSION`、程序文件版本和 GitHub 标签保留 `0.2.2`。

0.2.2 未签名。Windows 可能显示未知发布者；项目目前没有代码签名证书，发布内容不声称已签名。变更记录见 [CHANGELOG.md](../CHANGELOG.md)。

## 用户数据与日志

| 内容 | WPF 版 | Avalonia 版 |
| --- | --- | --- |
| 设置 | `%APPDATA%\Direct2dCad` | `%APPDATA%\Direct2dCad\Avalonia` |
| 运行日志 `app-yyyyMMdd.log` 与崩溃日志 `crash-*.log` | `%LOCALAPPDATA%\Direct2dCad\logs`（0.2.2 及以前的崩溃日志在 `%APPDATA%\Direct2dCad\logs`） | `%LOCALAPPDATA%\Direct2dCad\Avalonia\logs` |
| 恢复副本 | `%LOCALAPPDATA%\Direct2dCad\Recovery` | `%LOCALAPPDATA%\Direct2dCad\Recovery` |

设了 `DIRECT2DCAD_SETTINGS_DIRECTORY` 时，设置和日志都在该目录（日志在其下的 `logs`）；`DIRECT2DCAD_RECOVERY_DIRECTORY` 指定恢复副本的位置。运行日志记录每次启动与退出、提示给用户的失败操作（含完整异常）、设置文件修复、MCP 与 Direct2D 的问题；保留 14 天，每天最多 8 MB，其中最后八分之一只留给错误；一分钟内重复的同一条消息只写一次并计数，警告和普通消息每分钟最多 60 条。命令行参数不记录（其中可能有 MCP 令牌）。排查问题时请附上对应日期的运行日志和崩溃日志。

## 检查更新

两个版本每天最多一次（启动后在后台）或在"帮助 → 检查更新"时，向 `https://api.github.com/repos/yoi102/Direct2dCad/releases/latest` 发送一个 GET 请求。请求只带 `User-Agent: Direct2dCad/<版本>`、`Accept` 和 `X-GitHub-Api-Version` 三个请求头，不发送用户、图纸或机器信息，也不下载、不安装任何东西；发现新版本时只提供发布页链接（只接受本仓库 releases 下的地址）。上次检查的时间和结果保存在设置目录下的 `update-check.json`。网络走系统代理，超时 10 秒；启动时的失败只写运行日志，不提示。

关闭启动检查：设置 → 常规 → 取消"启动时检查更新"，或在 `set_application_settings` 中把 `general.is_startup_update_check_enabled` 设为 `false`。离线或受管部署可设环境变量 `DIRECT2DCAD_DISABLE_UPDATE_CHECK=1`，同时关闭启动检查和手动检查。自测（`--smoke-test*`、`--gpu-test-offscreen`）、OAT 脚本和 UI 测试都不联网。

## 版本与工具链

- 产品版本只在 `Directory.Build.props` 的 `Direct2dCadVersion` 定义；`ReleaseVersionConsistencyTests` 检查发布脚本、MSI 工程和工作流中的默认版本与它一致。
- SDK 由 `global.json` 固定为 `11.0.100`（`rollForward: latestPatch`），目标框架 `net11.0-windows`。
- 安装器使用 WiX Toolset 7.0.1（`installer/Direct2dCad.Msi`、`installer/Direct2dCad.Avalonia.Msi`，NuGet SDK，lock 文件锁定）。
- Avalonia 的 NativeAOT 发布另需 Windows SDK 与 Visual Studio Build Tools 的 MSVC 链接器；GitHub 托管的 `windows-latest` 已包含。

## 本机重建

PowerShell 从干净仓库根目录运行。每次使用新的输出目录，发布产物不会写进源码目录。

```powershell
# WPF：TestResults/github-release-<版本>/dist 下生成 Direct2dCad.msi、Direct2dCad.zip、SHA256SUMS.txt
./scripts/delivery/Build-GitHubRelease.ps1

# Avalonia：.artifacts 下生成 Direct2dCad-Avalonia-<版本>-win-x64.msi / .zip 与 SHA256SUMS-Avalonia-<版本>.txt
./Direct2dCad.Avalonia/publish-windows.ps1 -HeadlessValidation
```

`Build-GitHubRelease.ps1` 发布带 SourceLink 的 portable PDB，在打包前把全部 PDB 移出程序目录，另存为 `Direct2dCad-Wpf-<版本>-symbols.zip`；MSI 与 ZIP 不含 PDB，`Validate-GitHubRelease.ps1` 也会检查这一点。脚本随后核对自包含运行时、托管依赖版本、MSI 属性、快捷方式、安装目录对话框以及 MSI/ZIP 与发布目录逐文件的 SHA-256，并写出 `release-manifest.json` 与 `validation.json`。

## Release 工作流

`.github/workflows/release.yml` 在推送版本标签时运行（与现有标签一致的 `0.3.0` 形式，`v0.3.0` 也可），也可手动运行。标签版本必须等于 `Direct2dCadVersion`，否则先失败，需先更新版本号。工作流：

1. 运行发布脚本自检（`Test-ReleaseVersion.ps1`、`Test-ReleaseAssets.ps1`）。
2. 用 `Build-GitHubRelease.ps1` 构建 WPF 版，用 `publish-windows.ps1 -HeadlessValidation -SkipGpuValidation` 构建 Avalonia 版（手动运行时可取消勾选 Avalonia）。托管 Runner 没有物理显卡，所以只在这里加 `-SkipGpuValidation`；本机重建不要加，离屏 GPU 校验照常进行。
3. 按已发布版本的命名整理附件：`Direct2dCad-Wpf-<版本>-win-x64.msi/.zip`、`Direct2dCad-Avalonia-<版本>-win-x64.msi/.zip` 和一个合并的 `SHA256SUMS.txt`。
4. 可选签名（见下节）。
5. 用固定版本的 Microsoft SBOM 工具（NuGet 包 `Microsoft.Sbom.DotNetTool` 4.1.5）生成 SPDX 2.2 清单 `Direct2dCad-<版本>.spdx.json`；组件来自两个版本发布时还原的依赖（`project.assets.json`）。
6. 符号单独上传为 `release-symbols` 构件，并作为 `*-symbols.zip` 附加到 Release：WPF 的 portable PDB 与 Avalonia NativeAOT 的原生 PDB。运行程序不需要它们。
7. 生成发布说明（签名状态、附件说明、`CHANGELOG.md` 中该版本或 `[Unreleased]` 的内容）。
8. 调用 `acceptance.yml`，在干净的托管 runner 上验收刚构建的附件：两个版本的便携包运行与从上一个已发布版本升级，以及 MSI 的安装、升级、降级拦截、修复、并存和卸载（[运行验收](../scripts/oat/README.md)）。验收失败时不创建草稿。
9. 只有最后一个 job 拥有 `contents: write`，用 `gh release create --draft` 创建**草稿** Release。审阅附件和说明后需手动发布。

## 代码签名（可选）

工作流在以下 secret 存在时签名，缺失时跳过该步骤，发布说明会写明“unsigned”：

| 名称 | 类型 | 内容 |
| --- | --- | --- |
| `SIGNING_CERTIFICATE_BASE64` | secret | PFX 代码签名证书的 Base64，例如 `[Convert]::ToBase64String([IO.File]::ReadAllBytes('codesign.pfx'))` |
| `SIGNING_CERTIFICATE_PASSWORD` | secret | PFX 密码 |
| `SIGNING_TIMESTAMP_URL` | variable（可选） | RFC 3161 时间戳服务，默认 `http://timestamp.digicert.com` |

签名使用 Windows SDK 的 `signtool`（SHA-256 摘要与时间戳）只签两个 MSI，并用 `signtool verify /pa` 验证；证书只在运行期间写入 runner 临时目录，结束后删除。签名改变 MSI 字节，随后重新计算 `SHA256SUMS.txt`。MSI 内的程序文件和便携 ZIP 在签名步骤之前已经打包，仍未签名，发布说明会说明这一点；要签程序文件，需要在 `Build-GitHubRelease.ps1` 与 `publish-windows.ps1` 打包前增加签名步骤。

2026-12-08 在本机用自签名测试证书按该步骤的脚本重放过一次（Windows PowerShell 5.1、`Build-GitHubRelease.ps1` 生成的 WPF MSI，另以其副本代替 Avalonia MSI）：从 Base64 还原 PFX、两个 MSI 的签名与 DigiCert 时间戳、`SHA256SUMS.txt` 的重算（MSI 两行更新、ZIP 不变）和临时证书的删除都正常，签名后的 MSI 能被 Windows Installer 打开。`signtool verify /pa` 对自签名证书按设计失败（根证书不受信任），所以 CI 里只能用链到受信任根的证书。在 GitHub 上还没有跑过。

注意：公开签发的代码签名证书自 2023 年起私钥都放在硬件令牌或云端 HSM 中，不再以 PFX 文件交付，因此上面这条 PFX 路径只适用于还能导出私钥的证书。采用 SignPath、Azure Trusted Signing 或证书商的云签名服务时，需要把该步骤换成对应服务的签名方式。

## 验证状态

- 发布脚本自检（版本推导、符号拆分、校验和刷新、发布说明）随 `scripts/testing/Run-Regression.ps1` 与 Release 工作流运行。
- 0.2.2 的附件由 `release.yml` 在 GitHub 上构建、以草稿创建，审阅后发布。
- 运行验收见 [运行验收](../scripts/oat/README.md)：便携包的启动、保存、强杀后恢复与从 0.2.1 升级已在本机通过（两个版本）；MSI 的安装、升级与卸载由 `acceptance.yml` 在托管 runner 上验收，尚未在 GitHub 上实际运行。GitHub 上目前只有 0.2.2 一个已发布的 Release（更早的版本只剩标签），所以“从上一版本升级”的检查从 0.2.2 之后的版本开始才有对象；在那之前验收只做安装、修复、并存和卸载。
- 未签名；真实打印机、外部 OLE Server、DWG 与完整 DXF 兼容保持为单独的验证／开发项。
- 早期 `0.0.0.2` 的发布清单与验证记录保留在 [2026-10-03 验证](validation/2026-10-03/README.md)。
