# Rakip araştırması 1: ClickStack (HyperDX), Struct, VictoriaLogs ve depolama motorları

Tarih: 2026-12-22. Yöntem: üretici belgeleri, fiyat sayfaları, GitHub depoları ve issue'ları okundu. Hiçbir ürün kurulup denenmedi, hiçbir ölçüm bizim değil.

Okuma kuralları:

- Her iddianın yanında kaynağı var.
- **[Üretici iddiası]**: üreticinin kendi ölçümü veya pazarlama cümlesi. Bağımsız doğrulama yok.
- **[Çıkarım]**: kaynaklardan bizim vardığımız sonuç. Kaynakta bu cümle yok.
- **DOĞRULANAMADI**: aradık, teyit edemedik.
- **Belgede görülmedi**: bakılan yerde yok. "Ürün bunu yapmıyor" demek değildir.

---

## 1. Karar için en önemli noktalar

1. **ClickStack en güçlü açık kaynak rakip.** MIT lisanslı ve yerleşik MCP sunucusu var ([depo](https://github.com/ClickHouse/ClickStack), [MCP.md](https://github.com/ClickHouse/ClickStack/blob/main/MCP.md)). "AI'dan log sorgulama" tek başına fark yaratmaz.
2. **Struct artık açık kaynak ve doğrudan rakip.** MIT, depo 2026-12-16'da açıldı, ilk sürüm 2026-12-18 ([depo](https://github.com/struct-dot-ai/struct)). Deploy eşlemesi, issue ve hafıza araçları yalnızca bulutta ([sınırlar](https://docs.struct.ai/self-hosting/limits.md)).
3. **"Deploy'dan sonra yeni ne çıktı?" sorusunun otomatik cevabını kendi sunucunda veren ürün bu üçü içinde görülmedi.** ClickStack'te araç var ama zaman pencerelerini çağıran veriyor ([kaynak kod](https://github.com/ClickHouse/ClickStack/blob/main/packages/api/src/mcp/tools/query/emergingSignals.ts)). Struct'ta deploy özelliği self-host'ta 501 dönüyor ([sınırlar](https://docs.struct.ai/self-hosting/limits.md)). VictoriaLogs MCP listesinde yok ([README](https://github.com/VictoriaMetrics/mcp-victorialogs/blob/main/README.md)).
4. **Kalıbı sorgu anında örneklemle çıkarmak yüksek hacimde nadir hatayı kaçırıyor.** Bir kullanıcı ölçümünde ClickStack'in 10.000 satırlık örneklemi log türlerinin ortalama %51'ini buldu, tüm satırlar taranınca oran %81 oldu ([#3921](https://github.com/ClickHouse/ClickStack/issues/3921), açık). Bizim için sonuç: kalıp kimliğini **alım anında** üretmek [Çıkarım].
5. **Motor seçimi ölçeğe göre değişiyor.** ClickHouse'un ücretsiz sürümünde replikasyon, parçalama ve S3 var. VictoriaLogs'ta küme içi replikasyon yok ve S3 henüz çıkmadı. Buna karşılık VictoriaLogs kurması ve işletmesi çok daha hafif. Ayrıntı bölüm 5 ve 6'da.
6. **.NET için hazır yol OTLP.** Serilog'un OpenTelemetry sink'i Apache-2.0 ve OTLP gRPC/HTTP'ye yazıyor ([depo](https://github.com/serilog/serilog-sinks-opentelemetry)). Üç rakibin de kendi .NET SDK'sı belgelerinde görülmedi.

### Özet tablo

| Konu | ClickStack | Struct (self-host) | VictoriaLogs |
|---|---|---|---|
| Lisans | [MIT](https://github.com/ClickHouse/ClickStack/blob/main/LICENSE) | [MIT](https://github.com/struct-dot-ai/struct) | [Apache-2.0](https://github.com/VictoriaMetrics/VictoriaLogs) |
| Olgunluk | [~10.170 yıldız](https://github.com/ClickHouse/ClickStack) | [v0.1.0, ~24 yıldız](https://github.com/struct-dot-ai/struct) | [v1.56.0, ~2.658 yıldız](https://github.com/VictoriaMetrics/VictoriaLogs) |
| En küçük kurulum | [1 konteyner, test için](https://github.com/ClickHouse/ClickStack/blob/main/README.md) | [1 konteyner, deneme için](https://docs.struct.ai/self-hosting/running.md) | [1 dosya / 1 konteyner](https://docs.victoriametrics.com/victorialogs/quickstart/) |
| Compose / standart | [4 servis](https://github.com/ClickHouse/ClickStack/blob/main/docker-compose.yml) | [2 konteyner](https://docs.struct.ai/self-hosting/running.md) | 1, uyarı için ek süreçler ([vmalert](https://docs.victoriametrics.com/victorialogs/vmalert/)) |
| Motor | ClickHouse + MongoDB | ClickHouse + PostgreSQL | Kendi motoru |
| MCP | [Yerleşik, ~34 araç](https://github.com/ClickHouse/ClickStack/blob/main/MCP.md) | [Yerleşik](https://docs.struct.ai/self-hosting/mcp.md) | [Ayrı sunucu, 13 araç](https://github.com/VictoriaMetrics/mcp-victorialogs/blob/main/README.md) |
| MCP yanıt sınırı | [50.000 karakter, kırparak](https://github.com/ClickHouse/ClickStack/blob/main/packages/api/src/utils/trimToolResponse.ts) | Belgede görülmedi | [16 MiB, aşınca hata](https://github.com/VictoriaMetrics/mcp-victorialogs/blob/main/README.md) |
| Kalıp gruplama | [Drain, örneklemle](https://clickhouse.com/docs/clickstack/features/event-patterns.md) | [Şablon alanı](https://docs.struct.ai/observability/query-language.md) | [`collapse_nums`](https://docs.victoriametrics.com/victorialogs/logsql/#collapse_nums-pipe) |

---

## 2. ClickStack / HyperDX

### Lisans ve açık olmayanlar

- `hyperdxio/hyperdx` adresi artık `ClickHouse/ClickStack` deposuna gidiyor: https://github.com/ClickHouse/ClickStack
- Lisans MIT, telif sahibi DeploySentinel, Inc.: https://github.com/ClickHouse/ClickStack/blob/main/LICENSE
- Yalnızca bulutta olanlar:
  - Anomali tespitli uyarı, Slack API ve PagerDuty bağlantısı. Açık sürümde Slack webhook ve genel webhook var: https://clickhouse.com/docs/clickstack/features/alerts.md
  - Alım ve sorgu yükünü ayıran "Warehouses": https://clickhouse.com/docs/clickstack/managing/estimating-resources.md
- AI notebook'lar yönetilen ürün sayfasında tanıtılıyor: https://clickhouse.com/cloud/clickstack . Açık sürümde olup olmadığı **DOĞRULANAMADI** (bakılan: README, MCP.md, ürün sayfası).
- Rol eksiği: salt okunur/yönetici kullanıcı isteği açık: https://github.com/ClickHouse/ClickStack/issues/2395

### Kurulum

- Tek konteyner: `docker run -p 8080:8080 -p 4317:4317 -p 4318:4318 docker.clickhouse.com/clickhouse/clickstack-all-in-one`. Test için en az 4 GB RAM ve 2 çekirdek isteniyor. İçinde ClickHouse, arayüz, OTel collector ve MongoDB var: https://github.com/ClickHouse/ClickStack/blob/main/README.md
- Bu imaj üretim için önerilmiyor: https://clickhouse.com/docs/use-cases/observability/clickstack/deployment
- Compose dört servis açıyor: MongoDB, OTel collector, uygulama, ClickHouse: https://github.com/ClickHouse/ClickStack/blob/main/docker-compose.yml
- Compose hata toleransı vermiyor. Kubernetes üretimi için Helm öneriliyor: https://clickhouse.com/docs/use-cases/observability/clickstack/deployment
- Sıkıştırılmış imaj boyutu (2.49.0): all-in-one 566 MB ([Docker Hub](https://hub.docker.com/r/clickhouse/clickstack-all-in-one/tags)), uygulama 142 MB ([Docker Hub](https://hub.docker.com/r/clickhouse/clickstack/tags)), collector 103 MB ([Docker Hub](https://hub.docker.com/r/clickhouse/clickstack-otel-collector/tags)).
- MongoDB zorunlu; panolar, uyarılar ve kullanıcılar orada duruyor: https://clickhouse.com/docs/clickstack/architecture.md . PostgreSQL desteği isteniyor: https://github.com/ClickHouse/ClickStack/issues/2090
- Anonim kullanım istatistiği varsayılan açık, `USAGE_STATS_ENABLED=false` ile kapanıyor: https://github.com/ClickHouse/ClickStack/blob/main/README.md

### Fiyat

- Açık sürüm ücretsiz.
- Yönetilen sürüm: sıkıştırılmamış GB başına 0,20 $ (beta indirimiyle 0,10 $), 30 gün saklama, aylık alt sınır yok: https://clickhouse.com/cloud/clickstack

### Alım ve SDK'lar

- SDK listesi: Browser, Node.js, NestJS, Next.js, Deno, Python, Go, Java, Elixir, Ruby, React Native, AWS Lambda. **.NET bu listede yok**: https://clickhouse.com/docs/clickstack/ingesting-data/sdks/index.md
- README .NET'i OpenTelemetry üzerinden destekli sayıyor: https://github.com/ClickHouse/ClickStack/blob/main/README.md
- Serilog adı ClickStack belgelerinde görülmedi. Serilog'un OTLP sink'i ile bağlanması beklenir [Çıkarım]: https://github.com/serilog/serilog-sinks-opentelemetry . Bu sink'in geliştirmesi ana `serilog/serilog` deposuna taşınmış (aynı sayfa).

### Arama, uyarı, kalıp

- Lucene benzeri arama veya SQL, `sütun:değer`, doğal dilde zaman, histogram, yan filtre ve canlı akış: https://clickhouse.com/docs/clickstack/features/search.md
- Uyarı: arama sayısı ve pano karosu üzerinden: https://clickhouse.com/docs/clickstack/features/alerts.md . Çok koşullu uyarı yok: https://clickhouse.com/docs/clickstack/faq.md
- Kalıp: Drain kümeleme. Üretici daraltılmış aramada iyi çalıştığını söylüyor: https://clickhouse.com/docs/clickstack/features/event-patterns.md

### MCP

Adres `/api/mcp`, Streamable HTTP, Bearer anahtarı. Kaynak: https://github.com/ClickHouse/ClickStack/blob/main/MCP.md . Araçlar (hepsi `clickstack_` önekli):

- **Keşif:** list_sources, describe_source, describe_table, list_metrics, describe_metric
- **Kaynak yönetimi:** save_source, delete_source
- **Sorgu:** search, table, timeseries, sql, promql, service_health
- **Analiz:** event_patterns, event_deltas, emerging_signals, trace_waterfall, trace_top_time_consuming_ops
- **Pano:** get/save/delete_dashboard, query_tile, query_tiles
- **Kayıtlı arama:** get/save/delete_saved_search
- **Uyarı:** get/save/delete_alert, silence_alert, unsilence_alert, get/save/delete_webhook

Token ve maliyet sınırları:

- Yanıt 50.000 karakterde kırpılıyor. Kırpma sıralı yapılıyor ve modele not düşülüyor: https://github.com/ClickHouse/ClickStack/blob/main/packages/api/src/utils/trimToolResponse.ts
- `search` varsayılan 50, en çok 200 satır. `denoise` örneklemin %5'inden fazlasını tutan kalıpları atıyor: https://github.com/ClickHouse/ClickStack/blob/main/packages/api/src/mcp/tools/query/search.ts
- Sorgu zaman aşımı 30 sn: https://github.com/ClickHouse/ClickStack/blob/main/packages/api/src/mcp/utils/timeout.ts
- Kullanıcı başına dakikada 600 istek: https://clickhouse.com/docs/clickstack/mcp.md
- [Üretici iddiası] Genel ClickHouse MCP'sine göre %17 daha doğru, %25 daha az araç çağrısı: https://clickhouse.com/cloud/clickstack

İstenen yetenekler:

| Yetenek | Durum |
|---|---|
| "Yeni ne çıktı" | Var: `emerging_signals` iki pencereyi karşılaştırıp NEW/GONE kalıp veriyor. Pencereleri çağıran belirliyor: [kaynak](https://github.com/ClickHouse/ClickStack/blob/main/packages/api/src/mcp/tools/query/emergingSignals.ts) |
| Deploy eşlemesi | Kısmen: `service.version` ilk göründüğünde grafiğe çizgi çiziyor. Gerçek deploy kaydı değil, varsayılan kapalı: [belge](https://clickhouse.com/docs/clickstack/features/dashboards/release-markers.md) |
| Commit eşlemesi | Bakılan belgelerde ve MCP araç listesinde görülmedi |
| Sır/PII maskeleme | Log gövdesi için görülmedi (bakılan: MCP kaynak dosyalarının bir kısmı, collector sayfası). Webhook adresi maskeleniyor: [MCP.md](https://github.com/ClickHouse/ClickStack/blob/main/MCP.md) |
| Geçmiş çözümlerin hafızası | [MCP araç listesinde](https://github.com/ClickHouse/ClickStack/blob/main/MCP.md) görülmedi |

### Güçlü ve zayıf yanlar

Güçlü: olgun arayüz, geniş SDK listesi, zengin MCP, MIT lisans, arkasında ClickHouse şirketi.

Zayıf (kanıtlı):

- Örneklem nadir log türlerini kaçırıyor: https://github.com/ClickHouse/ClickStack/issues/3921 (açık)
- 1.337 gruplu bir uyarı günde ~1,9 milyon geçmiş satırı üretti, sorgu 241 sn'ye çıktı ve uygulama çöktü: https://github.com/ClickHouse/ClickStack/issues/3508 (kapalı)
- Collector'ın bellek sınırı 1.500 MiB'a sabitti, büyük pod'larda ölçeklenmiyordu: https://github.com/ClickHouse/ClickStack/issues/2145 (kapalı)
- Arama sayfası tarayıcıda dakikada ~350 MB bellek sızdırdı: https://github.com/ClickHouse/ClickStack/issues/3187 (kapalı)
- Güvenlik sıkılaştırma listesi açık: https://github.com/ClickHouse/ClickStack/issues/3491

### Ödünç alınacaklar

- Yanıtı sıralı kırpma ve modele "neyi kestim" notu.
- `denoise` ve NEW/GONE karşılaştırması.
- Her sorguda okunan satır, bayt ve süreyi döndürmek ([MCP.md](https://github.com/ClickHouse/ClickStack/blob/main/MCP.md)).

---

## 3. Struct (struct.ai)

### Ne değişti

- Şirket nöbetçi AI aracıyla başladı: https://www.ycombinator.com/launches/PeZ-struct-automate-your-on-call-runbook . Bugün kendini kodlama ajanları için gözlemlenebilirlik platformu olarak sunuyor: https://struct.ai
- Sunucu Rust ile yazılmış, veriyi ClickHouse'ta, durumu PostgreSQL'de tutuyor. Lisans MIT: https://github.com/struct-dot-ai/struct

### Açık olmayanlar

Kaynak: https://docs.struct.ai/self-hosting/limits.md

- Struct Agent (AI SRE), issue, inceleme, hafıza ve otomasyon araçları yalnızca bulutta.
- Deploy uç noktaları self-host'ta 501 (`not_built_yet`) dönüyor.
- MCP için OAuth yok.
- Belgeler çelişkili: bu sayfa "web arayüzü yok, kullanıcı hesabı yok" diyor, hızlı başlangıç ikisini de anlatıyor: https://docs.struct.ai/self-hosting/quick-start.md . Hangisi güncel: **DOĞRULANAMADI** (kurulmadı).

### Kurulum

Kaynak: https://docs.struct.ai/self-hosting/running.md

- Hepsi bir arada: 1 konteyner. İçindeki ClickHouse yalnızca denemek için.
- Standart: ClickHouse dışarıda, 2 konteyner.
- Ölçekli: PostgreSQL ve ClickHouse dışarıda, N kopya, isteğe bağlı Kafka.
- Replike ClickHouse kümesi ve ClickHouse Cloud için üretici "kimsenin çalıştırmadığı biçimler" diyor.
- Ham veri 30 gün, saatlik özet 365 gün. Ayarı yok. TLS yok.
- İmaj 450 MB (sıkıştırılmış): https://hub.docker.com/r/structai/struct/tags

### Fiyat

Ücretsiz 10 GB/ay. Team 40 $/ay, 100 GB dahil, sonrası GB başına 0,40 $. Struct Agent ayda 200 $ ek: https://struct.ai/#pricing

### Alım ve SDK

- Kendi SDK'ları Python ve Node/TypeScript. Go, Rust, Ruby geliştirme aşamasında: https://github.com/struct-dot-ai/struct/blob/main/README.md
- Diğer diller OTLP/HTTP ile. gRPC yok, gövde sınırı 2 MiB: https://docs.struct.ai/observability/instrumentation/opentelemetry.md . .NET bu yoldan bağlanır [Çıkarım]. Serilog adı görülmedi.
- **Observations:** ajan, çalışan koda yeniden deploy etmeden log ekleyebiliyor: https://docs.struct.ai/observability/instrumentation.md . Self-host'ta şu an çalışmıyor: https://docs.struct.ai/self-hosting/limits.md

### Sorgu, kalıp, uyarı

- Sorgu JSON belgesi. Varsayılan 100, en çok 1.000 satır. `template` alanı UUID, IP ve rakam içeren kelimeleri maskeliyor. Belgede "bugün ilk kez görülen hatalar" örnek sorgusu var: https://docs.struct.ai/observability/query-language.md
- Sınırlar: dakikada 300 sorgu, 4 eşzamanlı, sorgu başına 30 sn ve 10 GB okuma: https://docs.struct.ai/observability/query.md
- Uyarı: eşik, şablon, anomali, SLO ve geçmişe dönük önizleme: https://docs.struct.ai/self-hosting/monitors-and-alerts.md

### MCP

Self-host araçları (https://docs.struct.ai/self-hosting/mcp.md):

- **Telemetri:** describe_telemetry, query_telemetry, condition_guide
- **Monitör:** list_monitors, get_monitor, get_monitor_timeseries, list_monitor_templates, list_monitor_firings, get_monitor_firing, preview_monitor, create/update/delete_monitor, silence/unsilence_monitor, resolve_monitor_firing
- **Bildirim grubu:** list/get/create/update/delete/test_notification_group, list_notification_group_monitors
- **Observations:** list_observation_scopes, observations_status, get_observation, observations_history, validate/draft/diff/publish/verify_observations, preview_observations, get_observation_preview, list_observation_previews, stop_observation_preview

Yalnızca bulutta:

- `list_deployments`, yayındaki ve önceki SHA ile: https://docs.struct.ai/mcp/tools/deployments.md . Veri, repository/sha/environment alan bir API ile geliyor: https://docs.struct.ai/reference/deployments-api.md
- Issue ve inceleme araçları: https://docs.struct.ai/mcp/tools/issues-and-investigations.md
- Issue'lar PR'ı "sebep" veya "çözüm" diye bağlıyor ve hata dönerse yeniden açılıyor: https://docs.struct.ai/agent/jobs/issues.md
- Hafıza dosyası `STRUCT.md`, en çok 4.000 token: https://docs.struct.ai/agent/memories.md

Yanıt boyutu/token sınırı ve sunucu tarafında PII maskeleme belgelerde görülmedi (bakılan: mcp.md, limits.md, query.md, security.md).

### Güçlü ve zayıf yanlar

Güçlü: deploy, issue ve hafıza zinciri iyi tasarlanmış. [Üretici iddiası] Olay başına ek yük 1,50 µs, OTel'de 9,89 µs: https://github.com/struct-dot-ai/struct/blob/main/README.md

Zayıf:

- v0.1.0, birkaç günlük sürüm. Geniş satırlarda bellek sınırı sorunu kayıtlı: https://github.com/struct-dot-ai/struct/issues/176
- Kafka olmadan çökmede son saniyelerin verisi kayboluyor: https://docs.struct.ai/self-hosting/kafka.md
- En değerli AI özellikleri bulutta kalıyor.

### Ödünç alınacaklar

- Deploy API'si (repo, sha, ortam, tekrar anahtarı) ve CI adımı.
- PR'ı sebep/çözüm olarak bağlama, tekrar edince yeniden açma. Biz bunu açık sürümde vermeliyiz [Çıkarım].
- Anahtarın izni olmayan aracı MCP listesinde göstermemek.

---

## 4. VictoriaLogs ve MCP sunucusu

### Lisans ve açık olmayanlar

- Apache-2.0: https://github.com/VictoriaMetrics/VictoriaLogs . Küme modu da açık sürümde: https://docs.victoriametrics.com/victorialogs/cluster/
- mTLS Enterprise'da (aynı küme sayfası). Kiracı istatistiği ve kotası gibi planlar yol haritasında: https://docs.victoriametrics.com/victorialogs/roadmap/
- Enterprise fiyatı yayımlanmıyor, "bize ulaşın" deniyor: https://victoriametrics.com/products/enterprise/

### Kurulum

- Tek dosya, sıfır ayar: https://docs.victoriametrics.com/victorialogs/quickstart/
- İmaj 14 MB (v1.56.0, sıkıştırılmış): https://hub.docker.com/r/victoriametrics/victoria-logs/tags
- Uyarı için ayrı `vmalert` ve Alertmanager gerekiyor. Uyarı durumunu saklamak için bir de metrik deposu gerekiyor: https://docs.victoriametrics.com/victorialogs/vmalert/
- Kimlik doğrulama için `vmauth` vekili gerekiyor: https://docs.victoriametrics.com/victorialogs/security-and-lb/

### Alım

- Elasticsearch bulk, JSON satır, Loki, OTLP, Datadog, Splunk, journald, syslog: https://docs.victoriametrics.com/victorialogs/data-ingestion/
- Kendi dil SDK'sı belgelerde görülmedi. Serilog için OTLP yolu uygun görünüyor [Çıkarım].

### Arama, uyarı, kalıp

- Tüm alanlar otomatik indeksleniyor, şema yok. Kayıt en çok 2 MB, 2.000 alan: https://docs.victoriametrics.com/victorialogs/faq/
- Canlı akış 1.000 log/sn'ye kadar öneriliyor: https://docs.victoriametrics.com/victorialogs/querying/#live-tailing
- `collapse_nums` sayı, UUID, IP ve tarihi yer tutucuya çeviriyor: https://docs.victoriametrics.com/victorialogs/logsql/#collapse_nums-pipe . Gerçek kalıp kümeleme isteği açık: https://github.com/VictoriaMetrics/VictoriaLogs/issues/1082 . Arayüzde kalıba göre gruplama isteği de açık: https://github.com/VictoriaMetrics/VictoriaLogs/issues/518
- `hidden_fields_filters` ile alan gizlenebiliyor, PII için işe yarar: https://docs.victoriametrics.com/victorialogs/querying/#hidden-fields

### MCP

- Apache-2.0, salt okunur. Araçlar: documentation, facets, field_names, field_values, flags, hits, query, stats_query, stats_query_range, stream_field_names, stream_field_values, stream_ids, streams. VictoriaMetrics Cloud için ek araçlar var: https://github.com/VictoriaMetrics/mcp-victorialogs/blob/main/README.md
- `query` varsayılan 1.000 satır ve ham metin döndürüyor: https://github.com/VictoriaMetrics/mcp-victorialogs/blob/main/cmd/mcp-victorialogs/tools/query.go
- Yanıt sınırı 16 MiB. Aşınca kırpmıyor, hata veriyor (README). Token açısından zayıf [Çıkarım].
- Kalıp, deploy, "yeni çıkan", maskeleme ve hafıza aracı listede yok.
- Gerçek kullanım: Customer.io ajanları bu MCP üzerinden log sorguluyor: https://customer.io/learn/how-we-work/ai-agents-production-logs

### Güçlü ve zayıf yanlar

Güçlü: çok küçük, kurması kolay, az bellek kullanıyor. TrueFoundry'den bir mühendisin testinde aynı donanımda bellek ~1,3 GB, Loki 6–7 GB; disk %37 daha az: https://dev.to/sachincool/victorialogs-vs-loki-real-world-benchmarking-results-26bg (tek ekip, tek iş yükü).

Zayıf: küme içi replikasyon yok, S3 yok, hız sınırı yok, uyarı için ek süreçler gerekiyor. Kanıtlar bölüm 6'da.

### Ödünç alınacaklar

- Tek dosya ve sıfır ayar deneyimi.
- `facets` ve `hits`: ham log vermeden özet döndüren araçlar.
- Disk doluluk yüzdesine göre saklama.

---

## 5. Depolama motoru: ClickHouse ve VictoriaLogs

| Konu | ClickHouse | VictoriaLogs |
|---|---|---|
| Lisans | [Apache-2.0](https://github.com/ClickHouse/ClickHouse) | [Apache-2.0](https://github.com/VictoriaMetrics/VictoriaLogs) |
| Bellek | [32 GB+ öneriliyor. 16 GB altında bellek hatası olabilir. 2 GB ayarla mümkün, alım yavaş](https://clickhouse.com/docs/guides/oss/best-practices/tips.md) | Kesin alt sınır verilmiyor. [Raspberry Pi'da çalışır](https://docs.victoriametrics.com/victorialogs/) [Üretici iddiası] |
| Bellek/disk oranı | [Uzun saklamada 1:100–1:130](https://clickhouse.com/docs/guides/oss/best-practices/sizing-and-hardware-recommendations.md) | [RAM ve CPU'nun %50'si, diskin %20'si boş kalsın](https://docs.victoriametrics.com/victorialogs/#capacity-planning) |
| İmaj (sıkıştırılmış) | [~250–296 MB](https://hub.docker.com/r/clickhouse/clickhouse-server/tags) | [14 MB](https://hub.docker.com/r/victoriametrics/victoria-logs/tags) |
| Alım | [HTTP 8123](https://clickhouse.com/docs/concepts/features/connect-to-clickhouse/protocols/http/index.md) ve kendi protokolü. OTLP için collector gerekiyor ([ClickStack örneği](https://clickhouse.com/docs/clickstack/ingesting-data/collector.md)) | [OTLP dahil 8+ biçim doğrudan](https://docs.victoriametrics.com/victorialogs/data-ingestion/) |
| Tam metin arama | [Text index, 26.2'den beri kararlı](https://clickhouse.com/docs/reference/engines/table-engines/mergetree-family/textindexes.md). Tümce araması beta | [Tüm alanlarda otomatik bloom filtre](https://docs.victoriametrics.com/victorialogs/faq/) |
| Şema | Biz tasarlarız | Şema yok |
| Canlı akış | Log için hazır uç nokta belgelerde görülmedi. Yoklama gerekir [Çıkarım] | [`/select/logsql/tail`](https://docs.victoriametrics.com/victorialogs/querying/#live-tailing) |
| Saklama | [TTL. Bölüm anahtarı uyarsa bölümün tamamı düşer](https://clickhouse.com/docs/concepts/features/operations/delete/ttl.md) | [Günlük bölüm, varsayılan 7 gün, disk sınırı](https://docs.victoriametrics.com/victorialogs/#retention) |
| Farklı kayıtlara farklı süre | TTL satır koşuluyla mümkün [Çıkarım, denenmedi] | Belgede görülmedi (bakılan: README, küme, yol haritası) |
| Silme | [Hafif silme, mutasyon, bölüm düşürme](https://clickhouse.com/docs/concepts/features/operations/delete/overview.md) | [`/delete/run_task`, bayrak ister. Veriyi yeniden yazar, sık kullanım önerilmiyor](https://docs.victoriametrics.com/victorialogs/#how-to-delete-logs) |
| Kalıp | SQL ile kendimiz kurarız ([örnek](https://github.com/ClickHouse/ClickStack/issues/3921)) | [`collapse_nums`](https://docs.victoriametrics.com/victorialogs/logsql/#collapse_nums-pipe) |

Text index notu: `NOT IN` ve `NOT LIKE` bu indeksi kullanamıyor: https://clickhouse.com/docs/reference/engines/table-engines/mergetree-family/textindexes.md

---

## 6. Çok yüksek hacim ve trafik

### 6.1 Yatay ölçekleme ve replikasyon (ücretsiz sürüm)

**ClickHouse**

- Parçalama ve replikasyon açık sürüm kılavuzunda birlikte anlatılıyor: https://clickhouse.com/docs/guides/oss/deployment-and-scaling/examples/2-shards-2-replicas.md
- Replikasyon ClickHouse Keeper istiyor: https://clickhouse.com/docs/reference/engines/table-engines/mergetree-family/replication.md . Üretimde Keeper'ın ayrı sunucuda veya diskte olması öneriliyor: https://clickhouse.com/docs/guides/oss/best-practices/tips.md
- Otomatik parça dengeleme yok: https://clickhouse.com/docs/guides/oss/deployment-and-scaling/scaling-clusters.md
- Depolama ve hesaplamayı ayıran SharedMergeTree için Cloud'a yönlendiriliyor: https://clickhouse.com/docs/guides/oss/deployment-and-scaling/separation-storage-compute.md

**VictoriaLogs**

- `vlinsert`, `vlselect` ve `vlstorage` ayrı ayrı büyütülebiliyor. Alım ve sorgu düğümlerini ayırmak öneriliyor: https://docs.victoriametrics.com/victorialogs/cluster/
- **Küme içinde replikasyon yok.** Yüksek erişilebilirlik için vlagent ile iki ayrı küme besleniyor: https://docs.victoriametrics.com/victorialogs/cluster/#replication , https://docs.victoriametrics.com/victorialogs/cluster/#high-availability . Yani tam yedeklilik iki kat donanım demek [Çıkarım].
- Bir `vlstorage` düşerse sorgu varsayılan olarak 502 dönüyor. Kısmi yanıt açılabiliyor: https://docs.victoriametrics.com/victorialogs/querying/#partial-responses
- Otomatik dengeleme yok: https://docs.victoriametrics.com/victorialogs/cluster/#rebalancing

**ClickStack**: ölçek ClickHouse'a bağlı. **Struct**: birden çok kopya ve Kafka ile büyüyor, ama replike ClickHouse'u kimse denememiş (https://docs.struct.ai/self-hosting/running.md).

### 6.2 Yayımlanmış üretim hacimleri

| Kim | Motor | Hacim | Not |
|---|---|---|---|
| [ClickHouse LogHouse](https://clickhouse.com/blog/a-quadrillion-rows-across-the-three-cloud-scaling-loghouse) (Haziran 2026) | ClickHouse **Cloud** | 431 PiB ham, 27 PiB disk, tepe 190 milyon satır/sn | [Üretici iddiası]. Verinin çoğu kendi sistem tabloları, OTel payı 95 PiB. Açık sürümü kanıtlamaz |
| [OpenAI](https://clickhouse.com/blog/why-openai-uses-clickhouse-for-petabyte-scale-observability) | ClickHouse | Günde petabaytlar, 90 parça × 2 kopya | Üretici blogunda. Kendi sunucusu mu bulut mu, yazıda belirsiz |
| [Cloudflare HTTP analitiği](https://blog.cloudflare.com/http-analytics-for-6m-requests-per-second-using-clickhouse/) | ClickHouse | Tüm hatlar 11 milyon satır/sn, 36 düğüm, 3 kopya | Eski yazı. Log değil analitik. Rakamlar arama özetinden, yazının tamamı okunmadı |
| [Cloudflare log](https://blog.cloudflare.com/log-analytics-using-clickhouse/) (2022) | ClickHouse | Belge başına 600 bayttan satır başına 60 bayta | Elasticsearch'ten geçiş |
| [Customer.io](https://customer.io/learn/how-we-work/ai-agents-production-logs) (2026) | VictoriaLogs | Günde 52 milyar log, 59 TiB. 776 GiB RAM, 336 çekirdek | Müşterinin kendi yazısı. Ortalama ~600 bin log/sn [Çıkarım]. Sayfadaki 30 günlük toplam (520 milyar) günlük sayıyla uyuşmuyor |
| [#1837'yi açan kullanıcı](https://github.com/VictoriaMetrics/VictoriaLogs/issues/1837) | VictoriaLogs kümesi | ~220 bin satır/sn | Issue içinde geçen değer |

Sonuç: iki motor da yüksek hacimde üretimde. Petabayt/gün düzeyi yalnızca ClickHouse için yayımlanmış görünüyor; VictoriaLogs için benzeri bulunamadı (tek web araması ve üretici belgeleri). Airwallex'in VictoriaLogs örneği var ama sayfa otomatik okumayı engelledi, rakamları **DOĞRULANAMADI**: https://victoriametrics.com/case-studies/airwallex/

ClickStack boyutlandırma modeli: 10 MB/sn alım için 1 vCPU. 100 MB/sn için toplam 40 CPU: https://clickhouse.com/docs/clickstack/managing/estimating-resources.md [Üretici iddiası]

### 6.3 Yüksek çeşitlilik (kardinalite)

- VictoriaLogs: sıradan alanlarda sorun yok. `trace_id` gibi alanlar **stream** alanı yapılmamalı: https://docs.victoriametrics.com/victorialogs/keyconcepts/#high-cardinality . Yanlış stream seçimine karşı koruma isteği açık: https://github.com/VictoriaMetrics/VictoriaLogs/issues/1062
- ClickHouse: Cloudflare, 1.000'den fazla alanda dinamik sütun yerine tipli dizi öneriyor. Tek bir kötü uygulama kümeyi zorlayabiliyor: https://blog.cloudflare.com/log-analytics-using-clickhouse/ . ClickStack öznitelikleri Map sütununda tutuyor ve text index ekliyor: https://clickhouse.com/docs/clickstack/managing/performance-tuning.md
- Uyarılarda da sorun çıkıyor: ClickStack'te 1.337 gruplu tek uyarı uygulamayı çökertti: https://github.com/ClickHouse/ClickStack/issues/3508

### 6.4 Geri basınç ve yazma sınırları

**ClickHouse**

- Bir bölümde 1.000 aktif parçada yazma yavaşlatılıyor, 3.000'de "Too many parts" hatası veriliyor: https://clickhouse.com/docs/reference/settings/merge-tree-settings/parts-to.md
- Öneri: 10.000–100.000 satırlık paketler, saniyede yaklaşık bir yazma: https://clickhouse.com/docs/concepts/best-practices/selecting-an-insert-strategy.md
- Paketleme yapılamıyorsa `async_insert=1, wait_for_async_insert=1`. `wait_for_async_insert=0` "çok riskli" deniyor; hata görünmez ve geri basınç kaybolur (aynı sayfa).
- LogHouse'da küçük yazmalar saniyede binlerce parça üretti, async insert düzeltti. Aylık bölümler de sorun çıkardı, günlük bölüme geçildi: https://clickhouse.com/blog/a-quadrillion-rows-across-the-three-cloud-scaling-loghouse

**VictoriaLogs**

- Eşzamanlı yazma `-maxConcurrentInserts` ile sınırlı: https://docs.victoriametrics.com/victorialogs/roadmap/ . Log/sn veya MB/sn sınırı isteği açık: https://github.com/VictoriaMetrics/VictoriaLogs/issues/887
- vlagent diske tampon yazıyor. Disk sınırı dolunca en eski veriyi atıyor: https://docs.victoriametrics.com/victorialogs/vlagent/

**Collector katmanı**

- ClickHouse'un kendi deneyiminde OTel collector'lar 2 milyon log/sn için 800'den fazla çekirdek harcadı ve ani yükte log düşürdü: https://clickhouse.com/blog/scaling-observability-beyond-100pb-wide-events-replacing-otel [Üretici iddiası]. Darboğaz motordan önce collector olabilir [Çıkarım].
- LogHouse uzun kesintiler için S3'e taşma ekledi, böylece kayıp yerine gecikme oluyor: https://clickhouse.com/blog/a-quadrillion-rows-across-the-three-cloud-scaling-loghouse

### 6.5 Nesne depolama (S3)

- ClickHouse: açık sürümde S3 diski var, ama yönetimi "daha karmaşık" deniyor. S3 yaşam döngüsü kuralı tabloyu bozabilir: https://clickhouse.com/docs/guides/oss/deployment-and-scaling/separation-storage-compute.md . Eski veri TTL ile soğuk diske taşınabiliyor: https://clickhouse.com/docs/concepts/features/operations/delete/ttl.md
- VictoriaLogs: **yayımlanmış sürümde yok.** Çalışma sürüyor: https://github.com/VictoriaMetrics/VictoriaLogs/pull/1155 (açık). Ekip 2026-12-11'de "önce deneysel çıkabilir, tam sürüm 2027 ilk çeyrekte beklenir" dedi; bu söz değil, beklenti. Test eden bir kullanıcı 2026-11-22'de S3'te tutarsız bölüm bildirdi: https://github.com/VictoriaMetrics/VictoriaLogs/issues/48
- VictoriaLogs'ta bugün NVMe'den HDD'ye elle bölüm taşımak mümkün: https://docs.victoriametrics.com/victorialogs/ . Otomatik katman isteği açık: https://github.com/VictoriaMetrics/VictoriaLogs/issues/7

### 6.6 Yük altında bilinen arızalar

**ClickHouse**

| Belirti | Kaynak | Durum |
|---|---|---|
| 100–200 bin span/sn'de birleştirme yetişmedi, "too many parts", TTL 2–3 gün gecikti (3 parça × 2 kopya) | [#95158](https://github.com/ClickHouse/ClickHouse/issues/95158) | kapalı |
| Birleştirme yazmaya yetişmiyor (operatör kurulumu) | [#86927](https://github.com/ClickHouse/ClickHouse/issues/86927) | kapalı |
| Tümce destekli text index yazma belleğini %78'e kadar artırdı | [#124257](https://github.com/ClickHouse/ClickHouse/issues/124257) | kapalı |
| Text index'li birleşen parçalar elektrik kesintisinde bozuldu | [#111269](https://github.com/ClickHouse/ClickHouse/issues/111269) | kapalı |
| Kopya klonlanırken çökme, kopyayı kalıcı salt okunur bıraktı | [#111660](https://github.com/ClickHouse/ClickHouse/issues/111660) | açık |
| Bloom filtre üretimi CPU'nun yarısından fazlasını yedi (OpenAI) | [blog](https://clickhouse.com/blog/why-openai-uses-clickhouse-for-petabyte-scale-observability) | düzeltildi |

**VictoriaLogs**

| Belirti | Kaynak | Durum |
|---|---|---|
| Geniş canlı akış, ~220 bin satır/sn'de vlselect'i bir saniyede bellekten düşürdü | [#1837](https://github.com/VictoriaMetrics/VictoriaLogs/issues/1837) | v1.54.0'da düzeltildi |
| OTLP alımında vlinsert belleği 3,5 GB'tan ~40 GB'a çıktı | [#1042](https://github.com/VictoriaMetrics/VictoriaLogs/issues/1042) | kapalı, düzeldiği kullanıcı tarafından teyit edilmedi |
| Bir vlstorage erişilemeyince tüm sorgular yavaşladı. Ekip ağ zaman aşımına bağladı | [#1001](https://github.com/VictoriaMetrics/VictoriaLogs/issues/1001) | kapalı |
| Bellek eşlemeli dosya sayısı çekirdek sınırını aşabiliyor | [#1991](https://github.com/VictoriaMetrics/VictoriaLogs/issues/1991) | açık |
| Sorgu başına bellek sınırı yok | [#2012](https://github.com/VictoriaMetrics/VictoriaLogs/issues/2012) | açık |
| Çok CPU, az bellekte vlinsert bellekten düşüyor | [#596](https://github.com/VictoriaMetrics/VictoriaLogs/issues/596) | açık |

---

## 7. Bizim ürün için öneriler [Çıkarım]

**Motor: ClickHouse, ince bir depolama arayüzünün arkasında.** Nedenler:

- Yüksek hacim artık zorunlu. Ücretsiz sürümde küme içi replikasyon ve S3 bugün yalnızca ClickHouse'ta var.
- "Yeni kalıp", deploy karşılaştırması ve özet tablolar SQL ile daha kolay kurulur.
- Bedeli: daha çok bellek, Keeper ve şema/parça ayarı. Küçük kurulum için VictoriaLogs daha iyi.
- VictoriaLogs'u ikinci sürücü yapmak mümkün, ama iki sorgu dili bakım yükü getirir. İlk sürümde önermiyoruz.
- Kararı değiştirecek şey: hedef kullanıcının çoğu tek küçük sunucuda çalışacaksa veya VictoriaLogs S3'ü kararlı çıkarırsa yeniden bakılmalı.

**Yüksek hacim için tasarım kuralları:**

1. Collector diske tampon yazsın, büyük paket göndersin, ClickHouse onayını beklesin.
2. Tampon dolunca istemciye 429 dönsün. Düşen log sayısı görünür bir metrik olsun.
3. Günlük bölüm ve bölüm düşürerek saklama kullanılsın.
4. Kalıp kimliği (`pattern_id`) alım anında üretilsin. "İlk görülme" küçük bir özet tabloda dursun. #3921'de anahtar sütun yazmaya %11 ek yük getirdi: https://github.com/ClickHouse/ClickStack/issues/3921
5. Canlı akışın sunucu tarafında satır ve bellek sınırı olsun.
6. Uyarı gruplarının sayısı sınırlı olsun.
7. Uygulama başına alan sayısı ve hız sınırı olsun.

**AI/MCP'de fark yaratacak yerler:**

1. Deploy kaydı (commit, sürüm, ortam) ve pencereyi kendisi kuran "bu deploy'dan sonra yeni çıkanlar" aracı.
2. Az sayıda araç ve özet önce: sayılar, kalıplar, sonra tek örnek. ClickStack'in 50.000 karakter sınırı bile büyük; varsayılanımız çok daha küçük olmalı.
3. Sır ve PII maskesi hem alımda hem MCP çıkışında açık gelsin.
4. Kalıba bağlı çözüm notu: hangi commit düzeltti, hata geri geldi mi.
5. .NET/Serilog için birinci sınıf paket ve belge.

Test edilmesi gerekenler: hedef donanımda ClickHouse alım hızı, text index'in bellek ve disk maliyeti, 2–4 GB RAM'de çalışma, düğüm kaybında veri kaybı.

---

## 8. Doğrulanamayanlar ve bakılan yerler

| Konu | Durum | Bakılan yer |
|---|---|---|
| ClickStack AI notebook'ları açık sürümde mi | DOĞRULANAMADI | README, MCP.md, ürün sayfası |
| Struct self-host web arayüzü ve hesap durumu | DOĞRULANAMADI, belgeler çelişkili | limits.md, quick-start.md |
| Airwallex VictoriaLogs rakamları | DOĞRULANAMADI | Vaka sayfası, iki yolla denendi |
| Açık sürüm ClickHouse ile günde petabayt | DOĞRULANAMADI | OpenAI ve LogHouse yazıları |
| VictoriaLogs'ta akış/kiracı başına saklama | Belgede görülmedi | README, küme, yol haritası |
| VictoriaLogs Enterprise fiyatı | Yayımlanmıyor | Enterprise sayfası |
| ClickStack ve Struct'ta log gövdesi maskeleme | Belgede görülmedi | Bölüm 2 ve 3'te listelendi |
| Üç ürünün gerçek token tüketimi | Ölçülmedi | - |

Issue ve yıldız sayıları 2026-12-22 tarihlidir. Blog yazılarının bir kısmı otomatik özetleme aracıyla okundu; kritik rakamlar yayına girmeden yazının kendisinden kontrol edilmeli.
