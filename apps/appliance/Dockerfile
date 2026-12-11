ARG MCOP_API_IMAGE=mcop-api:local
ARG MCOP_WEB_IMAGE=mcop-web:local
ARG MCOP_WORKER_IMAGE=mcop-worker:local

FROM ${MCOP_API_IMAGE} AS api
FROM ${MCOP_WEB_IMAGE} AS web
FROM ${MCOP_WORKER_IMAGE} AS worker

# Rebuild the upstream identity switcher with a serviced Go runtime.
FROM golang:1.27.4-bookworm@sha256:ce59b41415e2524ae99926fe1f37ce48ba8c194dcbd2a56a65436cdcefa2bd34 AS gosu-build
ADD --checksum=sha256:2b70da8a5480fafedc16bb1fc91b572f064d03df736cbd91a616af2f1b66ab51 \
    https://codeload.github.com/tianon/gosu/tar.gz/29b939aa5bd4dc588af765b8248f6e39150d2565 /tmp/gosu.tar.gz
WORKDIR /src
RUN tar -xzf /tmp/gosu.tar.gz --strip-components=1 \
    && CGO_ENABLED=0 GOTOOLCHAIN=local go build -mod=readonly -trimpath \
        -ldflags '-s -w -X main.Version=1.20' -o /out/gosu . \
    && /out/gosu --version | grep -F '1.20 (go1.27.4 on '

FROM postgres:18.4-bookworm@sha256:1961f96e6029a02c3812d7cb329a3b03a3ac2bb067058dec17b0f5596aca9296

RUN apt-get update \
    && apt-get upgrade --yes \
    && apt-get install --yes --no-install-recommends \
        ca-certificates curl libgssapi-krb5-2 libicu72 libssl3 procps \
    && rm -rf /var/lib/apt/lists/* \
    && groupadd --gid 1654 mcop-api \
    && useradd --uid 1654 --gid 1654 --no-create-home --shell /usr/sbin/nologin mcop-api \
    && groupadd --gid 1000 mcop-web \
    && useradd --uid 1000 --gid 1000 --no-create-home --shell /usr/sbin/nologin mcop-web \
    && groupadd --gid 10001 mcop-worker \
    && useradd --uid 10001 --gid 10001 --no-create-home --shell /usr/sbin/nologin mcop-worker \
    && mkdir -p /opt/mcop/api/data/exports /opt/mcop/api/data/keys /opt/mcop/web /opt/mcop/worker /run/mcop \
    && chown -R 1654:1654 /opt/mcop/api \
    && chown -R 10001:10001 /opt/mcop/worker

ARG MCOP_PRODUCT_VERSION=2.0.0-rc.10
ARG MCOP_BUILD_COMMIT=development
ARG MCOP_BUILD_TIME=unknown

LABEL org.opencontainers.image.title="MCOP Appliance" \
      org.opencontainers.image.description="Single-container Microsoft Cloud Operations Platform appliance" \
      org.opencontainers.image.version=$MCOP_PRODUCT_VERSION \
      org.opencontainers.image.revision=$MCOP_BUILD_COMMIT \
      org.opencontainers.image.created=$MCOP_BUILD_TIME

COPY --from=gosu-build /out/gosu /usr/local/bin/gosu
COPY --from=api /usr/share/dotnet /usr/share/dotnet
COPY --from=api --chown=1654:1654 /app /opt/mcop/api
COPY --from=web /usr/local/bin/node /usr/local/bin/node
COPY --from=web --chown=1000:1000 /app /opt/mcop/web
COPY --from=worker /opt/microsoft/powershell/7 /opt/microsoft/powershell/7
COPY --from=worker /usr/local/share/powershell /usr/local/share/powershell
COPY --from=worker --chown=10001:10001 /app /opt/mcop/worker
COPY apps/appliance/entrypoint.sh /usr/local/bin/mcop-appliance
COPY apps/appliance/healthcheck.sh /usr/local/bin/mcop-healthcheck

RUN ln -s /usr/share/dotnet/dotnet /usr/local/bin/dotnet \
    && ln -s /opt/microsoft/powershell/7/pwsh /usr/local/bin/pwsh \
    && chmod 0755 /usr/local/bin/mcop-appliance /usr/local/bin/mcop-healthcheck

ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://127.0.0.1:8080 \
    DOTNET_EnableDiagnostics=0 \
    MCOP_API_GC_HEAP_HARD_LIMIT=0x80000000 \
    MCOP_WORKER_GC_HEAP_HARD_LIMIT=0x40000000 \
    NODE_ENV=production \
    NODE_OPTIONS=--max-old-space-size=768 \
    NEXT_TELEMETRY_DISABLED=1 \
    HOSTNAME=0.0.0.0 \
    PORT=3000 \
    MCOP_DATABASE_PROVIDER=postgres \
    MCOP_DATABASE_CONNECTION="Host=127.0.0.1;Port=5432;Database=mcop;Username=mcop;GSS Encryption Mode=Disable" \
    MCOP_INTERNAL_API_URL=http://127.0.0.1:8080 \
    MCOP_ENABLE_DEMO=true \
    MCOP_DEMO_SCALE=4 \
    MCOP_DATA_PROTECTION_KEYS_PATH=/opt/mcop/api/data/keys \
    MCOP_EXPORT_PATH=/opt/mcop/api/data/exports \
    MCOP_BUILD_COMMIT=$MCOP_BUILD_COMMIT \
    MCOP_BUILD_TIME=$MCOP_BUILD_TIME \
    MCOP_BUILD_CONFIGURATION=Release

EXPOSE 3000
HEALTHCHECK --interval=10s --timeout=5s --start-period=45s --retries=18 CMD ["mcop-healthcheck"]
ENTRYPOINT ["mcop-appliance"]
