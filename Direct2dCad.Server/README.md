# Direct2dCad.Server — Cloud / Intranet Multi-User Web CAD Backend

`Direct2dCad.Server` is the ASP.NET Core backend for Direct2dCad Web (`Direct2dCad.Browser`) and Desktop (`Direct2dCad.Avalonia`).
It supports both **zero-config personal/intranet deployment (SQLite + local blob storage)** and **commercial multi-tenant SaaS deployment (PostgreSQL + JWT + SignalR + Skia headless rendering)**.

## Features

- **Multi-Tenant Auth, Sessions & RBAC**: PBKDF2-SHA256 password hashing, JWT Bearer auth + Refresh Token rotation & replay detection, active session management & password rotation, workspace-scoped `X-Api-Key` (`d2dc_...`) automation keys, personal & team workspaces with `Owner` / `Editor` / `Viewer` roles, and email invitations.
- **Commercial Plans, Quotas & Audit Logs**: Built-in `Free` / `Pro` / `Team` / `Enterprise` tier limits (drawings, storage, members, share links) + workspace security audit log.
- **Versioned Cloud Drawings & Review Comments**: Content-addressed SHA-256 blob storage (local filesystem or zero-dependency S3 / MinIO / Cloudflare R2 SigV4), immutable revision history, one-click restore, rename/duplicate, optimistic concurrency (`409 Conflict`), and world-pinned `(X, Y)` CAD review comments.
- **Public / Password-Protected Share Links & Iframe Embedding**: Share drawings externally via `/s/{token}` (with optional password, expiry, export toggle, read-only pinned comments, and `?embed=1` compact iframe mode).
- **Checkout Locks & Real-Time Collaboration (`/hubs/collaboration`)**: Expiring editing leases (`423 Locked`) and SignalR presence/cursor/save broadcasts.
- **Headless Server-Side CAD Rendering & OpenAPI**:
  - `GET /api/v1/openapi.json` — OpenAPI 3.1.0 schema for automation & third-party integrations.
  - `GET /readyz` — Readiness probe validating database, blob storage, and CAD engine.
  - `GET /api/v1/workspaces/{wsId}/drawings/{id}/thumbnail` — ETag-cached PNG thumbnails rendered with `Direct2dCad.Rendering.Skia`.
  - `GET /api/v1/workspaces/{wsId}/drawings/{id}/export/{d2cad|pdf|svg|dxf|png}` — cross-platform vector PDF/SVG/DXF and raster PNG exports.
  - `POST /api/v1/workspaces/{wsId}/drawings/import-dxf` — server-side DXF import straight into a cloud drawing.
- **All-in-One Static Web Hosting**: Serves the React + TypeScript SaaS SPA (`web/dist`) or optional Avalonia WebAssembly client from a single origin.

## Quick Start — External SaaS Web CAD (React + TypeScript + HTML5 Canvas)

```powershell
# 1. Build the React + TypeScript SaaS frontend (zero WASM, ~113 KB gzip)
cd web
npm install
npm run build
cd ..

# 2. Start Direct2dCad.Server (automatically serves web/dist + Cloud API + SignalR on http://127.0.0.1:5280)
dotnet run --project Direct2dCad.Server/Direct2dCad.Server.csproj --urls http://127.0.0.1:5280
```

For hot-reload frontend development, run `Direct2dCad.Server` on `http://127.0.0.1:5280` and `npm run dev` in `web/` (Vite dev server at `http://127.0.0.1:5173` proxies `/api`, `/hubs`, `/healthz`, `/readyz` automatically).

## Quick Start — Avalonia WebAssembly Client (Optional Desktop-Parity Mode)

```powershell
# 1. Start Cloud API server (default http://127.0.0.1:5290, SQLite in Direct2dCad.Server/data/)
dotnet run --project Direct2dCad.Server/Direct2dCad.Server.csproj

# 2. In a second terminal, start WebAssembly CAD client (http://127.0.0.1:5280)
dotnet run --project Direct2dCad.Browser/Direct2dCad.Browser.csproj --urls http://127.0.0.1:5280
```

Click the **Cloud** button in the top-right title bar (Web or Desktop), enter `http://127.0.0.1:5290`, register an account, and open/push drawings. Pressing `Ctrl+S` on a cloud-opened drawing automatically syncs a new revision back to the server.

## Single-Origin Production Deployment (Docker)

```bash
# Default all-in-one (SQLite + local blobs + React SPA on :5290)
docker compose up --build -d

# Commercial Multi-Tenant SaaS stack (PostgreSQL + MinIO S3 + Nginx edge proxy on :80)
docker compose --profile postgres --profile s3 --profile edge up --build -d
```

## Switching to PostgreSQL & S3 / MinIO / R2 (SaaS)

Set environment variables (or `appsettings.Production.json`):

```bash
CadCloud__DatabaseProvider=PostgreSQL
CadCloud__ConnectionString="Host=postgres;Port=5432;Database=direct2dcad;Username=direct2dcad;Password=..."
CadCloud__BlobStorageProvider=S3
CadCloud__S3Endpoint="https://s3.us-east-1.amazonaws.com"   # or http://minio:9000 / Cloudflare R2 endpoint
CadCloud__S3Bucket="direct2dcad-prod"
CadCloud__S3Region="us-east-1"
CadCloud__S3AccessKey="<access-key>"
CadCloud__S3SecretKey="<secret-key>"
CadCloud__JwtSigningKey="<at-least-32-character-random-secret>"
```
