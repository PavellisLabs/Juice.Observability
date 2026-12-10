# Pavellis Observability: the Browser RUM Gateway (W-79, W-83, W-84). Build from the repository root:
#   docker build -f src/Juice.Observability.RumGateway/Dockerfile -t juice-observability-rum-gateway .
FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props nuget.config ./
COPY src/Juice.Observability.Rum.Contracts/ src/Juice.Observability.Rum.Contracts/
COPY src/Juice.Observability.RumGateway/ src/Juice.Observability.RumGateway/
RUN dotnet publish src/Juice.Observability.RumGateway -c Release -o /app --no-self-contained

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-alpine3.24
# Ingest over HTTPS only (its certificate and key mounted at /tls); the health check on the container's own loopback, over plain HTTP.
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=true \
    Kestrel__Endpoints__Ingest__Url=https://0.0.0.0:4330 \
    Kestrel__Endpoints__Ingest__Certificate__Path=/tls/rum-gateway.crt \
    Kestrel__Endpoints__Ingest__Certificate__KeyPath=/tls/rum-gateway.key \
    Kestrel__Endpoints__Health__Url=http://127.0.0.1:4331
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 4330
HEALTHCHECK --interval=10s --timeout=3s --retries=12 CMD wget -q -O - http://127.0.0.1:4331/healthz || exit 1
ENTRYPOINT ["dotnet", "Juice.Observability.RumGateway.dll"]
