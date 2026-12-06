# 本机运行验收（OAT）

`Invoke-LocalOat.ps1` 在本机验收一个便携包的运行行为，不安装任何东西。被测程序从新的输出目录启动，设置和恢复副本分别放在该目录下的 `DIRECT2DCAD_SETTINGS_DIRECTORY` 与 `DIRECT2DCAD_RECOVERY_DIRECTORY`，脚本通过程序自带的本机 MCP 接口操作它。已安装的版本、用户的设置和用户的恢复副本都不会被碰到。WPF 版（`Direct2dCad.exe`）和 Avalonia 版（`Direct2dCad.Avalonia.exe`）都适用。脚本在 Windows PowerShell 5.1 上运行验证过，也按 PowerShell 7 的兼容写法编写，但尚未在 7 上实际运行。

运行期间桌面上会出现程序窗口并被关闭、重开；脚本不发送鼠标或键盘输入。

## 场景

| 场景 | 做什么 | 判定 |
| --- | --- | --- |
| lifecycle | 画 3 个图形并保存，再加 2 个不保存；等一次恢复采集（每 60 秒）后强杀进程；重新启动 | 恢复副本被列出且内容等于强杀前的未保存状态；已保存文件等于保存时的状态；无崩溃日志 |
| upgrade（给出 `-PreviousPackage` 时） | 上一版本在新图层上画直线、圆、圆角矩形、多段线、圆弧、椭圆、样条和中文文字，改一项设置，保存；再加 1 个图形不保存并被强杀。随后被测版本用同一份设置与恢复目录启动 | 设置保留；上一版本留下的恢复副本能列出并打开；上一版本的文件按类型和图层逐项计数一致；用当前格式另存后再打开仍一致；无崩溃日志 |

不覆盖：MSI 的安装、升级、修复和卸载（会改动本机已安装的版本并需要管理员权限），签名与 SmartScreen，真实打印机，DPI/输入法，外部 OLE Server。这些仍需干净机器或人工验收。

## 运行

```powershell
# 当前构建的 WPF 便携包，加上上一版本的升级场景
.\scripts\oat\Invoke-LocalOat.ps1 -Package <新版 Direct2dCad-Wpf-*.zip> -PreviousPackage <上一版 Direct2dCad-Wpf-*.zip>

# Avalonia 版同理；两个包必须是同一个版本线（WPF 对 WPF，Avalonia 对 Avalonia）
.\scripts\oat\Invoke-LocalOat.ps1 -Package <新版 Direct2dCad-Avalonia-*.zip> -PreviousPackage <上一版 Direct2dCad-Avalonia-*.zip>
```

`-Package` 和 `-PreviousPackage` 接受 ZIP 或已解压的目录。`-OutputDirectory` 必须是新目录，默认 `TestResults/oat-<时间>`；结果在其中的 `results/results.json`（逐步记录）和 `results/oat.log`（含每次 MCP 调用的返回摘要）。端口默认 39555，被占用时用 `-Port` 换一个。任一步失败时脚本以退出码 1 结束。一次完整运行约 4 分钟，大部分时间在等恢复采集。

上一版本需要支持 `--mcp-token`，即 0.2.1 及以后。发布 ZIP 可从 GitHub Release 下载，也可用 `scripts/delivery/Build-GitHubRelease.ps1` 和 `Direct2dCad.Avalonia/publish-windows.ps1` 在本机生成。
