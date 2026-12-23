#!/bin/bash
# Iki motoru ayni sinirlarla sirayla olcer. Kullanim: ./run.sh <satir>
export MSYS_NO_PATHCONV=1
N=${1:-5000000}; D=$(cd "$(dirname "$0")" && pwd -W 2>/dev/null || pwd); LIM="--cpus 4 --memory 4g --network ringpine-bench"
docker rm -f ringpine-bench-vl ringpine-bench-ch >/dev/null 2>&1
G="docker run --rm --cpus 4 --network ringpine-bench -v $D/pub:/app -v $D/data:/w/data -w /w mcr.microsoft.com/dotnet/aspnet:10.0 dotnet /app/EngineBench.dll"
$G vl gen $N
docker run -d --name ringpine-bench-vl $LIM victoriametrics/victoria-logs:v1.56.0 -retentionPeriod=30d >/dev/null
docker run -d --name ringpine-bench-ch $LIM --ulimit nofile=262144:262144 -e CLICKHOUSE_USER=bench -e CLICKHOUSE_PASSWORD=bench clickhouse/clickhouse-server:26.8 >/dev/null
for i in $(seq 60); do docker exec ringpine-bench-ch clickhouse-client -u bench --password bench -q "select 1" >/dev/null 2>&1 && break; sleep 1; done
echo "bos bellek:"; docker stats --no-stream --format '  {{.Name}} {{.MemUsage}}' ringpine-bench-vl ringpine-bench-ch
for e in vl ch; do $G $e load $N; docker stats --no-stream --format '  {{.Name}} {{.MemUsage}}' ringpine-bench-$e; done
sleep 10
echo "disk:"; docker exec ringpine-bench-vl du -sm /victoria-logs-data | sed 's/^/  vl MB /'
docker exec ringpine-bench-ch clickhouse-client -u bench --password bench -q "select '  ch MB', round(sum(bytes_on_disk)/1048576), 'parca', count(), 'satir', sum(rows), 'metin indeksi MB', round(sum(secondary_indices_compressed_bytes)/1048576) from system.parts where table='logs' and active"
for t in 1 2; do for e in vl ch; do echo "== $e sorgu, tur $t"; $G $e query $N; done; done
for e in vl ch; do echo "== $e yazarken sorgu"; $G $e mixed $N; docker stats --no-stream --format '  {{.Name}} {{.MemUsage}}' ringpine-bench-$e; done
echo BITTI
