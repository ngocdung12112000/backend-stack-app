#!/usr/bin/env bash
# Regenerates contracts/openapi/<service>.json for every service that exposes Swagger.
# Run from anywhere (Git Bash, WSL, CI):  bash tools/generate-openapi.sh
set -euo pipefail
cd "$(dirname "$0")/.."

dotnet tool restore

# The Swagger CLI boots each app to read its OpenAPI document. Dummy settings let services that validate
# configuration at start-up (identity) boot; no connection is opened and nothing is written.
export ConnectionStrings__Identity="Server=localhost;Database=identity;User=openapi;Password=openapi"
export ConnectionStrings__Inventory="Server=localhost;Database=inventory;User=openapi;Password=openapi"
export Signing__GenerateIfMissing=true
export ConnectionStrings__Catalog="mongodb://localhost:27017"
export Mongo__CreateIndexesOnStartup=false
export Elasticsearch__Url="http://localhost:9200"
export Kafka__BootstrapServers=""

for api in services/*/src/*.Api; do
  svc=$(basename "$(dirname "$(dirname "$api")")")
  name=$(basename "$api")
  [ "$svc" = "gateway" ] && continue   # the gateway only proxies other services' documents
  grep -q AddSwaggerGen "$api/Program.cs" || continue   # no public API

  dotnet build "$api" -c Release --nologo -v quiet
  dotnet swagger tofile --output "contracts/openapi/$svc.json" "$api/bin/Release/net8.0/$name.dll" v1
done
