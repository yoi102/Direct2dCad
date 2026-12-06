# Direct2dCad

[中文](README.md) | [日本語](README.ja.md) | [English](README.en.md)

Direct2dCad 是面向 Windows 的二维 CAD 编辑器，提供 WPF 和 Avalonia 两种桌面客户端，使用 Direct2D 和 DirectWrite 绘制。它将绘图、精确输入、图形编辑、标注与图纸管理放在同一个桌面工作区中，并提供命令行和 AI 辅助操作。

## 主要功能

- **二维绘图**：直线、多段线、多边形、矩形、圆、圆弧、椭圆、椭圆弧、样条与 NURBS 曲线，以及文字、图像和 OLE 对象。
- **精确输入**：在画布上直接输入坐标、长度、半径、直径、角度和椭圆半轴；支持对象捕捉、网格捕捉、正交与极轴约束。
- **图形编辑**：点选、框选、跨选、选择过滤和控制点编辑；移动、复制、旋转、镜像、缩放，以及适用曲线的偏移、修剪、延伸、圆角、倒角、连接、打断和阵列；分解、清理未使用项、特性匹配、测量和对象锁定。闭合轮廓支持布尔并集、交集与差集。
- **外观与标注**：颜色、线宽、虚线、端帽、连接样式、填充和图案；水平、垂直、对齐、半径、直径、角度标注与引线，可调整字体和箭头样式。
- **图纸组织**：多文档、图层、块与嵌套块引用、块编辑、布局和模型视口，支持撤销重做与跨图纸复制粘贴。
- **文件与输出**：原生 `.d2cad` 文件、常用二维实体的 DXF 导入导出（含填充图案）、SVG / 矢量 PDF / PNG 导出、自动恢复、打印预览和比例打印。
- **命令行与 AI**：Terminal 提供命令帮助、补全和历史；可连接 LM Studio 或 Codex 查询图纸、创建图形和执行可撤销的编辑操作。

界面支持中文、日语和英语，提供明暗主题、可停靠工具箱和可配置的径向菜单。

## 下载与安装

从 [GitHub Releases](https://github.com/yoi102/Direct2dCad/releases) 下载 Windows x64 版本：

- **WPF 版**：选择文件名含 `Wpf` 的 MSI 或 ZIP；便携版运行 `Direct2dCad.exe`。
- **Avalonia 版**：选择文件名含 `Avalonia` 的 MSI 或 ZIP；便携版运行 `Direct2dCad.Avalonia.exe`。

两版均无需另外安装 .NET Runtime：WPF 包自带运行时，Avalonia 包采用 NativeAOT。MSI 可选择安装位置，并创建桌面与开始菜单快捷方式；两版可同时安装。

程序每天最多一次在启动后于后台、或在"帮助 → 检查更新"时查询 GitHub 上的最新版本；有新版时标题栏显示新版本号，点击打开发布页，不会自动下载或安装。请求只带程序名和版本，不发送图纸或个人信息。可在"设置 → 常规"关闭启动检查；设置环境变量 `DIRECT2DCAD_DISABLE_UPDATE_CHECK=1` 则关闭全部检查。

## 快速开始

1. 新建图纸或打开 `.d2cad` / DXF 文件。
2. 在“绘制”页选择工具，通过鼠标指定几何点，或直接在画布的短数值框中输入参数。
3. 选择图形后，在属性面板调整图层和外观，使用“修改”页编辑，或在“标注”页添加尺寸。
4. 保存为 `.d2cad`，也可以导出 DXF，或通过布局和打印预览输出图纸。

常用操作：

- `Tab` / `Shift+Tab` 切换数值字段；`Enter` 确认当前输入，多点绘制接受最后一点后再按 `Enter` 完成。
- `Esc` 逐层取消当前输入或操作，并恢复画布焦点。
- 滚轮缩放，右键或中键平移；控制点编辑先预览，再次左键确认。
- 在 Terminal 输入 `HELP` 查看命令，输入 `TOOLS` / `TOOLHELP` 查看 AI 工具。
- `Ctrl+N/O/S` 新建、打开、保存；`Ctrl+J` 切换 Terminal，`Ctrl+Tab` 导航图纸，`F4` 切换捕捉候选。完整范围见 [快捷键与焦点](docs/SHORTCUTS-AND-FOCUS.md)。
- `Enter` 按当前焦点确认：输入框保留自身提交或换行，单行实体属性校验后回画布，普通面板可确认活动绘图；长按不会连续提交 CAD 步骤。

## AI 连接

在 AI 工具箱中点击齿轮按钮配置连接：

- **LM Studio**：启动 Local Server，并加载支持工具调用的模型。默认地址为 `http://localhost:1234/v1`。
- **Codex**：通过本机 Codex CLI 的登录状态连接 `codex app-server`。

AI 可查询实体、图层和块，创建或修改图形，并打开、保存和切换图纸。编辑结果进入图纸的撤销历史，可继续手动调整。

## MCP 连接

WPF 与 Avalonia 客户端通过官方 `ModelContextProtocol.AspNetCore` NuGet 包提供 MCP Streamable HTTP 服务。启动时添加 `--mcp`，即可通过 `http://127.0.0.1:5277/mcp` 连接当前桌面工作区。

```powershell
dotnet run -c Release --project .\Direct2dCad.wpf\Direct2dCad.wpf.csproj -- --mcp
dotnet run -c Release --project .\Direct2dCad.Avalonia\Direct2dCad.Avalonia.csproj -- --mcp-port 5278
```

也可在“应用程序设置 → MCP”中启用服务、修改端口、查看运行状态和失败原因，并复制实际连接地址。点击“应用”立即生效，设置在下次启动时恢复。初始关闭，默认端口为 5277。

发布后的程序也接受这两个参数。`--mcp-port` 可指定 1 至 65535 之间的端口。命令行参数（以及环境变量中的令牌）只作用于本次启动，不会写入设置：保存其他设置时保留原有的 MCP 设置；只有在设置中或通过 `set_application_settings` 明确修改 MCP 时，才会保存当时生效的值（包括令牌）。`set_application_settings` 的 `reset` 不会关闭当前的 MCP 服务。服务监听本机回环地址，启动结果也显示在 Messages 工具箱中。通过 MCP 修改自身端口或停服时，配置响应返回后再切换服务，客户端需使用新地址重新连接。

可选的访问令牌：在设置中点击“生成”，或通过环境变量 `DIRECT2DCAD_MCP_TOKEN`（也可用 `--mcp-token <令牌>`，但命令行对本机其他程序可见）指定。设置后，客户端必须发送 `Authorization: Bearer <令牌>`，否则返回 401。令牌不会出现在 `get_application_settings` 结果中，AI 和 MCP 工具也无法修改或清除它。

### stdio 传输

只支持以子进程方式启动 MCP 服务器的客户端（如 Claude Desktop），可用 `--mcp-stdio` 运行同一个可执行文件。该模式不打开窗口，在标准输入/输出上提供 MCP，并把工具调用转发给本机正在运行的 Direct2dCad（`http://127.0.0.1:<端口>/mcp`），因此客户端编辑的就是当前打开的图纸，鉴权、来源校验和 UI 线程串行规则只有一份。

```json
{
  "mcpServers": {
    "direct2dcad": {
      "command": "C:\\Program Files\\Direct2dCad\\Direct2dCad.exe",
      "args": ["--mcp-stdio"],
      "env": { "DIRECT2DCAD_MCP_TOKEN": "<设置中的令牌，未启用令牌时删除此行>" }
    }
  }
}
```

Claude Code：`claude mcp add direct2dcad -e DIRECT2DCAD_MCP_TOKEN=<令牌> -- "C:\Program Files\Direct2dCad\Direct2dCad.exe" --mcp-stdio`。Avalonia 版本用 `Direct2dCad.Avalonia.exe`。

- 工具列表由桥接进程直接提供，客户端启动时不会拉起 CAD。第一次工具调用时若端口上没有服务且没有已打开的 Direct2dCad 窗口，会以 `--mcp-port <端口>` 启动 Direct2dCad 并等待最多 60 秒；令牌通过环境变量传递，不出现在命令行。启动的程序会脱离客户端的进程作业（作业允许时），退出客户端不会关闭正在编辑的图纸。加 `--no-launch` 则只报告错误、不自动启动。
- Direct2dCad 已打开但未启用 MCP 时不会再开第二个窗口，而是提示到“应用程序设置 → MCP”启用对应端口。
- 可用参数：`--mcp-port <端口>`（默认 5277）、`--mcp-token <令牌>`（建议改用环境变量）、`--no-launch`。日志写到标准错误，标准输出只有协议消息。
- 程序重启后会自动重连。连接在调用途中断开时，工具结果会说明该调用可能已经执行，需要先检查图纸再重试。含重复属性名的请求与 HTTP 一样被拒绝（`-32700`）。
- 由桥接启动的 Direct2dCad 所用的端口和令牌只在本次运行有效，不会写入设置。

服务支持 `2025-11-25` 初始化会话和 `2026-07-28` 逐请求协议，处理取消通知及 HTTP 断线取消。未知工具名和无效目录游标返回标准 `-32602` 协议错误。只读查询与新增几何具有明确的非破坏性标记，删除、覆盖和已有内容修改具有破坏性标记。

MCP 提供现有 CAD 工具的完整参数定义，支持查询、绘图、编辑、文件操作及画布图像返回。客户端可先调用 `list_documents` 和 `get_agent_capabilities` 获取当前状态与能力，再通过 `document_id` 指定目标图纸。工具调用在 UI 线程上串行执行，每次调用有独立的撤销批次，多实体绘图可用 `add_entities` 合为一个撤销步骤。

- `transfer_entities` 支持跨图纸复制和剪切转移，导入图层、样式、嵌套块和嵌入数据。转移失败会回滚，源图纸与目标图纸各有独立撤销记录。
- `list_document_templates` 列出全部工程模板，`create_document` 的 `template` 参数创建对应图纸。`list_recovery_copies`、`open_recovery_copy` 和 `clear_recovery_copies` 管理恢复版本。
- 无弹窗保存使用 `save_document` 的 `interactive=false`，新图纸同时提供 `file_path`。关闭图纸使用 `close_document` 的 `on_unsaved=save/discard/cancel`。覆盖操作使用 `overwrite=true`，可通过 `expected_sha256` 限定文件版本。`get_file_revision` 查询版本，冲突结果也包含当前版本信息。
- `save_compatible_copy` 保存到独立路径并切换到兼容副本，需要 `allow_loss=true`。`get_application_settings` 与 `set_application_settings` 查询和修改全部通用、渲染、交互及径向菜单偏好。
- `insert_image_from_clipboard` 插入剪贴板图片，`set_block_base_point` 修改块基点，`manage_grid_presets` 支持更新预设数值及完整重排。绘图内容操作可撤销。

## 从源码运行

需要 Windows x64 和 .NET 11 SDK。仓库的 `global.json` 指定 SDK 11.0.100，并允许同特性带的补丁升级。

在仓库根目录执行：

```powershell
dotnet build .\Direct2dCad.slnx -c Release
dotnet run -c Release --project .\Direct2dCad.wpf\Direct2dCad.wpf.csproj
```

生成包含运行时的发布目录：

```powershell
dotnet publish .\Direct2dCad.wpf\Direct2dCad.wpf.csproj -c Release -r win-x64 --self-contained true
```

## 演示与设计

- [基本操作演示 1](https://github.com/user-attachments/assets/53180795-5870-42c7-9148-5586ca1bfd6b)
- [基本操作演示 2](https://github.com/user-attachments/assets/5515d18a-1d88-4851-a8d9-54f10bdee5ed)
- [基本操作演示 3](https://github.com/user-attachments/assets/bc4d198b-6fc4-41e9-8b05-926b85c0c560)
- [基本操作演示 4](https://github.com/user-attachments/assets/f5e29d71-08de-4a61-8dda-ee3dab1f81be)
- [Block 演示](https://github.com/user-attachments/assets/45c5e49e-c59a-4f80-aaf3-de8ec7680310)
- [Layout 演示](https://github.com/user-attachments/assets/847600ec-c82e-4ed0-82d9-443d59339906)
- [OLE 演示](https://github.com/user-attachments/assets/ab1f207f-48c2-40a8-b698-496c6077a0a3)
- [Terminal 演示](https://github.com/user-attachments/assets/fc7236e2-93e8-44f3-800d-b00bfd54f761)
- [LM Studio AI 演示 1](https://github.com/user-attachments/assets/ebb26f5b-63a1-4159-a101-69da56e776a7)、[AI 演示 2](https://github.com/user-attachments/assets/63a6763b-b63c-4a29-a499-cadb94242509)
- [MCP](https://github.com/user-attachments/assets/cacc50eb-0692-46c5-b2b3-a94aa6c3e61a)
- [Figma 设计稿](https://www.figma.com/board/wZWqWgQ9dd1p4KQVBakqmS/Direct2dCad?node-id=52-299&t=jXGAkAOnYQmodsTk-4)

## 许可证

本项目采用 [MIT License](LICENSE.txt)。
