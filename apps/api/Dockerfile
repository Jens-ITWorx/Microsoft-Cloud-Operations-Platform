FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
ARG MCOP_PRODUCT_VERSION=2.0.0-rc.10
ARG MCOP_BUILD_COMMIT=development
ARG MCOP_BUILD_TIME=unknown
WORKDIR /source

COPY global.json Directory.Build.props Directory.Packages.props NuGet.Config ./
COPY apps/api/Mcop.Api.csproj apps/api/packages.lock.json apps/api/
COPY src/Mcop.Application/Mcop.Application.csproj src/Mcop.Application/packages.lock.json src/Mcop.Application/
COPY src/Mcop.Contracts/Mcop.Contracts.csproj src/Mcop.Contracts/packages.lock.json src/Mcop.Contracts/
COPY src/Mcop.Domain/Mcop.Domain.csproj src/Mcop.Domain/packages.lock.json src/Mcop.Domain/
COPY src/Mcop.Infrastructure/Mcop.Infrastructure.csproj src/Mcop.Infrastructure/packages.lock.json src/Mcop.Infrastructure/
RUN dotnet restore apps/api/Mcop.Api.csproj --locked-mode

COPY apps/api/ apps/api/
COPY src/ src/
RUN dotnet publish apps/api/Mcop.Api.csproj --configuration Release --no-restore --output /app/publish /p:UseAppHost=false /p:Version=$MCOP_PRODUCT_VERSION /p:InformationalVersion=$MCOP_PRODUCT_VERSION+$MCOP_BUILD_COMMIT

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7 AS runtime
ARG MCOP_PRODUCT_VERSION=2.0.0-rc.10
ARG MCOP_BUILD_COMMIT=development
ARG MCOP_BUILD_TIME=unknown
LABEL org.opencontainers.image.title="MCOP API" \
      org.opencontainers.image.version=$MCOP_PRODUCT_VERSION \
      org.opencontainers.image.revision=$MCOP_BUILD_COMMIT \
      org.opencontainers.image.created=$MCOP_BUILD_TIME
WORKDIR /app
COPY --from=build --chown=$APP_UID:$APP_UID /app/publish ./
RUN mkdir -p /app/data/exports /app/data/keys \
    && chown -R $APP_UID:$APP_UID /app/data
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_EnableDiagnostics=0 \
    MCOP_BUILD_COMMIT=$MCOP_BUILD_COMMIT \
    MCOP_BUILD_TIME=$MCOP_BUILD_TIME \
    MCOP_BUILD_CONFIGURATION=Release
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Mcop.Api.dll"]
