# Direct2dCad External Commercial SaaS Web CAD & AI CAD Suite

`Direct2dCad` 除 Windows 桌面端（WPF / Avalonia）与 Avalonia WebAssembly 客户端外，内置了一套面向外部多租户商业化场景的 **零 WASM 秒开 Web CAD SaaS 平台**（`web/` + `Direct2dCad.Server`）：

- **前端（`web/`）**：React 19 + TypeScript + Vite + 原生 HiDPI HTML5 Canvas 2D CAD 引擎（gzip 总包约 `166 KB`，首屏毫秒级加载、零 WASM 下载）。
- **后端（`Direct2dCad.Server`）**：ASP.NET Core 11 + EF Core（SQLite / PostgreSQL 自动平滑迁移）+ 原生 `Direct2dCad.Db` / `Direct2dCad.IO` / `Direct2dCad.Rendering.Skia` 无头几何与渲染桥接 + SignalR 实时协同 + 多模型 AI CAD 引擎。

---

## 1. 核心架构一览

```text
Browser (React 19 + TS + HTML5 Canvas 2D CAD Engine)
  ├── Drafting & Modify Engine (web/src/engine/cadEngine.ts, cadTransforms.ts, cadGeometryOps.ts)
  ├── Dynamic Input HUD (F12) + 35+ Command Autocomplete & F2 Log + Context-Aware Right-Click Menu
  ├── Full Layer Properties Manager (LA) + Block Library (B/IN) + Multi-Select Batch Inspector
  ├── AI CAD Copilot Panel (Chat + Vision Sketch Upload + DRC Audit + BOM & Hole Schedule)
  └── Real-Time WebSocket Client (SignalR Presence, Live Cursors, Locks, ScenePatch Deltas)
           │
           ▼  HTTPS / REST API + WebSocket (/hubs/collaboration)
Direct2dCad.Server (ASP.NET Core 11)
  ├── Multi-Tenant Auth & Governance (JWT + Refresh Rotation, Sessions, API Keys, RBAC, Audit Logs)
  ├── Commercial SaaS Ops (Plans/Quotas, Billing Checkout + Stripe HMAC Webhook, 30-Day Recycle Bin, SMTP Reset Password)
  ├── Native CAD Scene Bridge (ServerCadSceneService: .d2cad <-> JSON, Splines, Hatch/Solid Fills, Rotated Shapes, DXF/PDF/SVG/PNG)
  └── AI CAD Suite (CadAiCopilotService: OpenAI-Compatible Multi-Round Tool Calling + Vision + Built-in Zero-Key Parametric Engine + DRC + BOM)
```

---

## 2. 本地快速启动与开发

### 2.1 一键构建并启动（推荐）

```powershell
# 1. 构建 React + TypeScript 前端（输出到 web/dist，Server 自动托管）
Push-Location web
npm.cmd install
npm.cmd run build
Pop-Location

# 2. 启动云端后端 + 前端门户（自动初始化数据库并在本地提供默认演示账号）
dotnet run --project Direct2dCad.Server/Direct2dCad.Server.csproj --urls http://127.0.0.1:5280
```

浏览器打开 `http://127.0.0.1:5280`：
- 本地开发模式下默认开启演示账号种子，登录页可直接一键试用 **`demo@direct2dcad.local` / `demo1234`**（含预置 `Sample-Flange-DN50` 法兰示例图纸），或直接免费注册新账号。
- 若存在旧版 Phase-0 SQLite 数据库，`CloudDatabaseInitializer` 启动时自动幂等补齐新列与新表，无需手动删库。

### 2.2 前端热更新开发模式

1. 终端 1 启动后端：`dotnet run --project Direct2dCad.Server/Direct2dCad.Server.csproj --urls http://127.0.0.1:5280`
2. 终端 2 启动 Vite：`Push-Location web; npm.cmd run dev; Pop-Location`（访问 `http://127.0.0.1:5173`，自动代理 `/api`、`/hubs`、`/healthz`、`/readyz`）。

---

## 3. Web Pro CAD 绘图、编辑与快捷键速查

### 3.1 快捷键与精确辅助模式

| 快捷键 | 功能说明 |
| --- | --- |
| `F12` / `DYN` | 开关画布跟随 **动态输入 HUD**（支持 `X/Y`、极坐标 `长度 <Tab> 角度`、矩形 `宽 <Tab> 高`、半径、旋转角、缩放倍数、偏移距离直接键入并 `Enter` 提交） |
| `F10` / `POLAR` | 开关 **极轴追踪**（默认 `30°` 步进，命中角度时自动吸附并绘制绿色虚线追踪射线） |
| `F8` / `ORTHO` | 开关正交锁定（或拖动时按住 `Shift` 临时正交） |
| `F3` / `OSNAP` | 开关对象捕捉（支持端点、中点、圆心、象限点、**交点**、**垂足**、网格捕捉，右下角弹出单独开关） |
| `F7` / `GRID` | 开关背景工程网格 |
| `F2` | 展开 / 收起命令行历史记录抽屉 |
| `Ctrl+C` / `Ctrl+X` / `Ctrl+V` | 复制 / 剪切 / 粘贴选中图元（基于 `localStorage` 支持跨图纸粘贴） |
| `Ctrl+Z` / `Ctrl+Y` | 撤销 / 重做（AI 批量生成与 DRC 自动修复均为单步原子撤销） |
| `Ctrl+D` / `Ctrl+A` / `Ctrl+S` | 快速克隆 / 全选可见图元 / 保存新云端版本 |
| 右键画布 | 打开 **上下文智能右键菜单**（绘图态：确认/闭合/撤销上一点/取消；选中态：变换/复制剪切/建块/置顶置底/分解合并/隔离图层；空白态：重复上次命令/快捷绘图/粘贴/图层管理/图块库/AI 助手/审图批注） |
| 鼠标中键 / `Space`+左键 / 滚轮 | 画布平移与光标中心无级缩放（移动端支持单指平移 + 双指捏合缩放） |

### 3.2 内置 CAD 命令（命令行自动补全，支持中/英/日提示）

| 类别 | 命令与别名 | 说明 |
| --- | --- | --- |
| **基础绘图** | `LINE (L)`, `POLYLINE (PL/P)`, `SPLINE (SPL)`, `RECTANGLE (REC/R)`, `CIRCLE (C)`, `ARC (A)`, `ELLIPSE (EL/E)`, `POLYGON (POL)` | 支持绝对坐标 `100,50`、相对坐标 `@50,0`、极坐标 `@80<45` 与多段线/样条 `C` 闭合 |
| **填充与文字** | `HATCH (H)`, `TEXT (T/DT)` | 5 种填充（`solid` / `diagonal` / `cross` / `horizontal` / `vertical`），文字支持旋转角度编辑 |
| **标注与测算** | `DIMENSION (D/DLI/DAL)`, `DIMRADIUS (DRA)`, `DIMDIAMETER (DDI)`, `DIMANGULAR (DAN)`, `MEASURE (DI/I)`, `AREA (AA)` | 线性/对齐/半径/直径/角度标注，非破坏性测距与多点面积/周长实时计算 |
| **修改与阵列** | `MOVE (M)`, `COPY (CO/CP)`, `ROTATE (RO)`, `MIRROR (MI)`, `OFFSET (O)`, `SCALE (SC)`, `TRIM (TR)`, `EXTEND (EX)`, `FILLET (F)`, `CHAMFER (CHA)`, `ARRAY (AR)`, `EXPLODE (X)`, `JOIN (J)`, `MATCHPROP (MA)` | 完整修改工具链（矩形/环形阵列、圆角 `R <值>`、倒角 `D <值>`、控制点夹点拖拽） |
| **图层与图块** | `LAYER (LA)`, `LAYISO (LI)`, `LAYUNISO (LU)`, `BLOCK (B)`, `INSERT (IN)` | 图层特性管理器（新建、双击重命名、显隐、冻结、锁定、改色、线宽、隔离/恢复、迁移图元）与可复用图块库 |
| **协作与 AI** | `COMMENT (CM)`, `AI (COPILOT)`, `FIT (Z/ZE)`, `UNDO (U)`, `REDO`, `SELECTALL (ALL)` | 画布坐标批注图钉与 AI 绘图/审图/BOM 面板 |

---

## 4. AI CAD 套件使用与接入说明

在编辑器右侧切换到 **AI 助手**（或在命令行输入 `AI`）：

1. **AI 绘图（Copilot + Vision）**：
   - 无需配置 API Key 即可使用内置参数化 CAD 引擎（示例：`画一个外径 120 中心孔 44 节圆 85 的 6 孔法兰`、`画一块 180×110 的安装底板，四角带 4 个 10mm 螺栓孔`）。
   - 点击输入框左侧图片图标上传手绘草图或工程截图，接入支持视觉的模型（如 Gemini 2.5 Flash / GPT-4o / Qwen-VL）后自动识别并生成可编辑 2D CAD 矢量图元。
2. **DRC 审图（Design Rule Check）**：
   - 一键扫描极短碎线（`< 0.5 mm`）、重叠几何、近似未闭合轮廓、过小文字、缺标注与单图层混绘，输出 0–100 规范评分。
   - 每条缺陷支持点击 `(X, Y)` 定位居中、**转为审图批注图钉**（同步给团队成员）或 **一键自动修复**。
3. **BOM 工程量与孔表（Quantity Take-Off）**：
   - 自动汇总外包络宽高、总路径长度、闭合总面积、分图层统计与圆孔直径分组清单（Hole Schedule），一键导出 **CSV** 或 **Markdown**。
4. **BYOK 模型接入与配额治理**：
   - 工作空间 Owner 在控制台左侧 **AI 模型设置** 可切换供应商预设：
     - `builtin`（默认零密钥参数化引擎）
     - `gemini`（`https://generativelanguage.googleapis.com/v1beta/openai` / `gemini-2.5-flash`）
     - `openai`（`https://api.openai.com/v1` / `gpt-4o-mini` 或 `gpt-4.1`）
     - `deepseek`（`https://api.deepseek.com/v1` / `deepseek-chat`）
     - `qwen`（`https://dashscope.aliyuncs.com/compatible-mode/v1` / `qwen-plus`）
     - `ollama`（`http://127.0.0.1:11434/v1`） / `lmstudio`（`http://127.0.0.1:1234/v1`）
   - 默认每日 AI 额度：Free `30/day`、Pro `300/day`、Team `2,000/day`、Enterprise `50,000/day`（可通过环境变量覆盖）。

---

## 5. 商业 SaaS 运维配置项（`CadCloud:*`）

| 配置键 / 环境变量 | 默认值 | 用途说明 |
| --- | --- | --- |
| `CadCloud__DatabaseProvider` | `Sqlite` | 可选 `Sqlite` 或 `PostgreSQL` |
| `CadCloud__BlobStorageProvider` | `Local` | 可选 `Local` 或 `S3`（AWS S3 / MinIO / Cloudflare R2，内置零依赖 SigV4） |
| `CadCloud__SeedDemoAccount` | `false`（开发配置 `true`） | 生产环境请保持 `false` |
| `CadCloud__RecycleBinRetentionDays` | `30` | 软删除图纸在回收站的保留天数 |
| `CadCloud__SmtpHost` / `SmtpPort` / `SmtpUsername` / `SmtpPassword` / `SmtpFromAddress` | 未配置 | 配置后发送真实找回密码邮件；未配置时自动降级为开发模式安全 Dev Outbox 令牌 |
| `CadCloud__StripeWebhookSecret` | 未配置 | 配置后 `/api/v1/billing/webhook` 强制校验 `Stripe-Signature` HMAC-SHA256 签名；未配置时启用本地模拟结账 |
| `CadCloud__DefaultAiProvider` / `DefaultAiEndpoint` / `DefaultAiModel` / `DefaultAiApiKey` | `builtin` | 平台级托管 AI 默认配置（可被工作空间 BYOK 覆盖） |
| `CadCloud__FreeDailyAiLimit` / `ProDailyAiLimit` / `TeamDailyAiLimit` / `EnterpriseDailyAiLimit` | `30` / `300` / `2000` / `50000` | 各套餐每日 AI 调用配额上限 |

---

## 6. 核心新增 API 与实时事件

- **账号与密码找回**：`POST /api/v1/auth/forgot-password`、`POST /api/v1/auth/reset-password`
- **回收站生命周期**：`DELETE /api/v1/workspaces/{wsId}/drawings/{id}`（软删除）、`GET .../drawings/trash`、`POST .../drawings/{id}/restore-trash`、`DELETE .../drawings/{id}/permanent`
- **商业订阅与账单**：`POST /api/v1/workspaces/{wsId}/billing/checkout`、`GET .../billing/events`、`POST /api/v1/billing/webhook`
- **AI CAD 套件**：`GET|PUT /api/v1/workspaces/{wsId}/ai/settings`、`POST .../drawings/{id}/ai/chat`、`POST .../drawings/{id}/ai/audit`、`POST .../drawings/{id}/ai/bom`
- **SignalR 实时协同（`/hubs/collaboration`）**：在线成员（`PresenceChanged`）、实时光标（`UpdateCursor`）、签出锁（`LockChanged`）、保存版本（`DrawingChanged`）、图元级增量同步（`BroadcastScenePatch` / `ScenePatch`）。

---

## 7. 自动化测试覆盖

- **服务端集成测试（`Direct2dCad.Server.Tests`，27 项）**：覆盖认证与令牌轮换、找回密码令牌生命周期、多租户隔离与 RBAC、回收站软删/恢复/配额/彻底清除、结账与 Stripe HMAC-SHA256 签名 Webhook（含重放幂等）、AI 参数化绘图/DRC/BOM/BYOK/每日配额、原生 `.d2cad` 样条/剖面填充/旋转几何往返保真、DXF 块展开、S3 SigV4、旧库自动升级与默认演示账号初始化。
- **浏览器 Playwright 端到端测试（`Direct2dCad.Browser.E2E.Tests`，`SaasWebE2ETests` 4 项）**：全链路验证注册登录、HTML5 绘图/修改/夹点编辑、动态输入 `F12`、命令自动补全与日志、右键菜单、图层管理器、AI Copilot 绘图 + DRC 批注修复 + BOM 孔表、图案填充/剪贴板/多选批量编辑/图块库、公开与密码分享外链 + `?embed=1` 嵌入、工作空间重命名、BYOK AI 设置、结账账单、回收站恢复与找回密码全流程。
