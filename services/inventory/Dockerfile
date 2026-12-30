# Build context is the backend repo root:  docker build -f services/inventory/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY building-blocks building-blocks
COPY contracts/protos contracts/protos
COPY services/inventory/src services/inventory/src
# NuGet packages live in a BuildKit cache so a source change does not download them all again.
# "locked": parallel service builds take turns, so two restores never write the same package at once.
RUN --mount=type=cache,id=nuget,sharing=locked,target=/root/.nuget/packages \
    dotnet publish services/inventory/src/Inventory.Api/Inventory.Api.csproj -c Release -o /app /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
COPY --from=build /app .
# REST on 8080, gRPC (HTTP/2 without TLS, inside the cluster only) on 8081.
ENV Kestrel__Endpoints__Http__Url=http://+:8080 Kestrel__Endpoints__Grpc__Url=http://+:8081
EXPOSE 8080 8081
USER $APP_UID
ENTRYPOINT ["dotnet", "Inventory.Api.dll"]
