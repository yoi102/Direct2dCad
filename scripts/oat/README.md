# 运行验收（OAT）

本目录的脚本验收发布包装到机器上以后的运行行为：便携包的启动、保存、强杀后恢复和从上一版本升级（`Invoke-LocalOat.ps1`），以及 MSI 的安装、升级、降级拦截、修复、两个版本并存和卸载（`Test-MsiLifecycle.ps1`）。两者都通过程序自带的本机 MCP 接口操作被测程序，不发送鼠标或键盘输入；运行期间桌面上会出现程序窗口并被关闭、重开。共用的结果记录和 MCP 客户端在 `OatCommon.psm1`。WPF 版（`Direct2dCad.exe`）和 Avalonia 版（`Direct2dCad.Avalonia.exe`）都适用。`Invoke-LocalOat.ps1` 在 Windows PowerShell 5.1 上运行验证过；`Test-MsiLifecycle.ps1` 会改动机器，本机只做过语法检查和读取 MSI 表的检查，实际运行要在一次性机器上。两者都按 PowerShell 7 的兼容写法编写；GitHub Actions 用 PowerShell 7 运行。

[`.github/workflows/acceptance.yml`](../../.github/workflows/acceptance.yml) 在 GitHub 托管的干净 Windows runner 上依次运行两个版本的便携包验收和 MSI 生命周期验收，并与上一个已发布版本的附件比较。`release.yml` 在创建草稿 Release 之前调用它，验收失败就不创建草稿；也可以手动运行它，验收一个已经发布的版本。上一版本取比被测版本旧的最新已发布 Release；没有时（例如 0.2.2 之前的版本在 GitHub 上已无 Release），升级相关的检查被跳过。

## 便携包：`Invoke-LocalOat.ps1`

不安装任何东西。被测程序从新的输出目录启动，设置和恢复副本分别放在该目录下的 `DIRECT2DCAD_SETTINGS_DIRECTORY` 与 `DIRECT2DCAD_RECOVERY_DIRECTORY`，已安装的版本、用户的设置和用户的恢复副本都不会被碰到，可以在开发机上运行。

| 场景 | 做什么 | 判定 |
| --- | --- | --- |
| lifecycle | 画 3 个图形并保存，再加 2 个不保存；等一次恢复采集（每 60 秒）后强杀进程；重新启动；最后把已保存的图纸作为命令行参数启动（文件关联双击时就是这样） | 恢复副本被列出且内容等于强杀前的未保存状态；已保存文件从磁盘重新读取后等于保存时的状态；命令行给出的图纸在启动时打开；无崩溃日志 |
| upgrade（给出 `-PreviousPackage` 时） | 上一版本在新图层上画直线、圆、圆角矩形、多段线、圆弧、椭圆、样条和中文文字，改一项设置，保存；再加 1 个图形不保存并被强杀。随后被测版本用同一份设置与恢复目录启动 | 设置保留；上一版本留下的恢复副本能列出并打开；上一版本的文件按类型和图层逐项计数一致；用当前格式另存、关闭后再从磁盘打开仍一致；无崩溃日志 |

```powershell
# 当前构建的 WPF 便携包，加上上一版本的升级场景
.\scripts\oat\Invoke-LocalOat.ps1 -Package <新版 Direct2dCad-Wpf-*.zip> -PreviousPackage <上一版 Direct2dCad-Wpf-*.zip>

# Avalonia 版同理；两个包必须是同一个版本线（WPF 对 WPF，Avalonia 对 Avalonia）
.\scripts\oat\Invoke-LocalOat.ps1 -Package <新版 Direct2dCad-Avalonia-*.zip> -PreviousPackage <上一版 Direct2dCad-Avalonia-*.zip>
```

`-Package` 和 `-PreviousPackage` 接受 ZIP 或已解压的目录（相对路径从当前目录算起）。`-OutputDirectory` 必须是新目录，默认是仓库下的 `TestResults/oat-<时间>`；结果在其中的 `results/results.json`（逐步记录）和 `results/oat.log`（含每次 MCP 调用的返回摘要）。端口默认 39555，被占用时用 `-Port` 换一个。任一步失败时脚本以退出码 1 结束。一次完整运行约 5 分钟，大部分时间在等恢复采集。

上一版本需要支持 `--mcp-token`，即 0.2.1 及以后。发布 ZIP 可从 GitHub Release 下载，也可用 `scripts/delivery/Build-GitHubRelease.ps1` 和 `Direct2dCad.Avalonia/publish-windows.ps1` 在本机生成。

## MSI：`Test-MsiLifecycle.ps1`

**会改动机器**：安装和卸载按机器安装的产品，需要管理员权限和 `-AllowMachineChanges` 开关；被测版本或另一版本已经装在这台机器上时直接拒绝运行。只在一次性的机器上运行（GitHub 托管 runner、可回滚的虚拟机），不要在开发机上运行。被测程序用当前用户真实的设置和恢复目录，这样才能检查升级和卸载对用户数据的影响。

依次检查：

1. 安装上一版本（给出 `-PreviousMsi` 时）：退出码、控制面板中只有一项且版本正确、开始菜单和桌面快捷方式、程序文件版本、.d2cad"打开方式"登记；用 MCP 启动、画图保存并改一项设置。文件关联从 0.2.3 起才有：安装包的 Registry 表里有这项登记时检查它存在且命令指向安装的程序，没有时（0.2.2 及以前）检查它不存在。
2. 安装被测版本（升级）：同上，并确认上一版本已被替换；程序能启动且报告被测版本；设置保留；上一版本保存的图纸从磁盘打开后计数一致。
3. 再装上一版本：必须因版本降级被拒绝（退出码 1603，安装日志里有 `WIX_DOWNGRADE_DETECTED`；其他失败，如另一安装正在进行，不算通过），被测版本仍在。
4. 删掉程序 EXE 后用 `msiexec /fa` 修复：文件恢复且版本正确。
5. 安装另一版本（给出 `-OtherEditionMsi` 时）：两者并存。
6. 卸载被测版本：控制面板项、快捷方式、程序目录、本产品的注册表值和文件关联都被删除；`%APPDATA%\Direct2dCad` 与 `%LOCALAPPDATA%\Direct2dCad` 下的设置、恢复副本和日志一个不少，图纸仍在。另一版本仍然安装、能启动，随后也被卸载并做同样的检查。

中途失败时，脚本结束前会卸载本次装上的产品（运行前已拒绝"已安装"的情况，所以此时装着的都是本次装的），下一个版本的运行不会被"已安装"挡住、能报告自己的结果。

```powershell
# 只在一次性的机器上，用管理员 PowerShell
.\scripts\oat\Test-MsiLifecycle.ps1 -Msi <新版 Wpf.msi> -PreviousMsi <上一版 Wpf.msi> -OtherEditionMsi <新版 Avalonia.msi> -AllowMachineChanges
```

结果和每次 `msiexec` 的详细日志在输出目录的 `results/` 下，默认端口 39556。

## 不覆盖

签名与 SmartScreen、真实打印机、DPI/输入法、外部 OLE Server、非管理员账户下的使用。这些仍需人工或真实环境验收。
