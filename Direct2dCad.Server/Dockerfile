# Multi-stage Linux container that builds both Direct2dCad.Browser (WebAssembly static client)
# and Direct2dCad.Server (ASP.NET Core Cloud/SaaS API + SignalR + Skia headless rendering)
# into a single deployable image.

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

# Install the .NET WebAssembly build tools needed to publish Direct2dCad.Browser.
RUN dotnet workload install wasm-tools --skip-manifest-update || dotnet workload install wasm-tools

COPY . .

# Publish WebAssembly client (static files under /out/browser/wwwroot)
RUN dotnet publish Direct2dCad.Browser/Direct2dCad.Browser.csproj -c Release -o /out/browser

# Publish ASP.NET Core Cloud server
RUN dotnet publish Direct2dCad.Server/Direct2dCad.Server.csproj -c Release -o /out/server

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app

# SkiaSharp.NativeAssets.Linux runtime font/graphics dependencies (including Pan-CJK fonts for Chinese/Japanese CAD text)
RUN apt-get update \
    && apt-get install -y --no-install-recommends libfontconfig1 libfreetype6 fontconfig fonts-dejavu-core fonts-noto-cjk \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build /out/server ./
COPY --from=build /out/browser/wwwroot ./wwwroot

ENV ASPNETCORE_URLS=http://+:8080
ENV CadCloud__StaticWebRoot=/app/wwwroot
ENV CadCloud__ConnectionString="Data Source=/data/direct2dcad-cloud.db"
ENV CadCloud__BlobStorageRoot=/data/blobs

VOLUME ["/data"]
EXPOSE 8080

ENTRYPOINT ["dotnet", "Direct2dCad.Server.dll"]
