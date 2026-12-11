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

RUN mkdir -p /usr/local/share/powershell/Modules/ExchangeOnlineManagement/3.11.1 \
    && pwsh -NoLogo -NoProfile -Command "Expand-Archive -LiteralPath /tmp/ExchangeOnlineManagement.zip -DestinationPath /usr/local/share/powershell/Modules/ExchangeOnlineManagement/3.11.1" \
    && test -f /usr/local/share/powershell/Modules/ExchangeOnlineManagement/3.11.1/ExchangeOnlineManagement.psd1 \
    && rm /tmp/ExchangeOnlineManagement.zip

RUN groupadd --gid 10001 mcop \
    && useradd --uid 10001 --gid mcop --no-create-home --shell /usr/sbin/nologin mcop

WORKDIR /app
COPY powershell/ ./powershell/
COPY apps/worker-powershell/Run-Worker.ps1 ./apps/worker-powershell/Run-Worker.ps1

USER 10001:10001
ENTRYPOINT ["pwsh", "-NoLogo", "-NoProfile", "-File", "/app/apps/worker-powershell/Run-Worker.ps1"]
