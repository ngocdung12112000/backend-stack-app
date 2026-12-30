# Build context is the backend repo root:  docker build -f services/search/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY building-blocks building-blocks
COPY contracts/protos contracts/protos
COPY services/search/src services/search/src
# NuGet packages live in a BuildKit cache so a source change does not download them all again.
# "locked": parallel service builds take turns, so two restores never write the same package at once.
RUN --mount=type=cache,id=nuget,sharing=locked,target=/root/.nuget/packages \
    dotnet publish services/search/src/Search.Api/Search.Api.csproj -c Release -o /app /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Search.Api.dll"]
