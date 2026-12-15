FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet restore SmartFriends.Host/SmartFriends.Host.csproj

ARG BUILD_VERSION=0.0.0-local
RUN dotnet publish SmartFriends.Host/SmartFriends.Host.csproj \
    --configuration Release \
    --no-restore \
    --output /app/publish \
    -p:Version=${BUILD_VERSION} \
    -p:ContinuousIntegrationBuild=true \
    -p:UseAppHost=false
RUN mkdir -p /image/etc/smartfriends-bridge /image/var/lib/smartfriends-bridge \
    && chown 0:1654 /image/etc/smartfriends-bridge \
    && chmod 0750 /image/etc/smartfriends-bridge \
    && chown 1654:1654 /image/var/lib/smartfriends-bridge \
    && chmod 0700 /image/var/lib/smartfriends-bridge

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
ARG BUILD_VERSION=0.0.0-local
ARG VCS_REF=unknown
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    Mqtt__ConfigurationPath=/etc/smartfriends-bridge \
    Mqtt__DataPath=/var/lib/smartfriends-bridge
LABEL org.opencontainers.image.title="SmartFriends Bridge" \
      org.opencontainers.image.description="Bridge for SmartFriends devices using REST and MQTT" \
      org.opencontainers.image.version=${BUILD_VERSION} \
      org.opencontainers.image.revision=${VCS_REF} \
      org.opencontainers.image.licenses="GPL-3.0-only" \
      org.opencontainers.image.source="https://github.com/woobble/smartfriends-bridge"
COPY --from=build --chown=1654:1654 /app/publish/ ./
COPY --from=build --chown=0:1654 --chmod=0750 /image/etc/smartfriends-bridge /etc/smartfriends-bridge
COPY --from=build --chown=1654:1654 --chmod=0700 /image/var/lib/smartfriends-bridge /var/lib/smartfriends-bridge
USER 1654:1654
EXPOSE 8080
STOPSIGNAL SIGTERM
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 \
    CMD ["dotnet", "SmartFriends.Host.dll", "--health-check"]
ENTRYPOINT ["dotnet", "SmartFriends.Host.dll"]
