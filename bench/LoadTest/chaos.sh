#!/bin/bash
# Yük altındayken arıza çıkarır; sonunda kabul edilen her satır veritabanında tam bir kez olmalıdır.
#   bench/LoadTest/chaos.sh [veritabani|sunucu|kuyruk|disk]     Kendi kaplarını açar ve kapatır.
cd "$(dirname "$0")/../.." || exit 1
export MSYS_NO_PATHCONV=1
W=$(pwd -W 2>/dev/null || pwd); N=logs-chaos-$1; fail=0
srv() { docker run -d --name $N-srv --network $N -e RINGPINE_CLICKHOUSE_URL=http://$N-ch:8123 -e RINGPINE_CLICKHOUSE_USER=logs -e RINGPINE_CLICKHOUSE_PASSWORD=x -e RINGPINE_INGEST_KEY=k -e RINGPINE_ADMIN_PASSWORD=chaos-password "$@" ringpine/server:0.1.0 >/dev/null; }
load() { docker run --rm --name $N-load --network $N -v "$W/bench/LoadTest/bin/Release/net10.0:/app:ro" mcr.microsoft.com/dotnet/aspnet:10.0 dotnet /app/LoadTest.dll http://$N-srv:8080 k $1 32 500 $2 "http://$N-ch:8123/?user=logs&password=x"; }
clean() { docker rm -fv $N-srv $N-ch $N-load >/dev/null 2>&1; docker network rm $N >/dev/null 2>&1; }
trap clean EXIT; clean
docker network create $N >/dev/null
docker run -d --name $N-ch --network $N --memory 3g -e CLICKHOUSE_USER=logs -e CLICKHOUSE_PASSWORD=x -v "$W/deploy/clickhouse.xml:/etc/clickhouse-server/config.d/logs.xml:ro" clickhouse/clickhouse-server:26.8 >/dev/null
case $1 in
  veritabani) srv; sleep 10; load 500000 15000 & sleep 10; echo "veritabanı durduruluyor (kill)"; docker kill $N-ch >/dev/null; sleep 12; echo "veritabanı açılıyor"; docker start $N-ch >/dev/null;;
  sunucu) srv; sleep 10; load 500000 15000 & for i in 1 2 3; do sleep 7; echo "sunucu öldürülüyor ($i)"; docker kill -s KILL $N-srv >/dev/null; sleep 1; docker start $N-srv >/dev/null; done;;
  kuyruk) srv -e RINGPINE_QUEUE_MAX_MB=30; sleep 10; load 500000 15000 & sleep 6; echo "veritabanı durduruluyor, kuyruk 30 MB"; docker kill $N-ch >/dev/null; sleep 16; echo "sunucu cevabı: $(docker exec $N-srv cat /proc/1/status | grep VmRSS)"; docker start $N-ch >/dev/null;;
  disk) srv --tmpfs /data:size=25m,mode=1777 -e RINGPINE_MIN_FREE_DISK_MB=0; sleep 10; load 500000 15000 & sleep 6; echo "veritabanı durduruluyor, disk 25 MB"; docker kill $N-ch >/dev/null; sleep 16; docker exec $N-srv df -h /data | tail -1; docker start $N-ch >/dev/null;;
esac
wait $! || fail=1
docker logs $N-srv 2>&1 | grep -iE "warn|error|crit" | cut -c1-160 | sort | uniq -c | sort -rn | head -4
exit $fail
