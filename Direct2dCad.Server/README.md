# Direct2dCad.Server — External Commercial Multi-Tenant Web CAD & AI Backend

`Direct2dCad.Server` is the ASP.NET Core 11 backend powering the **External Commercial SaaS Web CAD Portal** (`web/` — React 19 + TypeScript + HTML5 Canvas), as well as the optional **Avalonia WebAssembly** (`Direct2dCad.Browser`) and **Desktop** (`Direct2dCad.Avalonia`) clients.
It supports both **zero-config personal/intranet deployment (SQLite + local blob storage)** and **commercial multi-tenant SaaS deployment (PostgreSQL + S3/MinIO/R2 + JWT + SignalR + Skia headless rendering + AI CAD Suite)**.

For the complete architecture, Pro CAD shortcut/command guide, AI Copilot setup, and API reference, see [docs/WEB-SAAS-AND-AI-CAD.md](../docs/WEB-SAAS-AND-AI-CAD.md).

## Features

- **Multi-Tenant Auth, Password Recovery, Sessions & RBAC**: PBKDF2-SHA256 password hashing, JWT Bearer auth + Refresh Token rotation & replay detection, active session revocation, **Forgot / Reset Password** with configurable SMTP (`CloudEmailSender`, automatic dev outbox fallback when SMTP is unconfigured), workspace-scoped `X-Api-Key` (`d2dc_...`) keys, personal & team workspaces with `Owner` / `Editor` / `Viewer` roles, workspace rename, and email invitations.
- **Commercial Plans, Billing Checkout & Webhooks**: Built-in `Free` / `Pro` / `Team` / `Enterprise` tier limits (drawings, storage, members, share links, and daily AI requests), checkout session creation (`/billing/checkout`), invoice/billing history (`/billing/events`), Stripe-compatible HMAC-SHA256 verified webhooks (`/billing/webhook`), and security audit logs.
- **Versioned Drawings, 30-Day Recycle Bin & Review Comments**: Content-addressed SHA-256 blob storage (local filesystem or zero-dependency S3 / MinIO / Cloudflare R2 SigV4), immutable revision history, one-click restore, rename/duplicate, optimistic concurrency (`409 Conflict`), **30-day soft-delete Recycle Bin** with EF Core global query filters (`/trash`, `/restore-trash`, `/permanent`), and world-pinned `(X, Y)` CAD review comments.
- **Native `.d2cad` Scene Bridge**: Full round-trip fidelity between HTML5 Canvas JSON and native `Direct2dCad.Db` documents — preserving smooth `CadSpline`, solid & hatched `CadFillStyle` (`solid`/`diagonal`/`cross`/`horizontal`/`vertical`), rotated rectangles/ellipses, desktop `CadImage` objects, `ZIndex` draw order, and DXF block expansion.
- **Commercial AI CAD Suite**:
  - **AI CAD Copilot (`/ai/chat`)**: Multi-provider OpenAI-compatible multi-round Tool Calling (Gemini / OpenAI / DeepSeek / Qwen / Ollama / LM Studio) + **Vision sketch-to-CAD** + **built-in zero-key parametric CAD engine** (flanges, mounting plates, polygons, annotations) with atomic single-step `Ctrl+Z` undo.
  - **AI DRC Audit (`/ai/audit`)**: Detects micro-segments, overlapping duplicates, near-closed contours, undersized text, missing dimensions, and single-layer warnings with `(X, Y)` focus, pin-to-comment, and one-click auto-fix.
  - **AI Engineering BOM & Hole Schedule (`/ai/bom`)**: Computes envelope size, per-layer total length & closed area, grouped circular hole schedule (`Ø ... × N`), and CSV / Markdown exports.
  - **Workspace BYOK Settings (`/ai/settings`)**: Per-workspace provider/endpoint/model/API-key configuration (masked key storage) and per-plan daily AI quota metering.
- **Public / Password-Protected Share Links & Iframe Embedding**: Share drawings externally via `/s/{token}` (with optional password, expiry, export toggle, read-only pinned comments, and `?embed=1` compact iframe mode).
- **Checkout Locks & Real-Time Collaboration (`/hubs/collaboration`)**: Expiring editing leases (`423 Locked`) and SignalR presence, live cursor, lock, revision, and entity-level `ScenePatch` delta broadcasts.
- **Headless Server-Side CAD Rendering & OpenAPI**:
  - `GET /api/v1/openapi.json` — OpenAPI 3.1.0 schema.
  - `GET /readyz` — Readiness probe validating database, blob storage, and CAD engine.
  - `GET /api/v1/workspaces/{wsId}/drawings/{id}/thumbnail` — ETag-cached PNG thumbnails rendered with `Direct2dCad.Rendering.Skia`.
  - `GET /api/v1/workspaces/{wsId}/drawings/{id}/export/{d2cad|pdf|svg|dxf|png}` — cross-platform vector PDF/SVG/DXF and raster PNG exports.
  - `POST /api/v1/workspaces/{wsId}/drawings/import-dxf` — server-side DXF import straight into a cloud drawing.
- **All-in-One Static Web Hosting & Automatic Schema Upgrade**: Serves the React + TypeScript SaaS SPA (`web/dist`) from the same origin and idempotently upgrades legacy SQLite/PostgreSQL schemas on boot (`CloudDatabaseInitializer`).

## Quick Start — External SaaS Web CAD (React + TypeScript + HTML5 Canvas)

```powershell
# 1. Build the React + TypeScript SaaS frontend (zero WASM, ~166 KB gzip total)
Push-Location web
npm.cmd install
npm.cmd run build
Pop-Location

# 2. Start Direct2dCad.Server (automatically serves web/dist + Cloud API + SignalR on http://127.0.0.1:5280)
dotnet run --project Direct2dCad.Server/Direct2dCad.Server.csproj --urls http://127.0.0.1:5280
```

For hot-reload frontend development, run `Direct2dCad.Server` on `http://127.0.0.1:5280` and `npm run dev` in `web/` (Vite dev server at `http://127.0.0.1:5173` proxies `/api`, `/hubs`, `/healthz`, `/readyz` automatically).

In local Development mode, a demo account (`demo@direct2dcad.local` / `demo1234`) with a preloaded `Sample-Flange-DN50` drawing is seeded automatically for one-click sign-in. Set `CadCloud__SeedDemoAccount=false` in production.

## Quick Start — Avalonia WebAssembly Client (Optional Desktop-Parity Mode)

```powershell
# 1. Start Cloud API server (default http://127.0.0.1:5290, SQLite in Direct2dCad.Server/data/)
dotnet run --project Direct2dCad.Server/Direct2dCad.Server.csproj

# 2. In a second terminal, start WebAssembly CAD client (http://127.0.0.1:5280)
dotnet run --project Direct2dCad.Browser/Direct2dCad.Browser.csproj --urls http://127.0.0.1:5280
```

## Single-Origin Production Deployment (Docker)

```bash
# Default all-in-one (SQLite + local blobs + React SPA on :5290)
docker compose up --build -d

# Commercial Multi-Tenant SaaS stack (PostgreSQL + MinIO S3 + Nginx edge proxy on :80)
docker compose --profile postgres --profile s3 --profile edge up --build -d
```

## Production Environment Variables (SaaS, S3, SMTP, Stripe, AI)

```bash
# Database & Object Storage
CadCloud__DatabaseProvider=PostgreSQL
CadCloud__ConnectionString="Host=postgres;Port=5432;Database=direct2dcad;Username=direct2dcad;Password=..."
CadCloud__BlobStorageProvider=S3
CadCloud__S3Endpoint="https://s3.us-east-1.amazonaws.com"   # or http://minio:9000 / Cloudflare R2
CadCloud__S3Bucket="direct2dcad-prod"
CadCloud__S3Region="us-east-1"
CadCloud__S3AccessKey="<access-key>"
CadCloud__S3SecretKey="<secret-key>"
CadCloud__JwtSigningKey="<at-least-32-character-random-secret>"
CadCloud__SeedDemoAccount=false

# Optional SMTP (Password Reset Emails)
CadCloud__SmtpHost="smtp.example.com"
CadCloud__SmtpPort=587
CadCloud__SmtpUsername="<smtp-user>"
CadCloud__SmtpPassword="<smtp-pass>"
CadCloud__SmtpFromAddress="no-reply@example.com"

# Optional Stripe Billing Webhook Verification
CadCloud__StripeWebhookSecret="whsec_..."

# Optional Platform Default AI & Daily Quotas (Workspaces may override via BYOK)
CadCloud__DefaultAiProvider="builtin"          # or gemini / openai / deepseek / qwen / ollama / lmstudio
CadCloud__DefaultAiEndpoint=""
CadCloud__DefaultAiModel=""
CadCloud__DefaultAiApiKey=""
CadCloud__FreeDailyAiLimit=30
CadCloud__ProDailyAiLimit=300
CadCloud__TeamDailyAiLimit=2000
CadCloud__EnterpriseDailyAiLimit=50000
```
