# syntax=docker/dockerfile:1
# Web API + React front end. Build context: repo root.
FROM --platform=$BUILDPLATFORM node:22-bookworm-slim AS front
WORKDIR /web
COPY web/package.json web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
# Vite writes to ../src/StmLive.Web/wwwroot
RUN mkdir -p /src/StmLive.Web && npm run build -- --outDir /out/wwwroot

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY global.json Directory.Build.props StmLive.sln ./
COPY src/StmLive.Core/StmLive.Core.csproj src/StmLive.Core/
COPY src/StmLive.Web/StmLive.Web.csproj src/StmLive.Web/
RUN dotnet restore src/StmLive.Web/StmLive.Web.csproj -a $TARGETARCH
COPY src/StmLive.Core/ src/StmLive.Core/
COPY src/StmLive.Web/ src/StmLive.Web/
RUN dotnet publish src/StmLive.Web/StmLive.Web.csproj -c Release -a $TARGETARCH --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
COPY --from=front /out/wwwroot ./wwwroot
# Recorded feed slice: the map keeps moving when the live feed is down or paused.
COPY fixtures/replay ./replay
USER $APP_UID
ENV URLS=http://0.0.0.0:8080 \
    DOTNET_gcServer=0 \
    DOTNET_GCHeapHardLimitPercent=0x46
EXPOSE 8080
HEALTHCHECK --interval=2s --timeout=3s --start-period=5s --retries=45 \
  CMD ["dotnet", "StmLive.Web.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "StmLive.Web.dll"]
