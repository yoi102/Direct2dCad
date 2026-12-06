# Avalonia / WPF UI 逐项对照

2026-10-09 建立，2026-12-02 按当前源码校正下表和“仍存在的可见差异”。按用户最新要求，验收目标为布局大致一致、操作一致；所有 UI 库可以保留相近的原生控件样式；Dock.Avalonia 可以使用自己的标题条、菜单和动画。下表记录具体项目，生成视图审查为零不表示所有操作已逐个实机验证；最终二进制、自动验证和桌面观察分别记录。

| 区域 | 本轮具体修改 | 对照范围 |
| --- | --- | --- |
| 主窗口 | 32px 主题标题栏、置顶/主题/语言/窗口操作，1300×900 初始尺寸 | WPF MainWindow |
| Ribbon | 页签置于工具下方，恢复布尔图标，保留大小按钮与菜单层次 | MainRibbonView |
| 停靠区域 | Dock.Avalonia 12.0.0.2 原生停靠；默认左侧文档/图层页签、右侧通高属性、底部命令行；六个目的区域仍可选，空区域自动收起；局部方向引导、浮动/拖动/自动隐藏/关闭/恢复 | 六区布局与原业务状态模型；独立原生布局 JSON 保存分栏、活动页和浮动窗口 |
| 文档页签 | 紧凑名称、关闭图标、选择边框 | 编辑文档页签 |
| Welcome | 启动显示欢迎页，New/Open 才创建或激活图纸 | WPF 初始静态页 |
| 文档列表 | 名称行和红色修改标记；保存、文件夹、关闭移入右键 | DocumentExplorerToolboxView |
| 名称编辑 | 文档、图层、块、布局双击/F2，Enter 提交、Escape 取消、空白拒绝 | EditableTextBlock 操作 |
| 图层 | 添加/删除/刷新；每行“设为当前图层”按钮（当前层显示实心标记）；可见/锁定/冻结矢量图标；优先级/数量/线宽紧凑显示 | LayersToolboxView |
| 块 | ID/E/R 信息、底部插入/编辑/退出/删除图标 | BlocksToolboxView |
| 属性数字 | 水平 +/−、格式精度与范围、保留原模型数值 | MahApps 数字编辑 |
| 选择过滤器 | 类型列、全选列、右侧复选框、分隔线 | SelectionFilterToolboxView |
| 实体搜索 | 范围单选、并排图层/类型筛选、双击定位、紧凑结果；标题栏“选择全部结果”和刷新按钮 | EntitySearchToolboxView |
| 图纸恢复 | 右上全部清除，文件/时间行、恢复/移除按钮、文件夹右键 | DrawingRecoveryToolboxView |
| 消息 | 单行搜索/严重程度/清除，All 可返回，64/76/* 列 | MessageToolboxView |
| 命令行 | 时间戳列、分级颜色、> 输入提示，阅读旧记录时暂停跟随，新输出按钮 | CommandLineToolboxView |
| AI | 连接状态、聊天气泡、图片预览、附件缩略图、右侧发送/停止列 | AiAssistantToolboxView |
| 编辑画布 | 删除额外工具栏，适应窗口图标放在画布左上角；偏移、修剪、圆角等曲线编辑及变换/测量/特性匹配的参数面板只在画布左上角显示一份（属性面板只放标注参数），显示时适应窗口按钮移到左下角；点击面板按钮或开关后键盘焦点回到画布 | EditorTabView、CadDocumentView、CadEditParametersView |
| 布局操作 | 打印/创建视口/PAPER/MODEL/视口选择/添加/删除/设置 | 布局页底栏 |
| 状态栏 | 上行左侧为绘图步骤提示和输入错误（固定行高），右侧为选中数量和捕捉候选；下行左侧为当前工具、当前图层选择、坐标、单位、网格类型/主次间距、网格捕捉/对象捕捉/正交/极轴图标，右侧为视图详情、图纸恢复和操作进度；自动化 ID 与 WPF 一致 | MainStatusBarView |
| 状态详情 | 极轴角度、捕捉容差、全部 8 种对象捕捉（端点/中点/圆心/交点/垂足/切点/象限点/最近点）、原点/捕捉标记、背景颜色；自动化 ID 与 WPF 一致 | 原状态 popup |
| 通知 | 临时右下浮层，不占永久底栏；操作进度仍可取消 | Snackbar |
| 设置 | 左侧176px分类导航、分组标题、Reset/OK/Apply/Cancel、主题标题栏 | User/DocumentSettings |
| 动态输入 | 按构造线单独摆放，宽/高/曲线尺寸辅助线、固定值图标、防重叠/越界 | CadDocumentView 定位规则 |
| 轮盘 | 292px八扇区、44px取消区域、28px原绘图图标、中心动作文字 | CadRadialMenuPopup |
| 打印预览 | 1100×780、左侧真实打印机/纸张/方向/份数/DPI/缩放/范围，右侧纸张与驱动设置入口 | CadPrintPreviewDialog；驱动验证 DEVMODE，DPI 传入 Direct2D PrintControl |
| 光标徽标 | 原 WPF 绘图工具矢量图标；跟随指针、边缘翻转、避开动态输入；Select/平移/轮盘时隐藏 | CadToolIconResources 和原操作规则 |
| 枚举与主题 | 枚举描述生成静态资源键，切换语言时刷新；小图标继承官方模板；普通终端文字随主题 | 生成元数据和 Material 样式 |

## 仍存在的可见差异

- 核心控件已采用 Material.Avalonia，输入密度和页签排布已校正；Avalonia Material 与 WPF MaterialDesign3/MahApps 的所有细节仍不完全相同，官方 ColorPicker 继续使用 Fluent 后备。
- 原生 Dock.Avalonia 的组标题条、自动隐藏动画和窗口按钮排列与 AvalonDock 有差异，符合用户允许的差异范围。
- 驱动专有选项通过系统打印机设置窗口修改；通用打印选项已经内联。
- 消息确认、编辑表单和进度已改为 DialogHost 窗口内浮层；用户/文档设置保留单独设置窗口。
- 轮盘分页保留 Avalonia 版本已有能力；尚需多种 DPI、边缘位置和所有动作实机覆盖。
- 动态输入沿用相同构造线定位规则；光标工具徽标有路由输入验证，尚未逐个实机覆盖所有曲线/夹点编辑工具。
- 曲线编辑参数面板由 WPF XAML 生成：位置、内容、命令和自动化 ID 一致，但 WPF 的整段多段线/修剪角/旋转副本/保留源对象是 22px 图标开关，与工具名排在同一行；Avalonia 为带文字的复选框，确认/重选按钮纵向排列，面板更高。
- 编辑面板显示时，WPF 把右上角的 FPS 和块编辑提示移到底部；Avalonia 仍留在右上角（与左上角面板不重叠）。
- 视图详情在 Avalonia 是点击外部即关闭的 Flyout，也有与 WPF 相同的关闭按钮（CloseViewSettingsButton，2026-12-06 补上）；极轴角度和捕捉容差使用带范围的数字框，WPF 为失焦提交的文本框。
- 所有工具、IME、多 DPI、浮动窗口的完整视觉与交互矩阵尚未验证。

## 验证证据

最终包记录在 `avalonia-native-verification.json`；离屏截图、输入路由验证、桌面观察和未运行项按 EXE SHA256 记录在 `avalonia-ui-parity-verification.json`。早期候选的桌面检查不自动归属于新二进制。共享逻辑测试和离屏渲染结果也不替代这些桌面检查。

## 2026-10-09 UI 库接入

Material.Avalonia / DataGrid 3.19.0、DialogHost.Avalonia 0.12.3 已接入。详见 [源码审查和库比较](AVALONIA-UI-LIBRARIES.md)。按钮使用平面样式，输入框内部最小高度及边距同步收紧，页签靠左按内容排列；保存/冲突确认的取消结果、弹窗键盘隔离和进度会话销毁均有 NativeAOT 路由检查。


## 2026-10-10 停靠、画布与闪退修复

- 实际复现右键平移后的原生上下文菜单误开，菜单接管后续滚轮。右键按下即捕获，拖动开始时抑制指针菜单；松开释放捕获。输入回归要求真实平移已开始、结束无菜单、立即滚轮缩放有效，随后普通右键菜单仍可打开。
- 默认导航工具合并为左上页签，属性占左侧较大区域，底部集中命令/消息。空停靠槽位由原生布局隐藏，不占固定空白。文件菜单的“视图 → 重置 · 布局”可恢复默认分组并关闭浮动窗口，保留业务视图与活动图纸。
- Windows 事件日志确认旧 73F1 候选曾发生 InvalidateArrange on wrong LayoutManager；跨窗口视图转移改在布局完成后分阶段执行，先脱离并清空旧布局队列，再挂入新宿主。补充六轮失效布局的浮动/回贴靠和布局重置回归。
- 事件日志确认打印 NumericUpDown 的 decimal 无障碍通知导致 UnsupportedType 闪退。使用原 NumericUpDown 主题和行为，专用 peer 的范围值及变化通知转换为 double；保留 Windows 无障碍功能，并验证其操作到达驱动份数设置。
- 属性面板补齐标注重新关联/解除关联按钮，保留标注公共实体属性，只有无活动图纸时才显示创建/打开提示。只读文档禁用实体编辑，表单不因无关通知反复重建。
- 未处理异常现在记录到 %LOCALAPPDATA%/Direct2dCad/Avalonia/logs；隔离验证使用自己的 settings/logs。日志保留异常，未通过全局忽略异常掩盖闪退。

本次最终验证和桌面证据按新 EXE SHA256 记录在两个 verification JSON。早期 73F1、AB70 的观察及崩溃均保留原候选归属。
- 工具区域至少 240×140，画布至少 320px；横向侧栏贴靠合并为目标区域页签，上下分组继续使用原生 Dock 操作。侧栏按钮跟随实际工具归属。
- 整体侧栏边缘贴靠同样归入目标工具页签；回归同时检查所有可见工具区域及画布边界。用户已接受 Dock 与 WPF 不完全一致，最终交付采用这个较稳定的布局规则。
- 整组标题拖动直接通知布局结构变化；合并移动/贴靠通知并以 Normal 优先级更新全部工具的侧栏归属、布局比例及延迟宿主，避免繁忙渲染时低优先级回挂/尺寸更新长时间延后。

## 2026-10-10 键盘和工具栏操作继续对齐

- 新建、打开、保存的工具栏下拉改用原生 MenuFlyout/MenuItem。方向键 Down 打开并选中首项，Enter 执行后关闭，Escape 只关闭菜单，保留当前绘图步骤；不再使用执行后仍停留的普通按钮列表。
- Escape 的应用处理移到冒泡阶段，先交给输入控件和菜单。属性数值框的 Escape 丢弃无效文本并回到画布，不取消正在进行的绘图。
- 属性框 Enter 先验证，合法时回到画布；不再连带完成绘图。无效值保留焦点和错误提示，Ctrl+S、Ctrl+Shift+S、Ctrl+P 不继续保存或打印。普通文本框、按钮、列表等保留各自 Enter 操作，只有被动面板表面参与绘图确认。
- 浮动工具窗口沿用相同规则，回到画布时激活其主窗口。新增回归检查包含两点未完成多段线，要求属性 Enter 不生成该多段线。
- 文件/工具栏菜单补上文件快捷键提示，面板菜单与侧栏 tooltip 显示对应快捷键。
- 样条图标保留原 Path 在 Viewbox 中按几何测量的方式，修复错误的固定 32px 画布造成的放大和裁切。生成器同步修复，所有应用绑定继续编译生成。

这些新增项使用隔离设置进行路由回归；桌面检查、NativeAOT 和 GPU 结果分别记录在 verification JSON，不将前一个二进制的桌面结果归属新包。



## 2026-10-10 VS 风格停靠操作

- 修正“预览分割、松手却合并标签”的不一致：移除工厂改写，局部引导的中心合并标签，四方向执行原生分割。禁用整个工作区的外围停靠按钮，预览只覆盖当前目标面板。
- 保留 Dock 原生模板、命中测试和预览生命周期，只把白色位图引导换成 VS 蓝色矢量图。实际目标尺寸决定可见方向：工具最小 240×140，CAD 区域最小 320×240；中央合并将工具加入原生文档标签，保留不可关闭的 CAD 宿主，随时可切回图纸。
- 默认左侧文档/图层标签、右侧通高属性、底部命令行；其他工具从视图菜单或快捷键打开。删除重复的应用侧边图标栏，仅保留 Dock 原生自动隐藏标签。
- 布局版本升至 2；旧布局先备份到 dock-native.pre-vs.json，再采用新默认。版本 2 的用户布局仍恢复。“重置 · 布局”恢复固定默认并关闭浮动窗口，保持原图纸和业务视图。
- 此规则替代上文早期“横向贴靠强制合并标签”规则。最终二进制的自动与桌面验证范围，以两份 verification JSON 的当前 SHA256 为准。

- 浮动菜单的 Dock 现在可用并返回原面板；浮动整个标题组时仍保留主窗口目的区域。布局保存/恢复也保存浮动工具的返回位置，回停靠最后一个工具时关闭空浮动窗。
- 实机补充发现并修复自动隐藏预览固定按钮的递归风险，以及浮动返回留下空窗的问题。浮动身份以真实 Root.Windows 内容为准；稳定区域保护只作用于主窗口，浮动窗复制的 zone ID 不阻止关闭。新增原生预览 Pin 命令和未 Capture 的浮动返回回归。

本轮最终候选：`.artifacts/Direct2dCad-Avalonia-win-x64-ac6ebe566b23`，EXE SHA256 `BF7727F5AEF8EB13E8DA28153F19562A6ACA018847021FF69FBD0E2096739D90`。Release 编译 0 警告/0 错误；NativeAOT 57 项、Win32 38 项通过；GPU 20 帧，呈现 CPU 回读 0。相同哈希的桌面鼠标验证覆盖分割、合并、标签排序、自动隐藏/固定、浮动 Dock 返回及空窗关闭、菜单复位和活动图纸保留。物理跨屏拖动、DPI/IME 全矩阵未验证；NativeAOT 依赖分析警告仍保留。中间候选的失败及修复记录单独保留在 verification JSON，不作为当前通过证据。

## 2026-10-10 顶部标题栏与系统操作

主窗口把文件、置顶、明暗主题、语言和窗口按钮合并到一行 32px 标题栏，消除额外菜单行和顶部留空。使用 Avalonia 12 的 WindowDrawnDecorations 生命周期和非客户区角色；最大化按钮返回 Windows HTMAXBUTTON，支持系统贴靠布局。主窗口按钮由 Avalonia 绘制，设置、预览和浮动窗口使用完整 Windows 原生标题栏。工具面板仍拖内部标题或标签进行停靠，外层系统标题拖动浮动窗口。

最终 NativeAOT 包：`.artifacts/Direct2dCad-Avalonia-win-x64-32da2b2cd83c`，EXE SHA256 `4C2EFBFB21D6261633379B37393F86A3B8AD7C1D71A35451882B1413CCD7BDC4`。Release 0 警告/0 错误；NativeAOT 57 项、Win32 38 项通过；GPU 20 帧、呈现 CPU 回读 0。当前哈希的实机检查覆盖最大化悬停贴靠布局、最大化/还原、标题拖动、明暗切换、文件菜单/Escape、设置系统关闭、浮动窗口原生顶部和回停靠空窗关闭。截图和未运行范围见当前 verification JSON；此前完整 Dock、Office、打印桌面结果仍绑定历史哈希。依赖裁剪/AOT 警告继续保留。

## 2026-10-10 右键菜单和径向菜单修复

左上角使用 WPF 原应用图标，视图位于文件旁边。图纸标签和工具栏下拉支持右键菜单。文档管理、图纸恢复支持整行边缘和列表空白右键；点击行先选择该文档，列表空白使用当前选中项，无选中项时禁用单文档命令。

停靠菜单仅由面板标题、工具标签和标题箭头触发，内容区不再弹停靠操作。图层内容区提供设为当前、新增、删除、显示、锁定、冻结、上下移动和刷新，沿用现有命令及撤销路径；WPF 图层列表的行右键菜单提供同样的项目。画布在完成右键单击并释放捕获后直接打开编译绑定的原编辑菜单（当时 43 个命令；当前 66 个，数量由生成的 EditorContextMenu.SourceCommandCount 记录，NativeSmoke 逐项核对）；右键拖动仍平移，结束后仍可滚轮缩放。径向菜单改为主窗口内的透明矢量浮层，尺寸 248px，取消独立弹窗的白色矩形背景，保留中键释放执行、修饰键切换及翻页。

当前 NativeAOT 包：`.artifacts/Direct2dCad-Avalonia-win-x64-bbc627e301dd`，EXE SHA256 `5587D72924C54E7AD7F4A21F770C9BD043C05A584639E859FD2A34AADFC782CF`。Release 0 警告/0 错误；NativeAOT 自动回归 65 项、Win32 运行回归 38 项通过；GPU 20 帧、呈现 CPU 回读 0。当前二进制的原生 PE、报告和 ZIP 哈希一致。截图来自当前哈希的自动渲染，未对当前包重放实机鼠标操作、系统菜单/Snap Layouts或完整 DPI/IME 矩阵；旧桌面验收仍绑定历史哈希。依赖裁剪/AOT 分析警告保留。

## 2026-10-10 画布菜单可见性和弹出位置修复

用户实机反馈确认此前菜单仍不可见。事件日志定位到生成的 ContextMenu 派生类没有沿用基类主题，原生弹窗实际为 0×0；同时 Win32 的默认上下文识别器会提前将右键释放标记为 handled。现已修复主题键和已处理事件接收，生成器同步输出主题键。新增回归检查模板、实际宽高和可见菜单项，取代仅以 IsOpen 判断菜单成功显示。

用户随后确认菜单显示，但原菜单高 852 DIP，居中的 anchor/gravity 又使弹窗偏离点击点。现改为标准 Pointer 定位、32 DIP 行高和 12 DIP 字体，按主窗口可用高度及目标屏幕工作区限制到最多 560 DIP，超长内容使用 UI 库原模板滚动。回归包含点击位置与菜单屏幕坐标检查、画布右下角重复打开、handled 释放后的 capture 清理；右键拖动画布和后续滚轮缩放回归保留。

当前 NativeAOT 包：`.artifacts/Direct2dCad-Avalonia-win-x64-37edfefccb5e`，EXE SHA256 `5A7C4DA43EE2AFFF6593F243CDE6919B768779D3D9C5F2D28E19909500312B93`。NativeAOT 66 项、Win32 38 项通过；GPU 20 帧，呈现 CPU 回读 0。当前包截图来自该哈希的自动渲染；当前原生包已由用户实机确认画布中间和右下角的菜单位置正常、超长菜单能够滚动。Win32 PopupRoot 日志记录 7 次原生打开测量，附于包内 canvas-desktop-input.log；本次桌面验收仅覆盖画布菜单。依赖裁剪/AOT 分析警告保留；多屏 DPI/IME 全矩阵未运行。

## 2026-10-11 滚动条和属性面板紧凑化

修复菜单和打印窗口的滚动条在点击或悬停后变成宽灰块的问题。原库 ScrollViewer 的厚度样式使用的部件名称与模板不符，全局 RepeatButton 主题也会覆盖滚动条内部按钮。现将重复按钮主题限定于属性数值微调器，滚动条使用 BasedOn 继承 UI 库 MaterialModernScrollBar，命中区域固定 12 DIP，滑块保持 4–8 DIP；保留库的滚动、捕获和自动隐藏逻辑，没有自造控件模板。

25 种属性/临时属性表单对照当前 WPF 的布局收紧：编辑行约 28 DIP，减少行间距，Advanced/Appearance 等分组为透明背景、细分隔线、12 DIP 标题，移除厚卡片阴影；保留 WPF 的默认展开状态。数字微调按钮合并为 18 DIP 宽的上下箭头列。生成器与实际表单同步，编译绑定、图层选择、数值精度、验证、键盘编辑和撤销路径保留。

当前 NativeAOT 包：`.artifacts/Direct2dCad-Avalonia-win-x64-75dfbf159620`，EXE SHA256 `1D4D3851E967D9A19E3B1ED293E6A82818D61778ACC3B2A620AA502922F1C49C`。NativeAOT 69 项、Win32 38 项通过；GPU 20 帧，呈现 CPU 回读 0。新增实际菜单和打印 ScrollViewer 的悬停延迟、按下拖动、宽度及滚动偏移检查，并检查属性标题文字未被裁切。当前包图片来自该哈希的自动渲染；前一包的用户菜单位置确认保留为历史证据，用户已在当前 NativeAOT 窗口中确认菜单、打印预览的滚动条在悬停/按住时仍细窄，选中对象后的属性面板更简洁，本次反馈为“这几处都正常”。依赖裁剪/AOT 分析警告保留，多屏 DPI/IME 全矩阵未运行。

## 2026-10-11 下拉控件和菜单密度

全应用普通下拉框采用现有 UI 库的 outline 主题，透明背景、细边框、12 DIP 字体，字段约 28 DIP，状态栏约 24 DIP。颜色选择器保留库模板、颜色编辑弹窗与键盘/焦点行为，将实心紫色按钮换成中性细边框字段，显示所选颜色的色块和文字，并横向铺满可用空间；属性、状态详情、设置和打印等位置统一使用。使用静态转换器与 TemplateBinding，应用编译绑定保留。

文件、图层和其他命令菜单统一为 32 DIP 行高、12 DIP 字体，分隔线为 1 DIP、上下各 4 DIP，减少原有 48 DIP 项目和过大留白。新增实际 File/Layer 行高、图层菜单标题未裁切检查，保留图层右键选行、锁定与撤销回归。颜色选择器明暗主题预览、真实弹窗可见尺寸、Escape、普通列表 Alt+Down/Down/Enter 和禁用行为均通过。

当前 NativeAOT 包：`.artifacts/Direct2dCad-Avalonia-win-x64-d8c0c6771c10`，EXE SHA256 `BA7D7323EE6F5581531ADC024A8750D1440C3EF396B203C7FE77CA9E9DEADBF0`。Release 编译 0 警告/0 错误；NativeAOT 70 项、Win32 38 项通过；GPU 20 帧，呈现 CPU 回读 0。图片来自当前哈希的自动渲染；本轮颜色和菜单密度的实机外观尚待用户反馈，此前滚动条/属性面板反馈保留为历史哈希证据。NativeAOT 依赖裁剪/AOT 分析警告继续保留，多屏 DPI/IME 全矩阵未运行。

## 2026-10-11 Explicit 颜色来源和中文显示

用户确认上一包的菜单和下拉样式大小合适，同时报告 Color source 无法选中 Explicit。真实停靠属性面板的鼠标回归复现选中后又回到 ByLayer：命令触发属性刷新，重建选项集合使选择控件同步回写旧值。现保留不变选项的对象身份，且将集合变更通知也放在刷新保护期间，避免刷新产生额外业务修改。鼠标和键盘选择 Explicit、颜色字段启用、编译绑定颜色编辑以及分别撤销颜色和来源均通过。

中文资源文字未损坏；Windows 字体管理明确采用 Microsoft YaHei UI，并配置 YaHei UI、Yu Gothic UI 字体回退。回归检查截图中缺字的视图、语言、图层、删除/复制/剪切选中实体等实际排版字形没有 missing glyph，并保存中文菜单截图。保存提示的 Discard 改用已有 DontSave（不保存）资源，按钮结果仍为 Discard；补齐网格间距、布局、正在加载、覆盖和窗口置顶的中英日资源。切换语言同步刷新状态工具名，模型空间标签和 Paper/Model 按钮翻译只作用于展示，不修改用户图纸/布局名称。

当前 NativeAOT 包：`.artifacts/Direct2dCad-Avalonia-win-x64-8746a41a03f8`，EXE SHA256 `56A0D4E1B125F3C5068AAA4EE38CAC66B76551E3AD0BE0FDE8D2D2621E2CDEDD`。Release 编译 0 警告/0 错误；NativeAOT 72 项、Win32 38 项、属性刷新测试 13 项通过；GPU 20 帧，呈现 CPU 回读 0。图片来自当前哈希的自动渲染；用户已在当前中文版 NativeAOT 窗口实机确认 Explicit 可以选择并修改颜色，右键菜单中文显示和未保存图纸的“不保存”按钮正常，反馈为“这几处都正常”。上一包的外观接受和随后发现的问题均保留为历史哈希证据。NativeAOT 依赖裁剪/AOT 分析警告继续保留，多屏 DPI/IME 全矩阵未运行。

## 2026-10-11 NuGet / C# Windows interop

按用户要求，OLE 和矢量打印改用 Microsoft.Windows.CsWin32 0.3.333 的生成接口与纯 C# 实现。新增 Direct2dCad.Windows.Interop 项目，禁止运行时封送，使用 ComWrappers 管理 COM 身份和引用；没有自写 C++ 源码、编译脚本或 Direct2dCad.Ole.Native.dll。NativeAOT 和编译绑定保持启用；NativeAOT 本身仍需要 Windows SDK/MSVC 链接器。

当前包：`.artifacts/Direct2dCad-Avalonia-win-x64-15c721f8a6ce`；EXE SHA256 `3A8AF1B86FC0B6DF08EF63FF38E17C6B71E8DBCFB67F4B2DC9D97A296A6F59BE`。Release 0 警告/0 错误，managed 75 项、NativeAOT 76 项、Win32 41 项通过。OLE 静态对象的实际存储/加载/绘制、CAD 保存重载后的封装字节一致性、原生 COM 回调共享身份/通知/异常/释放后防护均通过。Direct2D XPS 保留矢量路径与文字 glyph；真实已安装驱动的 Unicode DEVMODE 转为 PrintTicket XML 并保留份数，未提交打印任务。GPU 导入 20 帧、呈现 CPU 回读 0，ZIP 与目录校验通过。

旧 Office 编辑回写和真实 PDF 打印的实机证据保留原哈希归属，不作为本轮 C# 迁移实机验收。当前包的真实 Office 剪贴板嵌入、双击编辑回写及物理/PDF 打印尚未重新人工验证。新截图来自当前哈希的自动渲染，NativeAOT 依赖裁剪/AOT 分析警告保留在发布日志中；多屏 DPI/IME 全矩阵未运行。

## 2026-10-11 退出确认和无边框浮动 Dock

WPF 主窗口先调用 ShowExitConfirmation，再检查未保存图纸；Avalonia 此前只检查未保存内容，因此空白或无修改时直接退出。现补齐同样顺序：关闭主窗口始终先确认退出，再处理保存、不保存或取消。连续关闭复用一个待处理任务；取消/Escape 保留程序并允许重试；退出流程异常显示通知并保留窗口。

按用户截图要求，浮动 Dock 小窗口删除外层 Windows 系统边框和标题栏，仅保留 Dock 库自己的标题、最大化/还原、关闭和回停靠功能。通过 ToolChromeControlsWholeWindow 让标题控制整个浮动窗，4 DIP 客户区边缘保留边/角缩放手柄及方向光标。单工具、多页签组和保存布局恢复均使用无边框配置；主窗口、设置和打印预览仍采用各自原有标题栏。

当前包：`.artifacts/Direct2dCad-Avalonia-win-x64-53b8bf9d90ee`；EXE SHA256 `979AF9698509A9F0220E00F5942E936FC30B7DD957C2BCADCB41DF2FF856F240`。Release 0 警告/0 错误，managed 82 项、NativeAOT 83 项、Win32 48 项通过。关闭空白窗口、重复关闭、取消/重试、确认后的未保存列表、取消保留几何、不保存不改磁盘、保存圆后实际关闭主窗口均通过。浮动标题最大化/还原、边缘光标、关闭只隐藏工具并去除空宿主、重开和原有回停靠/恢复回归通过。GPU 导入 20 帧、呈现 CPU 回读 0，ZIP 校验通过。

新增截图 exit-confirmation.png、exit-unsaved.png、dock-floating-borderless.png 来自当前哈希自动渲染。当前包的物理拖动、边角缩放、跨屏回停靠和退出按钮人工反馈待确认；旧实机反馈保留历史哈希。CsWin32/C# OLE 和矢量打印迁移保持，真实 Office 编辑及提交打印任务未重新实机验证，NativeAOT 依赖分析警告仍保留于发布日志。

## 2026-10-11 滚轮菜单修饰键松开立即刷新

用户已在 `979AF9698509A9F0220E00F5942E936FC30B7DD957C2BCADCB41DF2FF856F240` 候选确认退出弹窗、无边框浮动窗的拖动/边角缩放/回停靠两处均正常，反馈“两处都正常”；此项验收保留旧哈希归属。随后报告 Ctrl/Shift/Alt 松开后，要移动光标才切回滚轮菜单。

新增回归先复现 handled 且仍含 Control 标记的 LeftCtrl KeyUp 未切回默认配置，失败报告保存在 `.artifacts/avalonia-radial-modifiers/reproduced-managed.json`。画布现于实际所属 TopLevel 的隧道路由监听按下/松开，接收已处理事件；按松开键清除对应修饰标记，同时保留仍按住的另一侧键，维持 Shift > Ctrl > Alt 优先级。修饰键变化直接重画菜单并保留静止指针所在扇区；活动滚轮手势屏蔽主窗口快捷键，Escape 释放捕获；窗口失活和画布脱离清理状态与事件订阅。

当前本地包：`.artifacts/Direct2dCad-Avalonia-win-x64-e33ea77fcd1b`；EXE SHA256 `473C14D8F93B592B61E01FD70F8FF7BB3FDF2DA7D61E2EA1F845DA86E3240999`。Release 0 警告/0 错误，managed 85 项、NativeAOT 86 项、Win32 48 项通过；锁定依赖恢复通过。左右 Ctrl/Shift/Alt 六个键的实际 248 DIP 菜单像素在按下后改变、松开后与基线完全相同，期间没有发送鼠标移动。组合键回退、另一侧 Shift 仍按住、快捷键隔离和 Escape 后重开通过。GPU 导入 20 帧、呈现 CPU 回读 0；新增 radial-control-stationary.png 和 radial-released-stationary.png 均来自当前哈希。

当前包真实静止鼠标按键验收待反馈，多屏 DPI/IME/失焦矩阵未覆盖。NativeAOT 依赖分析警告仍保留于发布日志；Office 编辑、实际打印和新 MSI 安装未重新实机验证。本轮只生成本地候选，没有提交/推送或上传 GitHub。

## 2026-10-11 输入与 Dock 补充检查

确认并修复三类问题：动态输入在其他面板松开 Enter 后，下一次 Enter 被旧状态拦截；菜单关闭后持续按住 Escape，会继续取消未完成绘图；Dock 布局 JSON 空值造成启动 NullReferenceException。失败回归保存在 `.artifacts/avalonia-interaction-audit/reproduced-managed.json`，旧 NativeAOT `473C14D8F93B592B61E01FD70F8FF7BB3FDF2DA7D61E2EA1F845DA86E3240999` 在隔离 Layout=null 配置下退出码为 1，产生 1 份异常日志。

确认/取消按键改为跟踪完整逻辑输入路由，包括 Avalonia 12 的 TopLevelHost/Popup，接收已处理的松键事件；控件切换焦点后仍正确抑制重复 Enter/Escape，窗口失活清理记录。普通多行输入保留换行重复。Dock 先验证全部持久化节点、空值、ID、枚举和窗口边界，再修改当前布局；无效数据回退默认布局。

本地 NativeAOT 候选 EXE SHA256：`F73B7D6167CF208FDB3898ED221E19AC7098F0748B1E06FA2F48353B7F3FB0DB`。managed 89 项、NativeAOT 90 项、Win32 48 项通过；Release managed 编译 0 警告/0 错误，锁定依赖恢复和发布通过。新的 Win32 验证从相同 Layout=null 配置启动，回退默认布局并完成回归，退出码 0、无异常日志。GPU 导入 20 帧、呈现 CPU 回读 0。本次未操作桌面鼠标/键盘，未关闭旧窗口；真实键盘/IME/多屏 DPI 矩阵、Office 编辑、实际打印和 MSI 安装尚未重新实机验收。依赖 AOT/裁剪分析警告保留在发布日志；没有提交、推送或上传。

## 2026-10-11 统一工具栏与滚轮菜单图标

用户确认问题是大小、粗细和样式不统一。生成器现将实际图形边界归一化到 24 单位画布，最大图形尺寸 20 单位，主描边 1.65 单位并使用圆角；辅助构造线保持较细且可见。圆、椭圆、圆弧等不再随空白的 512 单位画布缩小。选择、矩形、文字、原点、撤销/重做、剪贴板、删除、保存、创建块、插入图片和设置等使用相近的描边图标；主选择按钮图标从 50 缩至 32 像素。工具栏、滚轮菜单、画布右键菜单和光标徽标共用生成结果。生成时保留圆弧/Bezier 曲线，运行时没有 WPF/反射依赖或新 C++ 代码；工具栏和菜单的命令绑定保持原样（当时记录为 103 个工具栏和 48 个菜单绑定；2026-12-02 的生成结果为 Ribbon 67 个、画布右键菜单 66 个命令绑定）。

当前本地 EXE SHA256：`F40E22F3F09ED09BA08EC95F267EE2CBA73588502347BE430BE54970B7C3CA28`。Release managed 编译 0 警告/0 错误；managed 89 项、NativeAOT 90 项、Win32 48 项通过，GPU 导入 20 帧、呈现 CPU 回读 0。drawing-icons-light.png、drawing-icons-dark.png 和 radial-icon-atlas.png 来自当前 NativeAOT，已检查实际工具栏与全部滚轮图标；静止鼠标修饰键切换和前轮 Enter/Escape/Dock 回归仍通过。依赖 AOT/裁剪分析警告保留；用户已在当前候选窗口确认图标大小、粗细和样式“已统一，合适”，多屏 DPI/IME、Office 和实际打印未重新实机覆盖。ZIP/MSI 仅本地更新，没有提交/推送/上传。

同一 EXE 的首次 NativeAOT 回归未找到浮动 Dock 的关闭控件；没有修改代码、重新编译或放宽检查，重跑后全部通过。初次失败记录保存在 .artifacts/avalonia-icon-consistency/native-first-failure.json，原因尚未完全证实。

## 2026-12-02 曲线编辑面板与状态栏自动化 ID

- 偏移、修剪、圆角等曲线编辑工具的参数面板此前在 Avalonia 同时有两份：画布左上角一份，属性面板在曲线编辑工具下又托管一份，EditStepPrompt、EditFeedback 等自动化 ID 随之重复。现与 WPF CadDocumentView 一致，只在画布上显示；属性面板只保留标注参数，与 WPF EntityPropertiesToolboxView 相同。
- WPF 面板的按钮和开关点击后把键盘焦点交回画布（RequestCanvasFocus → cadCanvas.Focus）。Avalonia 生成的按钮此前保留焦点：点击确认后再按 Enter 会再次点击该按钮，M、Backspace 等单键画布快捷键也到不了画布。现由画布宿主接收面板内冒泡的 Click 并聚焦画布；Click 先于按钮命令触发，命令照常执行。
- 生成器沿用 WPF 命令按钮和视图根元素的自动化 ID（EditAdvanceButton、EditReselectButton、EditParametersSurface、AnnotationParametersSurface、CommonEntityProperties、MainRibbon）。状态栏补齐 MainStatusBarSurface、CurrentToolStatusText、ShowDrawingAssistantButton；视图详情补齐 StatusViewSettingsPanel、PolarAngleInput、SnapToleranceInput、8 个捕捉开关、OriginMarkerSelector、SnapMarkerSelector、BackgroundColorPicker，数字框、下拉框和颜色选择器同时带无障碍名称。AvaloniaParityReviewTests 比对 WPF MainStatusBarView 与 CadEditParametersView 的全部自动化 ID，缺任一项即失败；Flyout 没有对应的关闭按钮，单独列为例外。
- NativeSmoke 新增三项：Offset 工具下整个主窗口只有一个可见编辑面板且位于画布内，相关 ID 各出现一次；真实路由点击“重选”后命令执行且焦点回到画布；状态栏和视图详情的 WPF ID 各出现一次。临时恢复旧代码时，前两项分别报告编辑面板显示 2 次、焦点停留在 Button。
- Debug 无头自测（--smoke-test-headless，隔离设置目录）102 项通过，Failure 为 null。本轮未运行 NativeAOT 发布、Win32 窗口自测或桌面实机检查。
