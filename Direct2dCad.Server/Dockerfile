# Multi-stage Linux container that builds both the zero-WASM React + TypeScript SaaS Web CAD
# frontend (web/) and the ASP.NET Core Cloud/SaaS backend (Direct2dCad.Server) into a single
# production image.

FROM node:22-slim AS web-build
WORKDIR /web
COPY web/package.json web/package-lock.json ./
RUN npm ci
COPY web/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS dotnet-build
WORKDIR /src
COPY . .
RUN dotnet publish Direct2dCad.Server/Direct2dCad.Server.csproj -c Release -o /out/server

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app

# SkiaSharp.NativeAssets.Linux runtime font/graphics dependencies (including Pan-CJK fonts for CAD text) + curl for /readyz healthcheck
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl libfontconfig1 libfreetype6 fontconfig fonts-dejavu-core fonts-noto-cjk \
    && rm -rf /var/lib/apt/lists/*

COPY --from=dotnet-build /out/server ./
COPY --from=web-build /web/dist ./wwwroot

ENV ASPNETCORE_URLS=http://+:8080
ENV CadCloud__StaticWebRoot=/app/wwwroot
ENV CadCloud__ConnectionString="Data Source=/data/direct2dcad-cloud.db"
ENV CadCloud__BlobStorageRoot=/data/blobs

VOLUME ["/data"]
EXPOSE 8080

ENTRYPOINT ["dotnet", "Direct2dCad.Server.dll"]
