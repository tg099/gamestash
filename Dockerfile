# ---------- 1. web UI (static, so built once on the native runner instead of per platform) ----------
FROM --platform=$BUILDPLATFORM node:22-alpine AS web
WORKDIR /web
COPY web/package.json web/package-lock.json ./
RUN npm ci
COPY web/ ./
RUN npm run build

# ---------- 2. server (cross-compiled for the target platform) ----------
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS server
ARG TARGETARCH
WORKDIR /src
COPY src/Gamestash/Gamestash.csproj src/Gamestash/
RUN dotnet restore src/Gamestash -a $TARGETARCH
COPY src/ src/
RUN dotnet publish src/Gamestash -c Release -a $TARGETARCH --no-restore -o /app -p:UseAppHost=false

# ---------- 3. runtime ----------
FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG VERSION=dev
LABEL org.opencontainers.image.title="Gamestash" \
      org.opencontainers.image.description="Game download cache for your home network, behind a LanCache DNS" \
      org.opencontainers.image.version="${VERSION}"
ENV GAMESTASH_VERSION=${VERSION} \
    GAMESTASH_DATA_DIR=/data \
    GAMESTASH_WEB_DIR=/app/wwwroot \
    GAMESTASH_WEB_PORT=8080 \
    ASPNETCORE_HTTP_PORTS= \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
WORKDIR /app
COPY --from=server /app ./
COPY --from=web /web/build ./wwwroot
# Unraid convention: run as nobody:users (99:100) so files in appdata stay editable
RUN mkdir -p /data && chown 99:100 /data
USER 99:100
VOLUME ["/data"]
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=6s --start-period=20s CMD ["dotnet", "Gamestash.dll", "healthcheck"]
# One process on purpose: the cache, its index and live progress live in memory.
ENTRYPOINT ["dotnet", "Gamestash.dll"]
