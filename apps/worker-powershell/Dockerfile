FROM scratch AS servicing
ADD --checksum=sha256:9402875f0eb9fb8c4a314b33f69e4046dd471fb163a6869a5948e5f9ac11d97b \
    https://api.nuget.org/v3-flatcontainer/microsoft.bcl.cryptography/10.0.16/microsoft.bcl.cryptography.10.0.16.nupkg \
    /microsoft.bcl.cryptography.10.0.16.nupkg
ADD --checksum=sha256:6c9c12ae014f2b539a505ebb98d9c4c8d026e3d9c70df5d62a5591cdbbbbd7f2 \
    https://api.nuget.org/v3-flatcontainer/system.formats.asn1/10.0.16/system.formats.asn1.10.0.16.nupkg \
    /system.formats.asn1.10.0.16.nupkg
ADD --checksum=sha256:8dde2b09afda3d8f30f1dd5057109e9137f2cf575639d9c968ee3391a78237b3 \
    https://api.nuget.org/v3-flatcontainer/system.io.pipelines/10.0.16/system.io.pipelines.10.0.16.nupkg \
    /system.io.pipelines.10.0.16.nupkg
ADD --checksum=sha256:fe42ab593dd56a97ccca21b9d9cf7d372387ffcab1eb790222d83ca95f62a553 \
    https://api.nuget.org/v3-flatcontainer/system.text.encodings.web/10.0.16/system.text.encodings.web.10.0.16.nupkg \
    /system.text.encodings.web.10.0.16.nupkg
ADD --checksum=sha256:017dfc648fb2acd4d3d0e9e650a43725fdbedf2cd3cef9ce07da4246a9eee5ed \
    https://api.nuget.org/v3-flatcontainer/system.text.json/10.0.16/system.text.json.10.0.16.nupkg \
    /system.text.json.10.0.16.nupkg
COPY apps/worker-powershell/Install-ExchangeServicing.ps1 /

FROM mcr.microsoft.com/dotnet/runtime:10.0.16-noble@sha256:521b9fe16b7ddb58d74c6b8c2a9a5cce1c1b75cfa9a76a51086a88362a10f4d8
ARG MCOP_PRODUCT_VERSION=2.0.0-rc.10
ARG MCOP_BUILD_COMMIT=development
ARG MCOP_BUILD_TIME=unknown
LABEL org.opencontainers.image.title="MCOP PowerShell Worker" \
      org.opencontainers.image.version=$MCOP_PRODUCT_VERSION \
      org.opencontainers.image.revision=$MCOP_BUILD_COMMIT \
      org.opencontainers.image.created=$MCOP_BUILD_TIME
ENV MCOP_BUILD_COMMIT=$MCOP_BUILD_COMMIT \
    MCOP_BUILD_TIME=$MCOP_BUILD_TIME \
    MCOP_BUILD_CONFIGURATION=Release \
    HOME=/tmp/mcop \
    XDG_DATA_HOME=/tmp/mcop/.local/share

ADD --checksum=sha256:9ff3b97517cc51b33ea313c1cae056bac1cdf4892939fe35f9143966a3f43ff4 \
    https://github.com/PowerShell/PowerShell/releases/download/v7.6.10/powershell-7.6.10-linux-x64-fxdependent.tar.gz \
    /tmp/powershell.tar.gz

RUN mkdir -p /opt/microsoft/powershell/7 \
    && tar zxf /tmp/powershell.tar.gz -C /opt/microsoft/powershell/7 \
    && chmod 0755 /opt/microsoft/powershell/7/pwsh \
    && ln -s /opt/microsoft/powershell/7/pwsh /usr/bin/pwsh \
    && grep -Fq 'System.Security.Cryptography.Pkcs/10.0.15' /opt/microsoft/powershell/7/pwsh.deps.json \
    && grep -Fq 'System.Security.Cryptography.Xml/10.0.15' /opt/microsoft/powershell/7/pwsh.deps.json \
    && test "$(dotnet --list-runtimes | grep -c '^Microsoft.NETCore.App 10.0.16 ')" -eq 1 \
    && rm /tmp/powershell.tar.gz

ADD --checksum=sha256:0b412656b758d8ea57978af3ea6cd28db8443318c86cf52375545d4341e97591 \
    https://cdn.powershellgallery.com/packages/exchangeonlinemanagement.3.11.1.nupkg \
    /tmp/ExchangeOnlineManagement.zip

RUN --mount=from=servicing,target=/servicing mkdir -p /usr/local/share/powershell/Modules/ExchangeOnlineManagement/3.11.1 \
    && pwsh -NoLogo -NoProfile -Command "Expand-Archive -LiteralPath /tmp/ExchangeOnlineManagement.zip -DestinationPath /usr/local/share/powershell/Modules/ExchangeOnlineManagement/3.11.1" \
    && test -f /usr/local/share/powershell/Modules/ExchangeOnlineManagement/3.11.1/ExchangeOnlineManagement.psd1 \
    && pwsh -NoLogo -NoProfile -File /servicing/Install-ExchangeServicing.ps1 \
    && rm /tmp/ExchangeOnlineManagement.zip

# Service the standalone Ubuntu worker as well as the Debian appliance.
RUN apt-get update \
    && apt-get install -y --only-upgrade --no-install-recommends libc6 libc-bin \
    && rm -rf /var/lib/apt/lists/* \
    && groupadd --gid 10001 mcop \
    && useradd --uid 10001 --gid mcop --no-create-home --shell /usr/sbin/nologin mcop

WORKDIR /app
COPY powershell/ ./powershell/
COPY apps/worker-powershell/Run-Worker.ps1 ./apps/worker-powershell/Run-Worker.ps1

USER 10001:10001
ENTRYPOINT ["pwsh", "-NoLogo", "-NoProfile", "-File", "/app/apps/worker-powershell/Run-Worker.ps1"]
