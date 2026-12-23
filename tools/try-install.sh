#!/bin/bash
# Sıfırdan kurulum denemesi: kurar, şifre koyar, anahtar üretir, bütün SDK'larla log gönderir, sonra kaldırır.
#   tools/try-install.sh [SDK adları...]      Portlar: 18090 ve 18091. Mevcut kuruluma dokunmaz.
set -e
cd "$(dirname "$0")/.."
# Boş değerler depodaki .env dosyasını ezer: deneme hep şifresiz, yeni bir kurulumla başlar
export PORT=18090 GRPC_PORT=18091 DB_PASSWORD=try-$RANDOM$RANDOM ADMIN_PASSWORD= INGEST_KEY= AI_KEY= RETENTION_DAYS=
B=http://localhost:$PORT; C=$(mktemp); D="docker compose -p ringpine-install"
trap 'echo "HATA: $LINENO. satırdaki adım başarısız"' ERR
trap '$D down -v >/dev/null 2>&1; rm -f "$C"' EXIT
$D down -v >/dev/null 2>&1 || true
s=$(date +%s); $D up -d --wait --build >/dev/null; echo "kuruldu: $(($(date +%s)-s)) sn"
key() { curl -sf -b "$C" -H 'content-type: application/json' -d "{\"name\":\"$1\",\"scope\":\"$1\"}" $B/api/keys | sed 's/.*"secret":"\([^"]*\)".*/\1/'; }
P=try-$RANDOM$RANDOM$RANDOM
curl -sf -c "$C" -o /dev/null -H 'content-type: application/json' -d "{\"password\":\"$P\"}" $B/api/auth/setup
[ "$(curl -s -o /dev/null -w '%{http_code}' -H 'content-type: application/json' -d '{"password":"another-password"}' $B/api/auth/setup)" != 200 ] || { echo "HATA: şifre ikinci kez kurulabildi"; exit 1; }
I=$(key ingest); R=$(key read)
node sdks/e2e/run.mjs $B "$I" "$R" "$@"
# Sunucu ve veritabanı yeniden başlayınca hiçbir şey kaybolmamalı
a=$(curl -sf -H "x-api-key: $R" "$B/api/services?from=1h"); $D restart >/dev/null 2>&1; $D up -d --wait >/dev/null 2>&1
b=$(curl -sf -b "$C" "$B/api/services?from=1h"); [ "$(echo "$a" | tr -dc '0-9')" = "$(echo "$b" | tr -dc '0-9')" ] && echo "ok   yeniden başlatma: kayıt ve oturum duruyor" || { echo "FAIL yeniden başlatma"; echo "$a"; echo "$b"; exit 1; }
