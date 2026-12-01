# syntax=docker/dockerfile:1
# Always-on ingest worker. Build context: repo root.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY global.json Directory.Build.props StmLive.sln ./
COPY src/StmLive.Core/StmLive.Core.csproj src/StmLive.Core/
COPY src/StmLive.Ingest/StmLive.Ingest.csproj src/StmLive.Ingest/
RUN dotnet restore src/StmLive.Ingest/StmLive.Ingest.csproj -a $TARGETARCH
COPY src/StmLive.Core/ src/StmLive.Core/
COPY src/StmLive.Ingest/ src/StmLive.Ingest/
RUN dotnet publish src/StmLive.Ingest/StmLive.Ingest.csproj -c Release -a $TARGETARCH --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# Writable spot for the daily GTFS zip; mount a volume here when the root filesystem is read-only.
RUN mkdir -p /var/lib/stm-live && chown $APP_UID /var/lib/stm-live
USER $APP_UID
ENV URLS=http://0.0.0.0:8081 \
    DOTNET_gcServer=0 \
    DOTNET_GCHeapHardLimitPercent=0x46
EXPOSE 8081
HEALTHCHECK --interval=30s --timeout=5s --start-period=10m --retries=3 \
  CMD ["dotnet", "StmLive.Ingest.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "StmLive.Ingest.dll"]
