# 架构与项目职责

[返回首页](../README.md) · [CAD 能力与不足](CAD-READINESS.md) · [性能与渲染](PERFORMANCE.md)

当前实现以 `CadDocument` 为图纸数据源，以文档命令管理修改和历史，由 Editor 分发变更，再更新空间查询与渲染资源（Windows 桌面端默认使用 Direct2D，跨平台/WebAssembly/云端无头渲染使用 Skia）。下面先列分层和职责，再列实际项目依赖。

模型、命令、文件格式、命令行协议和 CAD 工具应用层具有独立边界。ViewModel 与交互服务通过 `ICadRenderSession` / `ICadTextMetrics` 使用渲染能力；各客户端宿主按平台装配 Direct2D 或 Skia 后端（WPF 与 Avalonia 桌面端默认 Direct2D，Avalonia 桌面端支持 `--renderer=skia`，WebAssembly 浏览器端与云端后端使用 Skia）。每张图纸由 `IEditorTabFactory` 建立独立 DI scope，关闭标签时释放。

2026-10-06 的问题、实现范围和实际验证见[架构优化实施与验收](ARCHITECTURE-OPTIMIZATION.md)。

2026-10-03 的 M1–M3 增加了以下协作路径，完整范围见[实施状态](M1-M3-STATUS.md)：

- Db 提供毫米公差、参数曲线、解析求交和自适应测量；Commands 构造不可变编辑计划，UI 与工具共用计划后以文档命令提交。预览读取计划，不创建实体；拆分/合并返回新 ID。
- 绘图默认值、显式输入、鼠标捕捉与编辑对象 picking 分开。显式坐标保持原值，对象捕捉查询活动空间索引；原始指针用于选对象和同源预览。
- 精确数字输入和候选切换位于画布，动态输入共用当前文档的工具状态；AvalonDock 的“图纸恢复”直接展示恢复稿列表。简短状态、单位、网格间距和捕捉/约束图标放状态栏。旧布局恢复只补新增面板，保留原面板位置与尺寸。
- Terminal 基础命令保持独立模块，常用变换/布尔简写经 ViewModels 路由到与 AI 相同的 workspace 执行器。文档命令和编辑器历史保持分离；AI 工具在公共执行器发布开始、完成、失败和取消消息，Terminal 有界分批显示。接口和记录边界见[命令行与 AI](COMMANDS-AND-AI.md)。
- IO 统一预算、版本、已识别引用和只读兼容策略；保存会话绑定目标文件版本，恢复使用独立快照目录。未知 section 不能证明引用可安全编辑，默认只读展示。
- 查询先在文档所属线程协作采集独立快照，再后台遍历；采集后和返回前校验文档版本、选择、owner、存活状态，丢弃晚到结果。
- 本地化强类型资源在 MSBuild 中由 `.resx` 自动生成，再由 `ResourceKeysOf` 生成键及翻译映射；新增标签不再依赖 IDE 手动刷新 Designer，避免界面显示资源键。

## 项目组成

| 分层 | 项目 |
|---|---|
| 核心编辑 | `Direct2dCad.Db`, `Direct2dCad.ChangeTracking`, `Direct2dCad.Commands`, `Direct2dCad.CommandLine`, `Direct2dCad.Editor` |
| CAD 应用用例 | `Direct2dCad.Application` |
| AI、Agent 与 MCP | `Direct2dCad.AI.Contracts`, `Direct2dCad.AI.LmStudio`, `Direct2dCad.Agent`, `Direct2dCad.Agent.Codex`, `Direct2dCad.Mcp` |
| 查询与存储 | `Direct2dCad.HitTesting`, `Direct2dCad.Indexing`, `Direct2dCad.IO` |
| 渲染 | `Direct2dCad.Rendering`, `Direct2dCad.Rendering.Transient`, `Direct2dCad.Rendering.Handles`, `Direct2dCad.Rendering.Direct2D`, `Direct2dCad.Rendering.Skia` |
| 平台互操作 | `Direct2dCad.Windows.Interop` |
| 客户端公共能力 | `Direct2dCad.Client.Common`, `Direct2dCad.Lang` |
| ViewModel | `Direct2dCad.ViewModels.Abstractions`, `Direct2dCad.ViewModels.Services`, `Direct2dCad.ViewModels` |
| 桌面宿主共享装配 | `Direct2dCad.Desktop` |
| WPF 客户端 | `Direct2dCad.wpf.Controls`, `Direct2dCad.wpf` |
| Avalonia 与 Web 客户端 | `Direct2dCad.Avalonia.UI`, `Direct2dCad.Avalonia`, `Direct2dCad.Browser` |
| 云端工作区与协作 | `Direct2dCad.Cloud.Contracts`, `Direct2dCad.Server` |

`Direct2dCad.ViewModels.Services` 保存平台接口和 UI 无关的交互协作者；WPF、Avalonia 桌面端和 Browser 端分别提供平台服务实现，跨 ViewModel 通信使用 MessagePipe。

## 架构分层

下图表示主要协作链路；完整项目引用以文末从 `.csproj` 核对的表为准。

```mermaid
flowchart TD
    WPF["Direct2dCad.wpf (Windows Desktop)"] --> DESK["Direct2dCad.Desktop"]
    AV["Direct2dCad.Avalonia (Windows Desktop)"] --> DESK
    AV --> AVUI["Direct2dCad.Avalonia.UI (Shared UI)"]
    WEB["Direct2dCad.Browser (WebAssembly)"] --> AVUI
    DESK --> VM["ViewModels / Interaction Services"]
    DESK --> D2D["Rendering.Direct2D"]
    AVUI --> VM
    AVUI --> SKIA["Rendering.Skia"]
    AVUI --> CLOUDC["Cloud.Contracts"]
    SRV["Direct2dCad.Server (ASP.NET Core)"] --> CLOUDC
    SRV --> SKIA
    SRV --> IO["IO"]
    VM --> APP["Application: tools / queries / workspace contracts"]
    AI["Agent / provider adapters"] --> CONTRACT["AI.Contracts"]
    APP --> CONTRACT
    APP --> EDITOR["Editor"]
    APP --> IO
    APP --> CLI["CommandLine"]
    VM --> R["Rendering contracts"]
    EDITOR --> R
    EDITOR --> C["Commands"]
    EDITOR --> Q["Indexing / HitTesting"]
    C --> CH["ChangeTracking"]
    CH --> DB["Db"]
    Q --> DB
    IO --> DB
    R --> CH
    D2D --> R
    SKIA --> R
```


## 项目职责

### Direct2dCad.AI.Contracts

AI 对话、工具和设置的共享契约，不引用 WPF、具体模型服务和 CAD 数据模型。

- 定义 assistant、tool call 和 tool result 消息协议。
- 定义 AI 客户端、设置和设置存储接口，供 Agent 与各模型适配器复用。

### Direct2dCad.AI.LmStudio

LM Studio/OpenAI-compatible 协议实现，只依赖 `Direct2dCad.AI.Contracts`。

- 获取 LM Studio 已加载的模型，并调用 `/v1/chat/completions`。
- 保存连接地址、模型、temperature 和 CAD 工具开关等用户级设置。

### Direct2dCad.Agent

与 UI、WPF 和 CAD 数据模型无关的 Agent 编排层。

- 管理对话历史、上下文窗口预算和超限重试。
- 执行模型、工具结果、再次调用模型的多轮循环。
- 通过 `IAgentToolset` 使用宿主提供的工具，不直接依赖具体 CAD 命令。
- 通过事件报告 assistant 消息、工具结果和上下文压缩状态。

### Direct2dCad.Agent.Codex

Codex app-server 适配层，复用 Codex CLI 的本机认证和模型配置。

- 通过持久化 stdio JSON-RPC 连接获取模型、管理对话线程并执行 turn。
- 将 `IAgentToolset` 注册为 Codex dynamic tools，与 LM Studio 和 Terminal 共用同一套 CAD 查询及编辑命令。
- 将 CAD 工具执行切回 UI 同步上下文，编辑结果继续进入 `ICadCommand`、undo / redo 和渲染更新链路。
- 支持取消当前 turn；切换提供商、模型或工具配置后会重建 Codex 会话。

CAD 工具目录、查询及执行器位于 `Direct2dCad.Application.Tools` 应用层，并由 AI Agent 和终端共同使用；实体编辑仍通过 `ICadCommand` 进入 undo / redo 和渲染更新链路。

AI Toolbox 的连接配置位于齿轮按钮打开的 MaterialDesign 对话框中。LM Studio 默认连接 `http://localhost:1234/v1`，需先启动 Local Server 并加载支持 tool calling 的模型；Codex 通过本机 `codex app-server` 工作，沿用 Codex CLI 的登录状态，可使用配置默认模型或在对话框中选择模型。AI 可通过稳定的 `document_id` 查询、创建、打开、激活、重命名、保存和关闭工作区图纸，也可在创建实体时设置颜色、线宽、填充与描边样式；每次工具调用在涉及的目标文档上创建独立的原子 undo / redo 步骤。

### Direct2dCad.Application

CAD 应用用例与宿主无关的工具层，不引用 ViewModels、WPF、AvalonDock 或 Direct2D。

- `CadWorkspaceToolExecutor`、`CadDocumentToolExecutor`、实体查询、几何/样式/图层工具和工具命令行路由在这里实现。
- `ICadToolWorkspace` 返回包含 `ICadWorkspaceDocument` / `ICadToolDocumentSession` 的描述，不暴露标签或 ViewModel。
- `CadToolDocumentSession` 支持无界面模型空间编辑；桌面宿主的 ViewModel 实现相同会话契约。布局、块编辑与交互显示由宿主会话报告和处理。
- `IImageImportService`、图片数据、工具活动消息使用应用契约；具体系统导入和窗口操作由 WPF 实现。
- 修改继续经过 Editor/Commands；每次工具调用在目标文档上创建独立原子 undo batch，操作取消、快照版本及关闭检查继续保留。
- `ViewModels/Tools` 只保留 Dock 工作区和当前编辑器适配器。`EditorTabViewModel.ToolSession` 把长操作转接到文档的可取消操作控制器。

### Direct2dCad.Db

核心 CAD 数据模型层，是图纸内容的 source of truth。

主要职责：

- 定义 `CadDocument`、Layer、Block、Entity、Style、FillStyle、HatchPattern 等核心模型。
- 定义 line、circle、arc、ellipse、ellipse arc、rectangle、polyline、spline、text、shape text、block reference 等实体。
- 定义文档级 `CadViewSettings`、grid、origin、layer drawing priority 等设置。
- 定义 `CadPointD`、`CadVectorD`、`CadRectD`、`CadMatrixD` 等几何类型。
- 定义 `EntityId`、`LayerId`、`BlockId`、`StyleId` 等强类型 ID。

原则：这里不依赖 editor、rendering、WPF，也不直接关心 Direct2D 资源。

### Direct2dCad.ChangeTracking

CAD 文档变更描述层。

主要职责：

- 定义 `CadDocumentChangeSet`。
- 定义实体、文档结构、视图设置等变更范围。
- 区分 geometry、appearance、fill、visibility、layer、draw order 等变更类型。
- 作为 Commands、Editor、Indexing、Rendering 之间的中性通知模型。
- 避免 `Direct2dCad.Rendering` / `Direct2dCad.Rendering.Direct2D` 直接依赖 `Direct2dCad.Commands`。

### Direct2dCad.Commands

CAD 文档命令层。

主要职责：

- 定义 `ICadCommand` 和命令执行结果。
- 实现实体 CRUD、属性修改、图层修改、原点设置等可 undo / redo 的文档命令。
- 使用统一的剪贴板快照实现复制、粘贴和重复实体，支持嵌套 Block Reference 及其依赖资源。
- 支持单条命令和批量命令。
- 批量命令是否按组 undo / redo，应该由命令管理设置决定，而不是由渲染层决定。
- 命令执行后返回 `CadDocumentChangeSet`，用于索引、缓存和 Direct2D 资源更新。

### Direct2dCad.CommandLine

与 UI 无关的 CAD 命令行协议与解析层。

主要职责：

- 定义命令目录、语法、别名、执行上下文和执行结果。
- 通过 `ICadCommandLineHandler` 和 `CadCommandLineRegistry` 注册内置、插件或 AI 命令，无需修改中心 switch。
- 支持 `HELP`、undo / redo、fit、选择、删除、复制粘贴以及实体绘制模式命令；复制粘贴结果会报告实体、块引用和依赖块定义数量。
- 支持 Tab 补全、命令历史、空 Enter 重复命令，以及 `X,Y`、`@dX,dY`、`@距离<角度` 坐标输入。
- 将圆、圆弧、椭圆等命令的子模式转换为稳定的语义枚举。
- 不依赖 WPF、ViewModels 或 Editor；当前为复用文档单位枚举与换算而引用 Db，可供桌面 UI、脚本和插件复用。

WPF Terminal 的日志、输入历史和当前文档适配仍由 ViewModel 层负责；真实的文档和视口操作继续进入 Editor 命令系统。

### Direct2dCad.Editor

编辑应用层，协调文档、命令、选择、命中测试、索引、视口和渲染资源更新。

主要职责：

- 提供 `CadEditor` 作为编辑入口。
- 管理文档命令执行、undo、redo；执行入口共享可编辑检查和负载估算。
- 文档历史与编辑器历史分别执行条数/字节预算，一次连续平移手势合并为一条历史。
- 维护选择集。
- 连接 hit testing 和 spatial index。
- 发布 `CadDocumentChangeSet`。
- 文字度量只返回独立测量值；`ApplyDerivedTextBounds` 验证输入仍匹配后应用边界，统一更新空间索引、依赖块及渲染。`IsDerivedGeometry` 区分测量更新与真实编辑，避免打断当前绘图工具或平移历史合并。
- 根据实体变更通知 `ICadGeometryResourceManager` 更新或释放 geometry / brush / text 等资源。
- 提供 pan、zoom、fit 等视口命令。

### Direct2dCad.HitTesting

命中测试层。

主要职责：

- 在 CAD 世界坐标下执行点选、框选、反选候选判断。
- 命中测试需要考虑实体几何、line weight、文本外框或填充规则、block reference 变换等。
- 返回候选实体和命中信息，供 Editor / ViewModels 决定选择行为。

### Direct2dCad.Indexing

空间索引层。

主要职责：

- 记录实体 bounds。
- 按区域查询候选实体。
- 为框选、命中测试、局部刷新提供候选集合。
- 范围计数复用 BVH 节点计数，并用修改前后的 bounds 修正增量；大索引的后续重建基于值快照在后台执行，期间查询合并最新修改。首次构建和快照采集仍在调用线程完成，索引本身不是并发读写容器。
- 当实体 geometry / line weight / fill / visibility / layer 等影响 bounds 或可见性的属性改变时，需要通过变更通知更新索引。

### Direct2dCad.Rendering

渲染抽象层，不绑定具体 Direct2D 后端。

主要职责：

- 定义 `ICadRenderer`，以及应用实际使用的 `ICadRenderSession`、`ICadRenderSessionFactory`、`ICadTextMetrics`。
- 定义文档/worker 租约式 `CadRenderResourceBudget` 和汇总统计。预算限定估算的常驻缓存，不等于驱动显存或单帧峰值上限。
- 定义 `ICadGeometryResourceManager`。
- 定义 `CadViewport`、`CadRenderOptions`。
- 定义 `CadRenderInvalidation`、`CadScreenRect` 和多 dirty rect 局部刷新模型。
- 定义 `ID3D11ImageSource` 桥接接口，支持 WPF 图像源按 dirty rect 刷新。

### Direct2dCad.Rendering.Transient

临时绘制预览场景模型层。

主要职责：

- 定义绘制模式中的临时图形，例如 circle / arc / ellipse / line / polyline / spline / polygon / rectangle / text 预览。
- 定义选择框、复制粘贴预览、snap marker、绘制辅助线和测量文字。
- 使用可递归变换的 transient group 表示跨文档 Block 粘贴预览，并纳入局部刷新、图像和 OLE 缓存管理。
- Transient 图形的 stroke、fill、hatch、line weight 应尽量与最终实体绘制一致。
- 不负责命令执行，也不把临时图形持久化到 `CadDocument`。

### Direct2dCad.Rendering.Handles

选中实体可视化 handle / grip 场景模型层。

主要职责：

- 定义选中外框、grip / handle 点、handle 场景。
- 提供 handle 场景构建和 handle 命中测试所需的数据模型。
- 描述 handle 的位置、类型、尺寸和显示方式。
- 不直接修改 `CadDocument`，实际移动或缩放由 Editor / Commands 完成。

### Direct2dCad.Rendering.Direct2D

Windows Direct2D 渲染实现层，保持独立项目。`Direct2dCad.Rendering` 是抽象；`Direct2dCad.Rendering.Direct2D` 是 Windows 桌面端默认后端实现。

主要职责：

- 使用 Direct2D 绘制 `CadDocument`。
- 使用 DirectWrite 测量和绘制 TrueType 文本。
- 管理 Direct2D geometry / brush / text layout / hatch brush 等资源缓存。
- 绘制 background、grid、origin、实体、transient overlay、selection handle overlay。
- 支持 full render 和多 dirty rect 局部刷新。
- 处理 D3D11 / D3D9 shared surface 与 WPF `D3DImage` / Avalonia 共享纹理交互。
- 在 `EndDraw` 出现可恢复设备失败时重建设备资源并触发全量重绘。

原则：绘制时不应该临时创建所有实体资源；实体创建、修改、删除时应通过 change tracking 驱动资源创建、更新和释放。特殊情况下可以延迟创建，但不能让正常绘制路径变成主要资源构造路径。

### Direct2dCad.Rendering.Skia

跨平台 Skia 渲染实现层（`net11.0`，`IsAotCompatible`），不依赖 Windows / Direct2D，服务于 WebAssembly 浏览器端、Linux/云端无头渲染以及 Avalonia 桌面端可选的 `--renderer=skia` 模式。

主要职责：

- 基于 `SkiaSharp` 实现 `ICadRenderSession`、`ICadRenderSessionFactory` 与 `ICadTextMetrics`。
- 绘制背景、网格、原点、二维实体、填充与图案、transient 预览及选中控制点。
- 通过 `SkiaFontResolver` 管理内嵌/系统字体与 CJK 回退字体（浏览器端加载 Inter 与 Noto Sans CJK，Linux 容器使用系统 Noto CJK 字体）。
- 在无窗口环境下输出离屏位图，供 `Direct2dCad.Server` 渲染缩略图与导出 PNG。

### Direct2dCad.IO

文件读写层。

主要职责：

- 保存和读取 `CadDocument`，同时提供基于文件路径与基于 `Stream` 的读写接口（`CadDocumentStorage.Stream.cs`），供浏览器虚拟文件系统与云端对象存储复用。
- 定义 `.d2cad` 文件容器和 section。
- 支持 section 级版本迁移。
- 支持读取单独 section，例如只读取 settings。
- 序列化文档级 view settings、layer、style、fill / hatch、origin、entity 等内容，并提供 DXF / SVG / 矢量 PDF 导入导出。

### Direct2dCad.Client.Common

客户端通用模型与用户设置层。

主要职责：

- 定义 `CadUserSettings`。
- 定义用户级渲染和交互偏好，例如选中颜色、选择框颜色、grip 颜色、是否开启抗锯齿等。
- 提供 enum description / localization 相关辅助。
- 明确区分用户偏好和图纸文档内容。

设置边界：

- `CadDocument` / `CadViewSettings` 保存与图纸相关的内容，例如背景、网格、原点、图层、绘制优先级。这些应该随 `.d2cad` 保存。
- `CadUserSettings` 保存与当前用户相关的偏好，例如选中颜色、选择框颜色、handle 颜色、抗锯齿开关。这些不应该写入图纸文件。

### Direct2dCad.Lang

多语言资源层。

主要职责：

- 管理 resx 语言资源。
- 提供 `LangKeys` 和 `Strings` 资源访问。
- 支持 WPF 中的 `I18N` XAML 绑定。
- 当前 UI 文本应优先通过 Lang 资源绑定，不应在 XAML 中散落硬编码文本。

### Direct2dCad.ViewModels.Abstractions

WPF / ViewModel 共享的轻量抽象层。

主要职责：

- 定义 `CadCanvasToolMode`。
- 定义画布输入结果、光标类型、鼠标按钮等输入 DTO。
- 定义 WPF/XAML 需要直接绑定的 ViewModel enum。
- 避免 WPF 项目为了绑定 enum 而依赖重型 ViewModel 服务实现。

### Direct2dCad.ViewModels.Services

ViewModel 交互服务与平台边界层。通过 Rendering 中性契约访问渲染会话、文字度量和 OLE 回调，不引用 Direct2D 后端。绘制、交互、几何、渲染协调按职责协作。

主要职责：

- Platform：定义 ViewModel 依赖的平台边界，按 Dialogs、Importing、Ole、Notifications、Settings、Toolboxes 分组；其中用户设置使用 Store 语义，工具箱图标使用 Provider 语义，主题和语言明确为 Application 级能力。
- Events：定义 MessagePipe 消息，例如 document interaction state、view settings、editor tab document summary、theme changed。
- Drawing：绘制状态、绘制点击处理、绘制实体创建、绘制预览、绘制默认样式。
- Geometry：绘制预览和 grip drag 相关几何构造。
- Interactions：pan、selection window、copy / paste、grip drag、viewport 初始化等交互控制器。
- Rendering：overlay scene 协调、render resource attach/detach、render invalidation 计算。
- Snapping：鼠标吸附逻辑。
- Styling：预览样式、layer-following 样式解析。
- Text：文本测量服务，隔离 DirectWrite 测量能力对 ViewModel 的影响。

### Direct2dCad.ViewModels

WPF ViewModel 层。

主要职责：

- 定义 `MainViewModel`、`EditorTabViewModel`、`CadDocumentViewModel`。
- 定义文档、图层、属性、搜索、选择过滤和命令行等 Toolbox ViewModel。
- 绑定绘制模式、选择状态、图层、实体属性、用户设置和文档设置。
- 协调 transient scene、handle scene 和注入的 `ICadRenderSession`。
- 使用 `Direct2dCad.ViewModels.Services` 中定义的服务接口和 MessagePipe 消息。

`CadDocumentViewModel` 的方向：只保留画布输入协调、命令入口和状态聚合。绘制预览、grip drag、snapping、render invalidation、文本测量等细分逻辑应继续放到 `Direct2dCad.ViewModels.Services`。

### Direct2dCad.Desktop

WPF 与 Avalonia 两个可执行宿主共用的装配层，项目文件为 `Direct2dCad.Desktop/Direct2dCad.Desktop.csproj`（`IsAotCompatible`）。

主要职责：

- `AddDirect2dCadDesktop` 注册两个宿主相同的服务：ViewModel、MessagePipe（`CadMessagePipe` 显式注册全部消息类型，NativeAOT 下不能依赖开放泛型）、Direct2D 会话工厂与资源预算、用户/工作区/面板/AI 设置存储、MCP、命令行、消息日志和 AI 后端。
- 宿主只传入差异：UI 线程 `SynchronizationContext`、设置目录（WPF `%APPDATA%\Direct2dCad`，Avalonia `%APPDATA%\Direct2dCad\Avalonia`）和 AI 设置文件路径。
- 面板顺序由 `Direct2dCad.ViewModels` 的 `CadToolboxCatalog` 决定，各宿主用 `ICadToolboxRegistrar` 映射到 AvalonDock 或 Dock.Avalonia。
- 对话框、剪贴板、OLE、打印、主题、语言、字体、图标和停靠布局等平台服务仍由各宿主注册。两个宿主的打印服务预览和提交同一张页面：`Printing/CadPrintPages` 用共享 Direct2D 渲染器记录页面，`Direct2dCad.Windows.Interop` 的 `VectorPrinting` 提交；只有打印对话框各自实现。

### Direct2dCad.wpf.Controls

WPF 控件库项目，项目文件为 `Direct2dCad.wpf.Controls/Direct2dCad.wpf.Controls.csproj`。

主要职责：

- 放可复用 WPF 控件。
- 不依赖业务项目。

### Direct2dCad.wpf

WPF 应用层。

主要职责：

- 提供 WPF 启动入口、`MainWindow`、`CadCanvas`，注册 Direct2D 会话工厂和共享资源预算。
- 使用 `IEditorTabFactory` 创建文档 scope；新建、打开、模板、DXF、恢复和工具工作区走同一工厂。启用 `ValidateScopes` 防止重新从根容器解析文档。
- 提供 Ribbon、StatusBar、文档、图层、属性、搜索、选择过滤和 Terminal 等 View。
- 实现 `Direct2dCad.ViewModels.Services/Platform` 中定义的平台能力，并在 `Services/Application`、`Dialogs`、`Importing`、`Ole`、`Notifications`、`Toolboxes` 中按职责组织。
- 承载 `D3D11ImageSource` / `D3DImage`。
- 通过依赖注入装配 ViewModel 和 WPF 服务。

### Direct2dCad.Avalonia.UI

跨平台 Avalonia 共享 UI 库（`net11.0`，`IsAotCompatible`），由 `Direct2dCad.Avalonia`（Windows 桌面）与 `Direct2dCad.Browser`（WebAssembly）共同引用。

主要职责：

- 提供主工作区壳层 `MainView`（Ribbon、欢迎页、多文档标签、Dock 面板停靠、状态栏、快捷键路由、文件拖放打开及云端工作区对话框 `CloudWorkspaceDialog`）。
- 提供平台无关的 `CadCanvas` 与 `ICadCanvasPresenter` 抽象（桌面端可挂接 Direct2D 共享纹理或 Skia，浏览器端挂接 Skia）。
- 承载由 `tools/Direct2dCad.Avalonia.Generate` 生成的编译绑定视图（`Views/Generated/`）、属性面板、径向菜单和通用 UI 服务（`DialogService`、`CultureService`、`ThemeService`、`CloudWorkspaceService`、`SkiaImageServices`）。

### Direct2dCad.Avalonia

Avalonia Windows x64 桌面宿主（`net11.0-windows`，支持 NativeAOT 发布）。

主要职责：

- 装配 `Direct2dCad.Desktop` 共享桌面服务与 `Direct2dCad.Avalonia.UI`，提供集成自绘标题栏的 `MainWindow`（含窗口级拖放兜底）。
- 通过 `Direct2DCanvasPresenter` / `GpuCanvasPresenter` 以 keyed-mutex D3D11 共享纹理呈现 Direct2D 渲染结果，也支持 `--renderer=skia` 切换 Skia 渲染。
- 提供 Windows 专属服务：文件对话框、OLE 宿主、矢量 XPS 打印与预览、高对比度主题适配及本地云端凭据存储（`DesktopCloudStorageStore`）。

### Direct2dCad.Browser

Avalonia WebAssembly 浏览器客户端（`net11.0-browser`），详见 [Direct2dCad.Browser/README.md](../Direct2dCad.Browser/README.md)。

主要职责：

- 基于 `Avalonia.Browser`（WebGL2 / WebGL1 / Software2D）在单视图宿主中挂载 `MainView` 与 `SkiaCadRenderSessionFactory`。
- 通过 `wwwroot/main.js` 与 `cad-interop.js` 预加载 Pan-CJK 字体回退（`NotoSansCJK-Regular.otf`）、安装浏览器输入拦截（右键菜单、`Ctrl+滚轮`、`Ctrl+S/O/P/F`、防误拖跳转）并提供 Blob 下载与 `localStorage` 桥接。
- 通过 `BrowserFileDialogService` 实现 HTML5 文件选择与拖放 `.d2cad`/`.dxf` 流式暂存到 WASM 虚拟文件系统，并支持保存/导出自动触发浏览器下载或同步到云端。

### Direct2dCad.Cloud.Contracts

云端 API 与实时协作客户端契约库（`net11.0`），供 `Direct2dCad.Avalonia.UI` 与 `Direct2dCad.Server` 共用。

主要职责：

- 定义工作区、图纸、修订版本、签出锁和协作事件的源生成 JSON 模型（`CloudModels.cs`、`CloudJsonContext.cs`）。
- 提供 HTTP 客户端 `CadCloudApiClient` 与 SignalR 实时协作客户端 `CadCloudRealtimeClient`。

### Direct2dCad.Server

ASP.NET Core 云端工作区与协作后端（`net11.0`），详见 [Direct2dCad.Server/README.md](../Direct2dCad.Server/README.md)。

主要职责：

- 提供多租户账号认证（JWT Bearer）、工作区与角色权限管理（`Owner` / `Editor` / `Viewer`），同时支持默认零配置 SQLite 与 PostgreSQL。
- 通过内容寻址存储（`LocalFileBlobStore`）管理 `.d2cad` 修订版本、乐观并发校验、一键回滚与超时签出锁。
- 提供 SignalR 协作 Hub（`/hubs/collaboration`）及基于 `Direct2dCad.Rendering.Skia` 的无头服务端缩略图、PDF/SVG/DXF/PNG 导出与 DXF 导入接口。
- 可通过 `CadCloud:StaticWebRoot`（及 `Dockerfile` / `docker-compose.yml`）同源托管 `Direct2dCad.Browser` 静态产物。

## 项目引用表

以下从当前解决方案各生产 `.csproj` 文件核对直接项目引用；测试和 benchmark 单独验证。

| 项目 | 直接项目引用 |
| --- | --- |
| [Direct2dCad.Application](../Direct2dCad.Application/Direct2dCad.Application.csproj) | `Direct2dCad.AI.Contracts`, `Direct2dCad.CommandLine`, `Direct2dCad.Editor`, `Direct2dCad.IO`, `Direct2dCad.Lang` |
| [Direct2dCad.Agent](../Direct2dCad.Agent/Direct2dCad.Agent.csproj) | `Direct2dCad.AI.Contracts` |
| [Direct2dCad.Agent.Codex](../Direct2dCad.Agent.Codex/Direct2dCad.Agent.Codex.csproj) | `Direct2dCad.Agent`, `Direct2dCad.AI.Contracts` |
| [Direct2dCad.AI.Contracts](../Direct2dCad.AI.Contracts/Direct2dCad.AI.Contracts.csproj) | 无 |
| [Direct2dCad.AI.LmStudio](../Direct2dCad.AI.LmStudio/Direct2dCad.AI.LmStudio.csproj) | `Direct2dCad.AI.Contracts` |
| [Direct2dCad.Client.Common](../Direct2dCad.Client.Common/Direct2dCad.Client.Common.csproj) | `Direct2dCad.Db`, `Direct2dCad.Rendering` |
| [Direct2dCad.Lang](../Direct2dCad.Lang/Direct2dCad.Lang.csproj) | 无 |
| [Direct2dCad.ViewModels.Abstractions](../Direct2dCad.ViewModels.Abstractions/Direct2dCad.ViewModels.Abstractions.csproj) | `Direct2dCad.Client.Common`, `Direct2dCad.Lang` |
| [Direct2dCad.ViewModels.Services](../Direct2dCad.ViewModels.Services/Direct2dCad.ViewModels.Services.csproj) | `Direct2dCad.IO`, `Direct2dCad.AI.Contracts`, `Direct2dCad.ChangeTracking`, `Direct2dCad.Commands`, `Direct2dCad.Client.Common`, `Direct2dCad.Db`, `Direct2dCad.Editor`, `Direct2dCad.Rendering.Handles`, `Direct2dCad.Rendering.Transient`, `Direct2dCad.Rendering`, `Direct2dCad.ViewModels.Abstractions`, `Direct2dCad.Application` |
| [Direct2dCad.ViewModels](../Direct2dCad.ViewModels/Direct2dCad.ViewModels.csproj) | `Direct2dCad.Agent`, `Direct2dCad.Agent.Codex`, `Direct2dCad.AI.Contracts`, `Direct2dCad.CommandLine`, `Direct2dCad.Commands`, `Direct2dCad.ChangeTracking`, `Direct2dCad.Client.Common`, `Direct2dCad.Editor`, `Direct2dCad.IO`, `Direct2dCad.Lang`, `Direct2dCad.Rendering`, `Direct2dCad.Rendering.Handles`, `Direct2dCad.Rendering.Transient`, `Direct2dCad.ViewModels.Abstractions`, `Direct2dCad.ViewModels.Services`, `Direct2dCad.Application` |
| [Direct2dCad.Desktop](../Direct2dCad.Desktop/Direct2dCad.Desktop.csproj) | `Direct2dCad.ViewModels`, `Direct2dCad.Mcp`, `Direct2dCad.AI.LmStudio`, `Direct2dCad.Agent.Codex`, `Direct2dCad.Rendering.Direct2D` |
| [Direct2dCad.wpf.Controls](../Direct2dCad.wpf.Controls/Direct2dCad.wpf.Controls.csproj) | 无 |
| [Direct2dCad.wpf](../Direct2dCad.wpf/Direct2dCad.wpf.csproj) | `Direct2dCad.Desktop`, `Direct2dCad.Mcp`, `Direct2dCad.Agent.Codex`, `Direct2dCad.AI.Contracts`, `Direct2dCad.AI.LmStudio`, `Direct2dCad.CommandLine`, `Direct2dCad.wpf.Controls`, `Direct2dCad.Editor`, `Direct2dCad.Windows.Interop`, `Direct2dCad.Rendering.Direct2D`, `Direct2dCad.ViewModels`, `Direct2dCad.ViewModels.Services` |
| [Direct2dCad.Avalonia.UI](../Direct2dCad.Avalonia.UI/Direct2dCad.Avalonia.UI.csproj) | `Direct2dCad.Cloud.Contracts`, `Direct2dCad.Rendering.Skia`, `Direct2dCad.ViewModels`, `Direct2dCad.AI.LmStudio` |
| [Direct2dCad.Avalonia](../Direct2dCad.Avalonia/Direct2dCad.Avalonia.csproj) | `Direct2dCad.Avalonia.UI`, `Direct2dCad.Desktop`, `Direct2dCad.Mcp`, `Direct2dCad.ViewModels`, `Direct2dCad.AI.LmStudio`, `Direct2dCad.Agent.Codex`, `Direct2dCad.Rendering.Direct2D`, `Direct2dCad.Rendering.Skia`, `Direct2dCad.Windows.Interop` |
| [Direct2dCad.Browser](../Direct2dCad.Browser/Direct2dCad.Browser.csproj) | `Direct2dCad.Avalonia.UI`, `Direct2dCad.Rendering.Skia`, `Direct2dCad.ViewModels`, `Direct2dCad.AI.LmStudio` |
| [Direct2dCad.Cloud.Contracts](../Direct2dCad.Cloud.Contracts/Direct2dCad.Cloud.Contracts.csproj) | 无 |
| [Direct2dCad.Server](../Direct2dCad.Server/Direct2dCad.Server.csproj) | `Direct2dCad.Cloud.Contracts`, `Direct2dCad.Db`, `Direct2dCad.IO`, `Direct2dCad.Rendering`, `Direct2dCad.Rendering.Skia` |
| [Direct2dCad.Commands](../Direct2dCad.Commands/Direct2dCad.Commands.csproj) | `Direct2dCad.ChangeTracking`, `Direct2dCad.Db` |
| [Direct2dCad.CommandLine](../Direct2dCad.CommandLine/Direct2dCad.CommandLine.csproj) | `Direct2dCad.Db`, `Direct2dCad.Lang` |
| [Direct2dCad.ChangeTracking](../Direct2dCad.ChangeTracking/Direct2dCad.ChangeTracking.csproj) | `Direct2dCad.Db` |
| [Direct2dCad.Db](../Direct2dCad.Db/Direct2dCad.Db.csproj) | 无 |
| [Direct2dCad.Rendering.Direct2D](../Direct2dCad.Rendering.Direct2D/Direct2dCad.Rendering.Direct2D.csproj) | `Direct2dCad.ChangeTracking`, `Direct2dCad.Db`, `Direct2dCad.Rendering`, `Direct2dCad.Rendering.Handles`, `Direct2dCad.Rendering.Transient` |
| [Direct2dCad.Rendering.Skia](../Direct2dCad.Rendering.Skia/Direct2dCad.Rendering.Skia.csproj) | `Direct2dCad.ChangeTracking`, `Direct2dCad.Db`, `Direct2dCad.Rendering`, `Direct2dCad.Rendering.Handles`, `Direct2dCad.Rendering.Transient` |
| [Direct2dCad.Editor](../Direct2dCad.Editor/Direct2dCad.Editor.csproj) | `Direct2dCad.ChangeTracking`, `Direct2dCad.Commands`, `Direct2dCad.Db`, `Direct2dCad.HitTesting`, `Direct2dCad.Indexing`, `Direct2dCad.Rendering` |
| [Direct2dCad.HitTesting](../Direct2dCad.HitTesting/Direct2dCad.HitTesting.csproj) | `Direct2dCad.Db` |
| [Direct2dCad.Indexing](../Direct2dCad.Indexing/Direct2dCad.Indexing.csproj) | `Direct2dCad.Db` |
| [Direct2dCad.IO](../Direct2dCad.IO/Direct2dCad.IO.csproj) | `Direct2dCad.Db` |
| [Direct2dCad.Windows.Interop](../Direct2dCad.Windows.Interop/Direct2dCad.Windows.Interop.csproj) | 无 |
| [Direct2dCad.Rendering](../Direct2dCad.Rendering/Direct2dCad.Rendering.csproj) | `Direct2dCad.ChangeTracking`, `Direct2dCad.Rendering.Handles`, `Direct2dCad.Rendering.Transient`, `Direct2dCad.Db` |
| [Direct2dCad.Rendering.Handles](../Direct2dCad.Rendering.Handles/Direct2dCad.Rendering.Handles.csproj) | `Direct2dCad.Db` |
| [Direct2dCad.Rendering.Transient](../Direct2dCad.Rendering.Transient/Direct2dCad.Rendering.Transient.csproj) | `Direct2dCad.Db` |

## NuGet 依赖

核心包版本统一由 [Directory.Packages.props](../Directory.Packages.props)（NuGet Central Package Management）管理：

| 项目 | 主要 NuGet 依赖 |
| --- | --- |
| `Direct2dCad.Lang` | `Antelcat.I18N.SourceGenerators` 2.0.0-preview-2 |
| `Direct2dCad.ViewModels.Services` | `CommunityToolkit.Mvvm` 8.4.2, `MessagePipe` 1.8.2 |
| `Direct2dCad.ViewModels` | `CommunityToolkit.Mvvm` 8.4.2, `Dirkster.AvalonDock.Core` / `.Mvvm` / `.Mvvm.CommunityToolkit` 5.1.0, `MessagePipe` 1.8.2, `Microsoft.Extensions.DependencyInjection` 11.0.1 |
| `Direct2dCad.wpf` | `Antelcat.I18N.WPF` 2.0.0-preview-1, `CommunityToolkit.Mvvm` 8.4.2, `Dirkster.AvalonDock` 5.1.0, `gong-wpf-dragdrop` 4.0.0, `MahApps.Metro` 3.0.0-rc0529, `MaterialDesignThemes.MahApps` 5.4.0, `MessagePipe` 1.8.2, `Microsoft.Extensions.DependencyInjection` 11.0.1 |
| `Direct2dCad.Avalonia.UI` | `Avalonia` / `.Skia` / `.HarfBuzz` / `.Themes.Fluent` / `.Controls.ColorPicker` 12.2.1, `Avalonia.Controls.DataGrid` 12.1.2, `Material.Avalonia` / `.DataGrid` 3.22.1, `DialogHost.Avalonia` 0.12.4, `Dock.Avalonia` / `.Model.Mvvm` / `.Themes.Fluent` 12.2.0 |
| `Direct2dCad.Avalonia` | 上述 `Avalonia.UI` 依赖 + `Avalonia.Win32` 12.2.1（及 Debug/烟测用的 `Avalonia.Headless` 12.2.1） |
| `Direct2dCad.Browser` | `Avalonia.Browser` 12.2.1, `Avalonia.Fonts.Inter` 12.2.1, `PrintSharp.Fonts.NotoSansCjk` 0.5.2, `SkiaSharp.NativeAssets.WebAssembly` 3.119.4 |
| `Direct2dCad.Rendering.Direct2D` | `Vortice.Direct2D1` / `.Direct3D11` / `.Direct3D9` 3.8.3 |
| `Direct2dCad.Rendering.Skia` | `SkiaSharp` 3.119.4 |
| `Direct2dCad.Cloud.Contracts` | `Microsoft.AspNetCore.SignalR.Client` 11.0.1 |
| `Direct2dCad.Server` | `Microsoft.AspNetCore.Authentication.JwtBearer` 11.0.1, `Microsoft.EntityFrameworkCore.Sqlite` 11.0.1, `Npgsql.EntityFrameworkCore.PostgreSQL` 11.0.0, `SkiaSharp.NativeAssets.Linux` 3.119.4 |
| `Direct2dCad.Mcp` | `ModelContextProtocol.AspNetCore` 2.4.1 |
| `Direct2dCad.IO` | `MessagePack` 3.1.12 |
| `Direct2dCad.Db` | `StronglyTypedId` 1.0.0-beta08 |
| `Direct2dCad.Windows.Interop` | `Microsoft.Windows.CsWin32` 0.3.371 |
| `Direct2dCad.Benchmarks` | `BenchmarkDotNet` 0.15.8 |
| `Direct2dCad.Browser.E2E.Tests` | `Microsoft.Playwright` 1.66.1, `SkiaSharp` 3.119.4 |
