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
      org.opencontainers.image.description="Game download cache for your home network, a LanCache replacement with preloading and management" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.source="https://github.com/tg099/gamestash" \
      org.opencontainers.image.url="https://github.com/tg099/gamestash" \
      org.opencontainers.image.documentation="https://github.com/tg099/gamestash#readme" \
      org.opencontainers.image.licenses="LicenseRef-PolyForm-Strict-1.0.0"
ENV GAMESTASH_VERSION=${VERSION} \
    GAMESTASH_DATA_DIR=/data \
    GAMESTASH_CACHE_DIR=/cache \
    GAMESTASH_WEB_DIR=/app/wwwroot \
    GAMESTASH_WEB_PORT=8080 \
    GAMESTASH_CACHE_PORT=80 \
    GAMESTASH_HTTPS_PORT=443 \
    ASPNETCORE_HTTP_PORTS= \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
# ports 80 and 443 without running as root: the runtime may bind low ports, nothing else.
# Ubuntu's own servers are sometimes out of reach from the build machines: then Azure's mirror.
RUN ( (apt-get update && apt-get install -y --no-install-recommends libcap2-bin) \
   || (sed -i 's|http://archive.ubuntu.com|http://azure.archive.ubuntu.com|g; s|http://security.ubuntu.com|http://azure.archive.ubuntu.com|g; s|http://ports.ubuntu.com|http://azure.ports.ubuntu.com|g' /etc/apt/sources.list.d/ubuntu.sources \
       && apt-get update && apt-get install -y --no-install-recommends libcap2-bin) ) \
 && setcap 'cap_net_bind_service=+ep' "$(readlink -f /usr/bin/dotnet)" \
 && apt-get purge -y libcap2-bin && apt-get autoremove -y && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=server /app ./
COPY --from=web /web/build ./wwwroot
# Unraid convention: run as nobody:users (99:100) so files in appdata stay editable
RUN mkdir -p /data /cache && chown 99:100 /data /cache
USER 99:100
VOLUME ["/data", "/cache"]
# 80: the cache (what the LanCache DNS points at) · 443: HTTPS passed through · 8080: web UI
# 53: Gamestash's own DNS server, only while switched on in the web UI
EXPOSE 53/udp 53/tcp 80 443 8080
HEALTHCHECK --interval=30s --timeout=6s --start-period=20s CMD ["dotnet", "Gamestash.dll", "healthcheck"]
# One process on purpose: the cache, its index and live progress live in memory.
ENTRYPOINT ["dotnet", "Gamestash.dll"]
