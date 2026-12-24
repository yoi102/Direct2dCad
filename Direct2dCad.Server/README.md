# Direct2dCad.Server — Cloud / Intranet Multi-User Web CAD Backend

`Direct2dCad.Server` is the ASP.NET Core backend for Direct2dCad Web (`Direct2dCad.Browser`) and Desktop (`Direct2dCad.Avalonia`).
It supports both **zero-config personal/intranet deployment (SQLite + local blob storage)** and **commercial multi-tenant SaaS deployment (PostgreSQL + JWT + SignalR + Skia headless rendering)**.

## Features

- **Multi-Tenant Auth & RBAC**: PBKDF2-SHA256 password hashing, JWT Bearer auth, personal & team workspaces with `Owner` / `Editor` / `Viewer` roles.
- **Versioned Cloud Drawings**: Content-addressed SHA-256 blob storage, immutable revision history, one-click revision restore, and optimistic concurrency (`expectedVersion` -> `409 Conflict`).
- **Checkout Locks**: Expiring editing leases (`POST`/`DELETE .../lock`) that prevent conflicting edits (`423 Locked`) and broadcast updates in real time.
- **Real-Time Collaboration (`/hubs/collaboration`)**: Authenticated SignalR hub tracking active collaborators, cursor coordinates/tools, revision saves, and lock transitions.
- **Headless Server-Side CAD Rendering & Conversion**:
  - `GET /api/v1/workspaces/{wsId}/drawings/{id}/thumbnail` — cached PNG thumbnails rendered with `Direct2dCad.Rendering.Skia`.
  - `GET /api/v1/workspaces/{wsId}/drawings/{id}/export/{d2cad|pdf|svg|dxf|png}` — cross-platform vector PDF/SVG/DXF and raster PNG exports.
  - `POST /api/v1/workspaces/{wsId}/drawings/import-dxf` — server-side DXF import straight into a cloud drawing.
- **All-in-One Static Web Hosting**: Point `CadCloud:StaticWebRoot` at published `Direct2dCad.Browser/wwwroot` to serve both WebAssembly CAD UI and Cloud API from a single origin.

## Quick Start (Local / Intranet)

```powershell
# 1. Start Cloud API server (default http://127.0.0.1:5290, SQLite in Direct2dCad.Server/data/)
dotnet run --project Direct2dCad.Server/Direct2dCad.Server.csproj

# 2. In a second terminal, start WebAssembly CAD client (http://127.0.0.1:5280)
dotnet run --project Direct2dCad.Browser/Direct2dCad.Browser.csproj --urls http://127.0.0.1:5280
```

Click the **Cloud** button in the top-right title bar (Web or Desktop), enter `http://127.0.0.1:5290`, register an account, and open/push drawings. Pressing `Ctrl+S` on a cloud-opened drawing automatically syncs a new revision back to the server.

## Single-Origin Production Deployment (Docker)

```bash
docker compose up --build -d
# Open http://localhost:5290
```

## Switching to PostgreSQL (SaaS)

Set environment variables (or `appsettings.Production.json`):

```bash
CadCloud__DatabaseProvider=PostgreSQL
CadCloud__ConnectionString="Host=postgres;Port=5432;Database=direct2dcad;Username=direct2dcad;Password=..."
CadCloud__JwtSigningKey="<at-least-32-character-random-secret>"
```
