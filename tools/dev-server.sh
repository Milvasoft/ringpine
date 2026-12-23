#!/bin/bash
# Gelistirme sunucusu: once `docker start ringpine-dev-ch`, sonra bu betik.
cd "$(dirname "$0")/.."
export RINGPINE_CLICKHOUSE_URL=http://127.0.0.1:18123 RINGPINE_CLICKHOUSE_USER=ringpine RINGPINE_CLICKHOUSE_PASSWORD=dev RINGPINE_DATA_DIR=${DATA:-.dev/data} RINGPINE_PORT=${PORT:-18080} RINGPINE_GRPC_PORT=${GRPC:-14317} RINGPINE_INGEST_KEY=dev-ingest-key RINGPINE_ADMIN_PASSWORD=dev-password-123 RINGPINE_DATABASE=${DB:-logs}
exec dotnet src/Server/bin/${CONF:-Debug}/net10.0/Ringpine.Server.dll --contentRoot "$(pwd -W 2>/dev/null || pwd)/src/Server"
