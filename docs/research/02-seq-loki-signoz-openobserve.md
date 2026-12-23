# Rakip araştırması: Seq, Loki, SigNoz, OpenObserve (kısaca Graylog, Parseable)

Tarih: 2026-12-22. Kaynak kuralı: satıcı dokümanı, fiyat sayfası, GitHub deposu, LICENSE dosyası, issue ve PR.

**Nasıl okunmalı**
- "Satıcı iddiası": ürünü satan firmanın kendi sayısı. Bağımsız doğrulama yok.
- "Dokümanda görülmedi": baktığım sayfada yok. Özelliğin hiç olmadığı anlamına gelmez.
- "DOĞRULANAMADI": aradım, birincil kaynakta kesin cevap bulamadım.
- Fiyat, küme ve kapasite sayılarının bir kısmı sayfanın ham metninde ayrıca kontrol edildi.
- MCP kodları, lisanslar, issue'lar ve Loki varsayılanları `gh api` ile ham metinden okundu. Doküman ve fiyat sayfaları özetleyen bir araçla okundu. Bir sayıya ticari karar bağlanacaksa sayfa bir kez elle açılmalı.
- Issue'lar tekil kullanıcı raporudur. Ürünün genel davranışını tek başına kanıtlamaz.

## 1. Karar için en önemli bulgular

1. **Token maliyetini araç listesi ve cevap boyutu belirliyor.** Parseable'ın testinde Grafana yığını deneme başına 259 bin, ClickHouse 93 bin, Parseable 61 bin giriş token'ı harcadı. Doğruluk benzerdi. Grafana'nın 22 aracı her turda 33–34 KB tekrar gönderildi. Satıcı iddiası, sentetik veri. Test mcp-grafana 2.1.1 ile yapıldı, güncel sürüm 2.10.0. https://www.parseable.com/blog/total-tokens-to-root-cause
2. **Satır limiti yetmiyor, bayt bütçesi gerekiyor.** SigNoz'un yedi günlük üretim verisinde, varsayılan 20 satırken bile Claude Code'daki `signoz_search_logs` cevaplarının %10,5'i 50 KB'ı aştı. https://github.com/SigNoz/signoz-mcp-server/pull/476
3. **İncelenen açık MCP sunucularında log içeriği için hazır maskeleme bulamadım.** Grafana bu isteği "not planned" diye kapattı ve işi ağ geçidine bıraktı. https://github.com/grafana/mcp-grafana/issues/1124 OpenObserve maskelemeyi ücretli sürüme koyuyor. https://openobserve.ai/docs/user-guide/account-administration/management/sensitive-data-redaction/
4. **"Deploy'dan beri yeni log deseni" özelliğini açık sürümlerin dokümanında görmedim.** Yakın karşılıklar ücretli veya ek ürün istiyor (Grafana Error Tracking, OpenObserve Enterprise). SigNoz'un kendi skill'i, MCP'de deployment aracı olmadığını yazıyor. https://github.com/SigNoz/agent-skills/blob/main/plugins/signoz/skills/signoz-investigating-alerts/SKILL.md
5. **Yük altında asıl risk sessiz kayıp.** OpenObserve'da veri yazılmadan 200 dönen açık bir issue var. https://github.com/openobserve/openobserve/issues/18198
6. **Lisans:** Loki, OpenObserve ve Parseable AGPL-3.0. SigNoz çekirdeği MIT, `ee/` klasörü ticari. Graylog SSPL. Seq kapalı kaynak. Bağlantılar aşağıda.

## 2. Karşılaştırma

| | Seq | Loki + Grafana | SigNoz | OpenObserve |
|---|---|---|---|---|
| Lisans | Kapalı, abonelik | AGPL-3.0 | MIT + ticari `ee/` | AGPL-3.0 + ayrı Enterprise |
| En küçük kurulum | 1 konteyner | 1 Loki, arayüz için ayrıca Grafana | 5 konteyner | 1 konteyner |
| Sorgu dili | Seq'e özel, SQL benzeri | LogQL | Query Builder, ClickHouse SQL | SQL, PromQL |
| Desen gruplama | Şablon hash'i (`@EventType`) | Drain, varsayılan kapalı | Yok, istek açık | Var, yalnız Enterprise/Cloud |
| Resmi MCP | 10 araç, yerel | 156 satırlık araç tablosu | 70 araç | ~138 araç, 8'i baştan görünür |
| MCP cevap bütçesi | Yalnız satır limiti | 16 KiB varsayılan | PR açık, birleşmemiş | Bayt sınırı dokümanda görülmedi |
| Ücretsiz yatay ölçek | Yok, Datacenter planı | Var | Var, kurulumu zor | Var |

Kaynaklar ilgili bölümlerdedir.

## 3. Seq (Datalust)

### Lisans ve fiyat
- Kapalı ürün. EULA abonelik lisansı veriyor ve kaynak kodu türetmeyi yasaklıyor. https://datalust.co/doc/eula-current.pdf (PDF'i arama özetinden okudum, güncelliği kontrol edilmeli.)
- Çevre araçlar açık: `seqcli` Apache-2.0. https://github.com/datalust/seqcli Serilog sink'i de Apache-2.0. https://github.com/datalust/serilog-sinks-seq
- Yıllık fiyat: Individual 0 $ (1 kullanıcı, 50 GB), Team 1.090 $ (10 kullanıcı, 100 GB), Standard 2.990 $ (sınırsız kullanıcı), Datacenter 10.990 $. https://datalust.co/pricing
- Kümeleme, denetim kaydı ve SCIM yalnız Datacenter'da. SSO bütün planlarda. https://datalust.co/pricing
- Abonelik biterse veri almaya devam ediyor ama arama kapanıyor. https://datalust.co/pricing

### Kurulum
- Tek `docker run`, tek konteyner. 80 arayüz ve API, 5341 yalnız veri girişi. https://datalust.co/docs/getting-started-with-docker
- Docker'da GELF için ayrı `datalust/seq-input-gelf` konteyneri gerekiyor. https://datalust.co/docs/using-gelf

### Veri girişi
- CLEF: `POST /ingest/clef`, satır başına bir JSON. Zorunlu tek alan `@t`. `@mt` mesaj şablonu, `@x` hata, `@tr`/`@sp` iz kimliği. https://datalust.co/docs/posting-raw-events
- OTLP: HTTP/protobuf ve gRPC var. HTTP/JSON henüz yok. gRPC TLS istiyor. https://datalust.co/docs/ingestion-with-opentelemetry
- .NET yolu en güçlüsü: Serilog, Microsoft.Extensions.Logging, NLog, log4net, OpenTelemetry. Ayrıca Node.js, Python, Java, Ruby, Go. https://datalust.co/docs/ai-coding-agents (kenar menüsü)

### Arama ve alarm
- Serbest metin yazılıyor. Geçerli ifade değilse metin araması yapılıyor. `/regex/`, `and/or/not` ve `ci` eki var. https://datalust.co/docs/query-syntax
- "Signal" kayıtlı ve indeksli filtredir. Performans sayfası önce signal kullanmayı öneriyor. https://datalust.co/docs/performance-troubleshooting
- Alarm, akış üzerinde bir sorgudur. `having` eşiği belirler, zaman gruplaması gürültüyü azaltır. https://datalust.co/docs/alerts

### Desen gruplama
- Her mesaj şablonu 32 bit hash alıyor (`@EventType`). Yapısal loglarda makine öğrenmesi gerekmeden gruplama sağlıyor. https://datalust.co/docs/query-syntax
- Düz metin loglar için Drain benzeri çıkarım dokümanda görülmedi. Bakılanlar: sorgu, alarm, yenilikler sayfaları.

### MCP ve agent skill
- 2026.1 ile planlandı. https://github.com/datalust/seqcli/issues/459 Yerel süreç olarak STDIO üzerinden çalışıyor. https://datalust.co/docs/ai-coding-agents
- Kurulum: `seqcli mcp install`, `seqcli skills install`. https://datalust.co/docs/ai-coding-agents
- Kodda 10 araç var, hepsi salt okunur: https://github.com/datalust/seqcli/tree/dev/src/SeqCli/Mcp/Tools
  - Arama: `seq_new_session`, `seq_search_events`, `seq_read_search_result`, `seq_inspect_result_schema`
  - Sorgu, signal, iz: `seq_query`, `seq_list_signals`, `seq_load_trace`
  - Metrik: `seq_search_metric_definitions`, `seq_list_metric_dimensions`, `seq_list_metric_dimension_values`
- Üç skill: `seq-search-and-query`, `working-with-seq-metrics`, `building-seq-plug-in-apps`. https://github.com/datalust/seqcli/tree/dev/src/SeqCli/Skills/Resources
- Token için iyi tasarım: arama tek satırlık özet ve kısa `R#####` kimliği döndürüyor. Hata metni 512 karakterde kesiliyor. Tam kayıt ayrı araçla isteniyor. https://github.com/datalust/seqcli/blob/dev/src/SeqCli/Mcp/Tools/Search/SearchTools.cs
- Filtrede zaman, `@Id` veya `@TraceId` yoksa istek reddediliyor. Limit 1–1000 satır. https://github.com/datalust/seqcli/blob/dev/src/SeqCli/Mcp/Tools/Search/SearchTools.cs Zaman aşımı 45 saniye. https://github.com/datalust/seqcli/blob/dev/src/SeqCli/Mcp/McpSession.cs
- Toplam bayt bütçesi bu kodda yok. `seq_query` sonucu kesilmeden yazılıyor. https://github.com/datalust/seqcli/blob/dev/src/SeqCli/Mcp/Tools/Query/QueryTools.cs
- Skill'in ana kuralı: önce signal, sonra örnek olay, sonra şema. Amaç "kendinden emin ama yanlış" cevabı önlemek. https://github.com/datalust/seqcli/blob/dev/src/SeqCli/Skills/Resources/seq-search-and-query/SKILL.md
- Maskeleme: okuduğum MCP kodunda ve güvenlik sayfasında görülmedi. https://datalust.co/docs/security
- Deploy: Octopus deploy'larını olay olarak yazan bir şablon var. https://datalust.co/blog/log-deployments-from-octopus-to-seq
- "İlk kez görülen olay": blogda örnek uygulama var, yeni türü bazen kaçırabildiği yazıyor. https://datalust.co/blog/detecting-neverbeforeseen-event-types Hazır "deploy'dan beri yeni" özelliği dokümanda görülmedi.
- Geçmiş çözüm hafızası: dokümanda görülmedi.

### Ölçek ve aşırı yük
- Küme 2025.1 ile geldi. Yük dengeleyici, SQL Server veya PostgreSQL ve ayrı bir teşhis Seq'i istiyor. Her node bütün verinin tam kopyasını tutuyor. https://datalust.co/docs/setting-up-a-seq-ha-cluster
- Sonuç (benim çıkarımım): node eklemek sorguyu hızlandırır, disk kapasitesini aynı oranda artırmaz.
- Satıcı testi: 3 küçük node (i5, 16 GB) günde 79 GB aldı. Aynı sorgu 1 node'da 22,5 sn, 3 node'da 8 sn sürdü. https://datalust.co/blog/seq-clustering
- Yüklü üretim için başlangıç önerisi 16 çekirdek, 64 GB RAM. https://datalust.co/docs/system-requirements
- En yüksek GB/gün veya olay/sn sınırı: DOĞRULANAMADI. Bakılanlar: gereksinimler, kümeleme, performans sayfaları.
- Seq kullanılabilirliği dayanıklılığın önüne koyuyor. Çoğaltma gecikirse veri kaybı olabilir. https://datalust.co/docs/clustering-overview
- Disk eşiğin altına inerse 503, istek büyükse 413, olay büyükse 400. https://datalust.co/docs/posting-raw-events
- Eşzamanlı giriş ve kuyruk sınırı ayarlanabiliyor (`api.ingestRateLimit`, `api.ingestQueueLimit`). https://datalust.co/docs/json-config Sınır aşılınca dönen kod: DOĞRULANAMADI.
- Bilinen arıza: 2023.1'de yoğun sorgu, arayüzü ve veri girişini yavaşlattı. Sonra düzeltildi. https://github.com/datalust/seq-tickets/issues/1767

### Güçlü, zayıf, alınacak
- Güçlü: tek konteyner, .NET deneyimi, şablon tabanlı gruplama, sade MCP.
- Zayıf: kapalı kaynak, ücretsiz planda tek kullanıcı, yatay ölçek yılda 10.990 $.
- Alınacak: CLEF ucu, `R#####` kimliği, zorunlu zaman sınırı, şema aracı, skill ile sorgu dili öğretme.

## 4. Grafana Loki + mcp-grafana

### Lisans ve fiyat
- Loki varsayılan lisansı AGPL-3.0. `pkg/push`, `pkg/logproto`, `clients/` gibi klasörler Apache-2.0. https://github.com/grafana/loki/blob/main/LICENSING.md
- mcp-grafana Apache-2.0. https://github.com/grafana/mcp-grafana
- Cloud Pro log: işleme 0,05 $/GB, yazma 0,40 $/GB, saklama 0,10 $/GB. Platform ücreti 19 $/ay. Ücretsiz 50 GB/ay, 14 gün. Enterprise en az 25.000 $/yıl. https://grafana.com/pricing/
- Kapalı kalan: Assistant arka ucu Cloud'da çalışıyor. Investigations ve Knowledge Graph hafızası kendi sunucunda yok. https://grafana.com/docs/grafana-cloud/machine-learning/assistant/introduction.md

### Kurulum
- Loki tek konteynerle açılıyor. https://grafana.com/docs/loki/latest/setup/install/docker/ Arayüz için Grafana, toplama için Alloy gibi bir ajan ekleniyor. Pratikte 2–3 konteyner (benim sayımım).
- Tek parça mod yaklaşık 20 GB/gün için. Ortak nesne deposuyla birden çok kopyaya çıkabiliyor. Simple Scalable mod 1 TB/gün'e yakın, ama Loki 4.0'da kaldırılacak. https://grafana.com/docs/loki/latest/get-started/deployment-modes/

### Veri girişi
- OTLP'yi HTTP üzerinden doğrudan alıyor. https://grafana.com/docs/loki/latest/send-data/
- .NET: `Serilog-Sinks-Loki`, `serilog-sinks-grafana-loki`, `NLog-Targets-Loki`. Üçü de üçüncü taraf, Grafana desteği yok. https://grafana.com/docs/loki/latest/send-data/

### Arama ve alarm
- İndeks yalnız etiketlerde. Mimari sayfası tam metin indeksinden söz etmiyor. https://grafana.com/docs/loki/latest/get-started/architecture/
- Çok değerli etiketler dev indeks ve binlerce küçük parça üretiyor. Varsayılan sınır 15 etiket. https://grafana.com/docs/loki/latest/get-started/labels/cardinality/
- Alarm: ruler bileşeni LogQL kurallarını Prometheus biçiminde çalıştırıyor. https://grafana.com/docs/loki/latest/alert/

### Desen gruplama
- `GET /loki/api/v1/patterns`. `pattern_ingester.enabled: true` gerekiyor. https://github.com/grafana/loki/blob/main/docs/sources/reference/loki-http-api.md
- Algoritma Drain. Kod varsayılanı: en çok 300 küme, benzerlik 0,3, satır 3000 karakter. https://github.com/grafana/loki/blob/main/pkg/pattern/drain/drain.go
- Desenler 3 saat tutuluyor. Kalıcı yazma ayarı var ama kapalı (`pattern_persistence_enabled`). https://github.com/grafana/loki/blob/main/docs/sources/shared/configuration.md Arayüz de son 3 saatle sınırlı. https://grafana.com/docs/loki/latest/operations/troubleshooting/troubleshoot-drilldown/
- Sonuç (benim çıkarımım): varsayılan Loki "bu desen geçen hafta var mıydı" sorusuna cevap veremez.

### MCP
- Araç tablosunda 156 satır var, bir kısmı eklentiye bağlı veya varsayılan kapalı. https://github.com/grafana/mcp-grafana/blob/main/docs/sources/reference/mcp-tools-table.md
- Loki araçları: `query_loki_logs`, `list_loki_label_names`, `list_loki_label_values`, `query_loki_stats`, `query_loki_patterns`, `analyze_loki_labels`, `suggest_loki_alloy_label_config`. https://github.com/grafana/mcp-grafana/blob/main/docs/sources/reference/mcp-tools-table.md
- Limitler: varsayılan 10 satır, en çok 100. Cevap bütçesi 16 KiB. 2 KiB'tan uzun satır kesiliyor. Kesilince `resultsTruncated` dönüyor. https://github.com/grafana/mcp-grafana/blob/main/docs/sources/configure/command-line-flags.md
- `compact` biçimi ortak etiketleri bir kez yazıyor. https://github.com/grafana/mcp-grafana/blob/main/tools/loki.go
- Boş sonuçta neden dönüyor: `no_matching_streams`, `no_data_in_range`, `lines_filtered`. https://github.com/grafana/mcp-grafana/blob/main/docs/sources/guides/query-logs-with-loki.md
- Maliyet koruması: seçici zorunlu, en çok 24 saat, en çok 100 GiB tarama. Varsayılan kapalı. https://github.com/grafana/mcp-grafana/blob/main/docs/sources/configure/command-line-flags.md
- Bu korumanın gerekçesi: Loki, satır filtresi olmayan log sorgusunda `max_query_bytes_read` sınırını uygulamıyor. https://github.com/grafana/mcp-grafana/blob/main/lokiguard/README.md
- Maskeleme isteği "not planned" ile kapandı. Bakımcıya göre desenle maskeleme olduğundan güvenli görünür. https://github.com/grafana/mcp-grafana/issues/1124 Bunun yerine erişim daraltma var: `--loki-enforced-matchers`. https://github.com/grafana/mcp-grafana#loki-query-enforcement
- Deploy: Error Tracking araçları bir sürümün yeni ve geri dönen hatalarını gösteriyor. Varsayılan kapalı, Grafana Error Tracking olan bir ortam istiyor. https://github.com/grafana/mcp-grafana#error-tracking Loki desenleri için aynı şey dokümanda görülmedi.
- Araç sayısını azaltma işi hâlâ açık. https://github.com/grafana/mcp-grafana/issues/1092

### Ölçek ve aşırı yük
- Yatay ölçek açık sürümde var. Boyutlandırma sayfası: günde ~3 TB'a kadar yaklaşık 38 CPU, 59 GiB. Günde 3–30 TB için yaklaşık 431 CPU, 857 GiB. Toplamlar tablodan hesaplandı. https://grafana.com/docs/loki/latest/setup/size/
- Satıcı iddiası: ayda 2 PB'a yakın log alan kümeler (2023). https://grafana.com/blog/2023/09/11/grafana-loki-hits-20k-github-stars-20-fun-facts-about-the-open-source-logging-project
- Varsayılan sınırlar kiracı başına: 4 MB/sn giriş, 6 MB ani yük, 5000 akış, 256 KB satır, sorguda 5000 satır. https://github.com/grafana/loki/blob/main/docs/sources/shared/configuration.md
- Oran aşımında 429 dönüyor ve istemci yeniden deneyebiliyor. Bozuk veri 400, büyük gövde 413 alıyor ve düşüyor. https://grafana.com/docs/loki/latest/operations/request-validation-rate-limits/
- Yazma, ingester çoğunluğu onaylayınca başarılı. https://grafana.com/docs/loki/latest/get-started/architecture/
- WAL diski %90 dolunca yeni yazmalar reddediliyor. https://grafana.com/docs/loki/latest/operations/storage/wal/
- Bilinen arızalar:
  - Nesne deposu kesilince ingester bellek yetersizliğinden ölebiliyor. Açık. https://github.com/grafana/loki/issues/5911
  - Aynı akışa eşzamanlı yazmada, sert kapanma sonrası WAL onaylı kayıtları düşürebiliyor. Açık. https://github.com/grafana/loki/issues/25765
  - 30 günlük geniş sorgu zaman aşımına düşüyor. Açık. https://github.com/grafana/loki/issues/7084
  - "too many outstanding requests" (429), panel başına çok paralel sorgudan. Kapandı. https://github.com/grafana/loki/issues/5123

### Güçlü, zayıf, alınacak
- Güçlü: kanıtlı ölçek, ucuz nesne deposu, en olgun MCP limitleri.
- Zayıf: etiket tasarımı bilgi istiyor, büyük ölçekte çok bileşen var, desenler geçici, araç listesi ağır.
- Alınacak: bayt bütçesi, `compact` biçim, boş sonuç nedeni, sorgudan önce tarama tahmini, Drain. Loki kodu AGPL olduğu için kopyalanmamalı, algoritma ayrıca yazılmalı.

## 5. SigNoz

### Lisans ve fiyat
- `ee/` ve `cmd/enterprise/` dışındaki kod MIT. https://github.com/SigNoz/signoz/blob/main/LICENSE Bu iki klasör üretimde ücretli lisans istiyor. https://github.com/SigNoz/signoz/blob/main/ee/LICENSE
- MCP sunucusu Apache-2.0. https://github.com/SigNoz/signoz-mcp-server Skill'ler MIT. https://github.com/SigNoz/agent-skills
- Community'de olmayanlar: SAML, ayrıntılı RBAC, denetim kaydı, anomali tespiti, çoklu giriş anahtarı. https://signoz.io/pricing/
- Cloud: 49 $/ay'dan başlıyor. Log 0,30 $/GB (15 gün), 0,40 $/GB (30 gün). Enterprise 4.000 $/ay'dan başlıyor. https://signoz.io/pricing/

### Kurulum
- `foundryctl` ile kuruluyor. 5 konteyner: ClickHouse, ClickHouse Keeper, PostgreSQL, toplayıcı, SigNoz. En az 4 GB RAM. Eski `install.sh` artık önerilmiyor. https://signoz.io/docs/install/docker/
- Windows'ta Docker Desktop yerine WSL 2 içinde Docker öneriliyor, çünkü Keeper çöküyor. https://signoz.io/docs/install/docker/

### Veri girişi
- Ana yol OTLP, 4317 ve 4318. https://signoz.io/docs/install/docker/
- Serilog için resmi rehber `Serilog.Sinks.OpenTelemetry` kullanıyor. https://signoz.io/docs/logs-management/send-logs/serilog-to-signoz/
- CLEF ve GELF desteği: DOĞRULANAMADI. Ayrıca aranmadı, baktığım sayfalarda geçmiyor.

### Arama ve alarm
- `severity_text = 'ERROR' AND body CONTAINS 'panic'` gibi filtre dili var. https://github.com/SigNoz/signoz-mcp-server#readme
- Log alarmı eşik, pencere ve "veri gelmiyor" koşulu destekliyor. Varsayılan kontrol 1 dakikada bir. https://signoz.io/docs/alerts-management/log-based-alerts/

### Desen gruplama
- Yok. İstek 2023'ten beri açık. https://github.com/SigNoz/signoz/issues/3690

### MCP
- README tablosunda 70 araç var. https://github.com/SigNoz/signoz-mcp-server#readme Doküman sayfası daha az listeliyor. https://signoz.io/docs/ai/signoz-mcp-server/
  - Log: `signoz_search_logs`, `signoz_aggregate_logs`
  - İz ve servis: `signoz_search_traces`, `signoz_aggregate_traces`, `signoz_get_trace_details`, `signoz_list_services`, `signoz_get_service_map`
  - Alan keşfi: `signoz_get_field_keys`, `signoz_get_field_values`
  - Kalanlar: alarm, pano, bildirim kanalı, giriş anahtarı, metrik, doküman arama
- `signoz_search_logs`: varsayılan 20, en çok 10.000 satır. `selectFields` ile alan seçiliyor. Cevap `hasMore` ve `nextOffset` içeriyor. https://github.com/SigNoz/signoz-mcp-server#readme
- Bayt bütçesi (32.000 bayt) bugün hâlâ açık PR. https://github.com/SigNoz/signoz-mcp-server/pull/476
- Gerçek sorun örneği: bir araç 184.649 karakter döndürdü, Claude Code reddetti. O araç sonradan sınırlandı. https://github.com/SigNoz/signoz-mcp-server/issues/452
- Başka ölçümler: 100 satır log 61.132, tek iz 1.175.207 karakter. https://github.com/SigNoz/signoz-mcp-server/pull/459
- Güvenlik notu: giriş anahtarı araçları gizli değeri modele döndürüyor. https://github.com/SigNoz/signoz-mcp-server#readme
- Log içeriğini maskeleme: README'de ve doküman sayfasında görülmedi.
- Deploy: `service.version` değişince yeni deploy sayılıyor ("Deployment Markers"). https://signoz.io/docs/instrumentation/opentelemetry-dotnet/ MCP'de deployment aracı yok. https://github.com/SigNoz/agent-skills/blob/main/plugins/signoz/skills/signoz-investigating-alerts/SKILL.md
- "Deploy'dan beri yeni" ve geçmiş çözüm hafızası: dokümanda görülmedi.

### Ölçek ve aşırı yük
- Parçalı ClickHouse destekleniyor. ZooKeeper veya Keeper zorunlu, üretimde 3 node. https://signoz.io/docs/operate/clickhouse/distributed-clickhouse/
- Örnek üretim planı: 3 toplayıcı, 2 ClickHouse parçası (16 çekirdek, 32 GiB), 3 ZooKeeper. GB/gün karşılığı verilmiyor. https://signoz.io/docs/setup/capacity-planning/community/resources-planning/
- Satıcı iddiası: ayda 2 PB üstü. https://signoz.io/faqs/can-signoz-handle-large-scale-production-environments-effectively/
- Aşırı yükte toplayıcı bellek sınırına gelince yeni veriyi reddediyor. https://signoz.io/blog/opentelemetry-collector-complete-guide/ Kuyruk dolunca "Dropping data because sending_queue is full" hatası görülüyor. https://community-chat.signoz.io/t/554058/hello-getting-this-error-in-signoz-error-exporterhelper-queu (İkincisi yalnız arama özetinden okundu, topluluk kaydı eski.)
- Bilinen arızalar:
  - ClickHouse'a log yazan bileşende kilitlenme. Kullanıcı 17 günde 59 bellek çökmesi bildirdi. Açık. https://github.com/SigNoz/signoz/issues/13308
  - "Too many parts". Açık, metrik tablosunda. https://github.com/SigNoz/signoz/issues/7983
  - ClickHouse yüksek CPU. Açık. https://github.com/SigNoz/signoz/issues/5546

### Güçlü, zayıf, alınacak
- Güçlü: log, iz ve metrik tek depoda, çekirdek MIT, OTLP öncelikli.
- Zayıf: 5 konteyner, ClickHouse işletme bilgisi, desen yok, MCP cevapları büyük.
- Alınacak: `service.version` ile deploy algılama, ölçülen cevap boyutu, araç açıklamalarını CI'da bayt bütçesiyle denetleme. https://github.com/SigNoz/signoz-mcp-server/blob/main/guardrails/README.md

## 6. OpenObserve

### Lisans ve fiyat
- Depo AGPL-3.0. https://github.com/openobserve/openobserve/blob/main/LICENSE
- Kodda pek çok özellik `enterprise` derleme bayrağına ve ayrı `o2_enterprise` paketine bağlı. Desen ucu açık sürümde "Pattern extraction is an enterprise feature" diyor. https://github.com/openobserve/openobserve/blob/main/src/api/search/src/search/patterns.rs
- Enterprise listesi: SSO, RBAC, denetim kaydı, veri maskeleme, incident yönetimi, AI. https://openobserve.ai/pricing/ (Sayfa kendi içinde çelişiyor.)
- Kendi sunucunda Enterprise günde 50 GB'a kadar ücretsiz. Cloud giriş 0,50 $/GB, sorgu 0,01 $/GB. https://openobserve.ai/pricing/
- Başlangıç sayfasındaki `docker run` varsayılan olarak Enterprise imajını kuruyor. https://openobserve.ai/docs/getting-started/

### Kurulum
- Tek konteyner, port 5080. https://openobserve.ai/docs/getting-started/
- Yüksek erişilebilirlik: Kubernetes, nesne deposu, PostgreSQL ve NATS. Yaklaşık 12 pod. Yerel disk desteklenmiyor. https://openobserve.ai/docs/ha_deployment/

### Veri girişi
- OTLP, JSON, Elasticsearch uyumlu `_bulk`, Loki ucu. https://openobserve.ai/docs/reference/api/ingestion/ ve https://openobserve.ai/docs/reference/api/ingestion/logs/bulk/
- .NET rehberi OTLP kullanıyor. https://openobserve.ai/blog/opentelemetry-logging-in-dotnet-applications/ Resmi Serilog sink'i ve GELF: DOĞRULANAMADI.
- Dahili syslog sunucusu v0.16.0'da kaldırıldı. https://openobserve.ai/docs/ingestion/logs/syslog/

### Arama, alarm, desen
- SQL ve PromQL. Alarm türleri: zamanlı, anlık, birleşik. Anomali tespiti ücretli. https://openobserve.ai/docs/user-guide/analytics/alerts/
- Desen görünümü yalnız Enterprise. Sayı, zaman grafiği, "ekle", "hariç tut", "alarm kur" düğmeleri var. https://openobserve.ai/docs/user-guide/data-exploration/logs/log-patterns/ Algoritma adı: dokümanda görülmedi.

### MCP ve AI
- MCP açık sürümde de var ve varsayılan açık. OAuth ve yetki daraltma ücretli. Açık sürümde her çağrı hesabın tam yetkisiyle çalışıyor. https://openobserve.ai/docs/integration/ai/mcp/
- Yaklaşık 138 araç var. Baştan 8 araç görünüyor: `tool_search`, `tools_call`, `GetIncident`, `PrometheusRangeQuery`, `SearchSQL`, `StreamList`, `StreamSchema`, `GetLatestTraces`. https://openobserve.ai/docs/integration/ai/mcp/
- `csv` ve `md_table` çıktısı token azaltıyor. Sayısal cevap sınırı dokümanda görülmedi. https://openobserve.ai/docs/integration/ai/mcp/
- Maskeleme: değiştir, hash'le veya alanı sil. Diske yazmadan önce ya da sorguda. Enterprise ve Cloud. https://openobserve.ai/docs/user-guide/account-administration/management/sensitive-data-redaction/
- Deploy: Enterprise kodu, sorun penceresindeki sürüm geçişlerini ve geri alımları neden adayı olarak okuyor. https://github.com/openobserve/openobserve/blob/main/src/core/src/autoobserve/causes/deploy.rs Kullanıcı dokümanı yalnız "recent changes" diyor. https://openobserve.ai/docs/user-guide/analytics/incidents/
- Hafıza: Enterprise'da kurum hafızası var. Varsayılan 16 KB, sürüm geçmişi ve insan onayı var. Gizli anahtar desenleri reddediliyor. https://github.com/openobserve/openobserve/blob/main/src/config/src/meta/ai/memory.rs ve https://github.com/openobserve/openobserve/blob/main/src/api/management/src/request/ai/memory.rs
- Geçmiş 1.000 olaya bakma ve eski çözümü önerme: satıcı iddiası. https://openobserve.ai/blog/ai-incident-management-reduce-mttr/

### Ölçek ve aşırı yük
- Roller ayrı ayrı ölçekleniyor: router, ingester, querier, compactor, scheduler. https://openobserve.ai/docs/architecture/
- Satıcı testi: Apple M2'de 31 MB/sn, yaklaşık 2,6 TB/gün. https://openobserve.ai/docs/architecture/
- Satıcı iddiaları çelişiyor: en büyük müşteri 5 PB/gün, https://openobserve.ai/ başka yazıda 4 PB/gün üstü, https://openobserve.ai/blog/openobserve-vs-signoz/
- Veri nesne deposuna gitmeden tek ingester'da duruyor. Doküman bunu disk dayanıklılığıyla savunuyor. https://openobserve.ai/docs/architecture/
- Bellek tablosu sınırı aşılınca hata dönüyor. Bellek devre kesicisi var ama varsayılan kapalı. 5 saatten eski ve 1000'den çok alanlı kayıt atılıyor. https://openobserve.ai/docs/administration/configuration/environment-variables/
- Bilinen arızalar:
  - `_json`, veri yazılmasa da 200 dönüyor. Açık. https://github.com/openobserve/openobserve/issues/18198
  - Yeniden başlatmada WAL, canlı dosyayı siliyor ve onaylı veri kayboluyor. Geliştirici doğruladı, kapandı. https://github.com/openobserve/openobserve/issues/14959
  - Yük altında kayıtların %75–82'si sessizce kayıp raporu. Geliştirici üretemedi ve kapattı. Üstteki issue aynı mekanizmaya bağlıyor. https://github.com/openobserve/openobserve/issues/13869
  - Bellek tablosu dolunca yaklaşık 30 dakika 503. Kapandı. https://github.com/openobserve/openobserve/issues/16452
  - Aşırı yükte Prometheus ucu 503 yerine 400 döndü, gönderici veriyi attı. Kapandı. https://github.com/openobserve/openobserve/issues/17184

### Güçlü, zayıf, alınacak
- Güçlü: tek konteynerden kümeye aynı ürün, ucuz depolama, geniş giriş uyumu.
- Zayıf: bizim fark yaratacağımız özellikler ücretli, dayanıklılık hataları taze.
- Alınacak: `tool_search` ile küçük başlangıç listesi, `csv` çıktı, hafızaya gizli bilgi yazmayı reddetme, `_bulk` ucu.

## 7. Graylog (kısa)

- Lisans SSPL. https://github.com/Graylog2/graylog2-server/blob/master/LICENSE
- 3 konteyner: MongoDB, Data Node, Graylog. https://go2docs.graylog.org/current/downloading_and_installing_graylog/docker_installation.htm
- Open ücretsiz ve hacim sınırı yok. Enterprise 15.000 $/yıl, Security 18.000 $/yıl'dan başlıyor. SSO, korelasyon, arşiv ve denetim kaydı ücretli. https://graylog.org/pricing/
- MCP bütün sürümlerde var. https://graylog.org/pricing/ Doküman 26 araç listeliyor. Log için `search_messages`, `aggregate_messages`, `list_fields`, `list_streams`. Sayısal sınır görülmedi. https://go2docs.graylog.org/current/setting_up_graylog/model_context_protocol__mcp__tools.htm
- Aşırı yük: mesajlar disk günlüğünde bekliyor. 5 GB veya 12 saat dolunca en eski mesaj işlenmeden atılıyor. Yük dengeleyiciye yavaşlama sinyali varsayılan kapalı. https://go2docs.graylog.org/current/setting_up_graylog/server_configuration_settings_reference.htm
- Bilinen arıza: 32 KB'tan uzun metin alanı indekslenemiyor. Açık. https://github.com/Graylog2/graylog2-server/issues/873
- Alınacak: GELF girişi ve arama motorundan önce disk kuyruğu.
- .NET/Serilog yolu, desen gruplama, üretim hacmi: araştırılmadı.

## 8. Parseable (kısa)

- AGPL-3.0. https://github.com/parseablehq/parseable/blob/main/LICENSE MCP sunucusu Apache-2.0. https://github.com/parseablehq/parseable-mcp-server
- Cloud 49 $/ay ve 50 GB üstü 0,39 $/GB. Enterprise 15.000 $/yıl'dan başlıyor. https://www.parseable.com/pricing
- Tek ikili dosya. Üretimde dağıtık mod öneriliyor. Dağıtık sorgu node'ları yalnız Enterprise. https://www.parseable.com/docs/architecture
- Veri onaydan önce yerel diske, sonra Parquet olarak S3'e yazılıyor. https://www.parseable.com/docs/architecture
- MCP'de `core` profili yalnız üç araç açıyor: `list_datasets`, `get_dataset_schema`, `query_sql`. https://github.com/parseablehq/parseable-mcp-server
- Yük arızaları: eşzamanlı ağır sorgu sunucuyu öldürüyordu, düzeltildi. https://github.com/parseablehq/parseable/issues/1888 Yerel depoda çökme sonrası yarım dosya kalabiliyor. Açık. https://github.com/parseablehq/parseable/issues/1862
- Desen gruplama, .NET yolu, üretim hacmi: araştırılmadı.

## 9. Bizim ürün için öneriler (benim çıkarımlarım)

### Veri girişi
- İlk sürüm: OTLP (HTTP ve gRPC) ve CLEF. Seq kullanan .NET ekibi yalnız adres değiştirir.
- İkinci sıra: Elasticsearch `_bulk`, Loki push, GELF.

### Yüksek hacim
- Onayı ancak veri kalıcı kuyruğa yazılınca ver. Yazılmayan veri için asla 200 dönme.
- Aşırı yükte 429 veya 503 ve `Retry-After` dön. Kalıcı hatada 400 dön. Bu ayrım yanlışsa gönderici veriyi siler.
- Toplayıcı ile depo arasına disk kuyruğu koy. Dolunca ne atıldığını say ve arayüzde göster.
- ClickHouse seçilirse büyük partilerle yaz. "Too many parts" ana risk.
- Sorgu ve veri girişi ayrı kaynak havuzu kullansın. Seq ve Parseable bu yüzden sorun yaşadı.
- Her sürümde şu testleri çalıştır: ani yük, depo kesintisi, süreç öldürme, disk dolması. Gönderilen ve bulunan satır sayısı eşit olmalı.
- Yatay ölçek açık sürümde kalsın. Seq ve Parseable'dan açık fark olur.

### AI ve MCP
- Başta 6–8 araç göster. Hepsi varsayılan salt okunur olsun.
- Her cevaba bayt bütçesi koy: varsayılan 16 KB. Kesilince nasıl devam edileceğini yaz.
- Akış: önce desen özeti, sonra örnek kayıt, sonra kısa kimlikle tam kayıt.
- Desenleri girişte çıkar ve kalıcı sakla: ilk görülme, son görülme, sürüm, sayı. "Deploy'dan beri yeni" bu tablodan ucuza çıkar.
- Maskelemeyi açık sürüme koy ve varsayılan aç. Girişte ve MCP çıkışında çalışsın. Tam koruma sözü verme.
- Çözüm hafızası desene bağlansın: neden, düzeltme, commit. İnsan onayı istesin.

### Lisans
- AGPL depoyu değiştirmeden ayrı servis olarak kullanmak ile kodunu gömmek farklı sonuç doğurur. Motor seçiminden önce hukuk görüşü alınmalı.

## 10. Doğrulanamayanlar

| Konu | Bakılan yer |
|---|---|
| Seq en yüksek giriş hızı | Gereksinimler, kümeleme, performans sayfaları, site içi arama |
| Seq giriş sınırı aşılınca dönen kod | `json-config`, `posting-raw-events` |
| SigNoz planının GB/gün karşılığı | Kaynak planlama sayfası |
| SigNoz ClickHouse çoğaltma desteğinin güncel durumu | Dağıtık ClickHouse sayfası. Topluluk kayıtları çelişiyor. |
| OpenObserve boyutlandırma sayıları | Kapasite sayfası dış bir Google tablosuna yönlendiriyor, açılmadı. |
| OpenObserve resmi Serilog sink'i, GELF | Site ve GitHub araması |
| OpenObserve ve SigNoz hacim iddiaları | Yalnız satıcı sayfaları, bağımsız kaynak yok |
| Güncel en büyük Loki kümesi | Grafana blogu, son sayı 2023'ten |
