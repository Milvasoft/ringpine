# Datadog, Elastic, Sentry, token azaltma, şablon madenciliği ve ölçüm yöntemleri

Tarih: 22.12.2026. Kaynaklar birincil: üretici belgeleri, fiyat sayfaları, mühendislik blogları, GitHub depoları, lisans dosyaları ve makaleler.

**İşaretler**

- **[Üretici iddiası]**: Sayıyı ürünün sahibi ölçmüş. Bağımsız doğrulaması yok.
- **[Bizim sayımımız]**: Ham dosyadan biz saydık veya hesapladık.
- **[Çıkarım]**: Kaynağın söylediği değil, bizim yorumumuz.
- **DOĞRULANAMADI**: Teyit edemedik. Baktığımız yerler 9. bölümde.
- **"Belgede görülmedi"**: Okuduğumuz sayfada yok. Özelliğin var olmadığı anlamına gelmez.

## 0. Kısa sonuç

1. **Token tasarrufunun büyük kısmı sıkıştırmadan değil, ham log döndürmemekten gelir.** Datadog ilk sürümde API'yi olduğu gibi MCP'ye açtı ve ajanların bağlamı doldu. Sonra token bütçeli sayfalama, CSV/YAML ve SQL'e geçti (https://www.datadoghq.com/blog/engineering/mcp-server-agent-tools/).
2. **Fazla sıkıştırmak yanlış teşhise götürür.** LogDx-CI'da en agresif yöntem vaka başına 810 token harcadı, ama vakaların %13,3'ünde emin bir dille yanlış cevap verdi. 19.800 token harcayan karma yöntem en yüksek puanı aldı (https://arxiv.org/abs/2605.28876). Hedef en az token değil, doğru cevap başına en az token olmalı.
3. **"Yeni sürümden beri yeni" ve "kim bozdu" Sentry'nin güçlü yanı, ama stack trace ister.** Şüpheli commit, stack trace yoksa çalışmaz (https://docs.sentry.io/product/issues/suspect-commits/). Düz loglar için bu boşluk açık.
4. **Desen gruplama rakiplerde sınırlı veya ücretli.** Datadog 10.000 log örneğine bakar (https://docs.datadoghq.com/logs/explorer/analytics/patterns/). Elastic'te Platinum lisans gerekir, MCP ise Enterprise ister (https://www.elastic.co/subscriptions).
5. **Elastic'in kişisel veri maskelemesi MCP istemcilerine uygulanmaz.** Belge bunu açıkça yazıyor (https://www.elastic.co/docs/explore-analyze/ai-features/anonymize-ai-requests). MCP çıkışında varsayılan maskeleme net bir farkımız olabilir.
6. **Drain gruplamada iyi, şablonu birebir bulmada zayıf.** Loghub-2.0 ortalaması: GA 0,84, FTA 0,28 (https://github.com/logpai/loghub-2.0/blob/main/RQs_experiments/RQ2/effectiveness_results.csv). SDK mesaj şablonunu gönderiyorsa onu kullanmalı, Drain'i yalnızca yedek yapmalıyız.
7. **Ölçüm için en iyi temel RCAEval'in ajan modu.** MIT lisanslı, kör görev verir, token ve maliyeti kaydeder (https://github.com/phamquiluan/RCAEval/blob/HEAD/docs/AGENTS.md).

## 1. Datadog Logs ve MCP

### Lisans ve kurulum
- Ürün kapalı kaynak SaaS. Kendi sunucuna kurulan bir sürüm belgede görülmedi.
- GitHub'daki `datadog-labs/mcp-server` MIT lisanslı, ama yalnızca kurulum dosyalarını içerir. Sunucunun kendisi değildir (https://github.com/datadog-labs/mcp-server).
- MCP uzak bir sunucudur. HIPAA'ya uygundur, GovCloud'da yoktur (https://docs.datadoghq.com/bits_ai/mcp_server/).

### Fiyat (liste, yıllık taahhüt)
Kaynak: https://www.datadoghq.com/pricing/list/

| Kalem | Fiyat |
|---|---|
| Log alımı | 0,10 $/GB |
| İndeksleme, 3 / 7 / 15 / 30 gün (1M olay) | 1,06 / 1,27 / 1,70 / 2,50 $ |
| Aynısı, taahhütsüz | 1,59 / 1,91 / 2,55 / 3,75 $ |
| Flex depolama (1M olay) | 0,05 $ |
| Sensitive Data Scanner | 0,30 $/GB |
| Log yönlendirme | 0,25 $/GB |
| AI kredisi | 500 kredi 500 $ (yıllık), taahhütsüz 1,30 $/kredi |

- Maskeleme log alımından üç kat pahalı. [Çıkarım] Açık kaynakta varsayılan maskeleme iyi bir satış noktası.
- AI kredileri Bits Chat ve Investigation gibi işlerde harcanır. Kullanılmayan kredi devretmez (https://docs.datadoghq.com/account_management/billing/ai_credits/).
- MCP'nin ayrı bir fiyatı belgede görülmedi.

### SDK dilleri
Log toplama sayfası Java, Python, Go, Ruby, .NET ve PHP'yi listeler (https://docs.datadoghq.com/logs/log_collection/). Liste, okuduğumuz bölümle sınırlıdır.

### Desen gruplama
- Loglar `message` alanına göre kümelenir, Status ve Service ile gruplanır. Hesap **10.000 log örneği** üzerinden yapılır (https://docs.datadoghq.com/logs/explorer/analytics/patterns/).
- Algoritma açıklanmamış. [Çıkarım] Nadir ama önemli bir desen örneğe hiç girmeyebilir.

### MCP araçları
Araç sayfasında 512 araç başlığı var **[Bizim sayımımız]** (https://docs.datadoghq.com/bits_ai/mcp_server/tools/). Araçlar `toolsets` ile seçilir. Bizi ilgilendirenler:

| Grup | Araçlar |
|---|---|
| Log (core) | `search_datadog_logs`, `analyze_datadog_logs` (SQL) |
| Log ayarı | `list_`, `get_`, `upsert_`, `delete_`, `move_` ile log pipeline araçları, `list_datadog_log_indexes` |
| Değişiklik | `get_change_stories` (deploy, feature flag, k8s, ölçekleme, veritabanı), `search_datadog_events` |
| Hata takibi | `search_datadog_error_tracking_issues`, `get_datadog_error_tracking_issue`, `analyze_datadog_error_tracking_errors` (SQL), `update_datadog_error_tracking_issue`, `get_datadog_error_tracking_analytics`, yorum ve bağlantı araçları |
| İnceleme | `trigger_bits_ai_investigation`, `trigger_general_investigation`, `trigger_incident_investigation`, `search_investigations`, `get_investigations_from_incident_id`, `get_bits_ai_investigation`, `steer_bits_ai_investigation` |
| Sinyal | `get_signals_for_scope` |
| Kod | `execute_code`, `execute_code_write` |

Log desenleri için ayrı bir MCP aracı ve hafıza aracı belgede görülmedi.

### Token ve cevap sınırları
- Cevaplar aracın tahmini uzunluğuna göre kesilir. Ajana devamını nasıl alacağı söylenir. Çoğu araçta `max_tokens` vardır (https://docs.datadoghq.com/bits_ai/mcp_server/).
- Sayısal sınırı yalnızca bir araçta gördük. `get_signals_for_scope`: varsayılan **10.000**, en fazla **20.000** token. Kesilirse `is_truncated` ve atlanan öğe sayısı döner. Kaynak hatası da ayrıca bildirilir, çünkü boş sonuç "sinyal yok" demek olmayabilir (https://docs.datadoghq.com/bits_ai/mcp_server/tools/).
- 10 saniyede 50 araç çağrısı sınırı var (https://docs.datadoghq.com/bits_ai/mcp_server/).

### Datadog blogundan token dersleri
Hepsi aynı yazıdan, tüm sayılar **[Üretici iddiası]**: https://www.datadoghq.com/blog/engineering/mcp-server-agent-tools/

- Tablo verisinde CSV, JSON'un yaklaşık yarısı kadar token harcar.
- İç içe veride YAML yaklaşık %20 tasarruf eder.
- Seyrek alanları atıp formatı değiştirince bazı araçlar aynı bütçeye yaklaşık 5 kat kayıt sığdırdı.
- Sayfalama kayıt sayısına göre değil **token bütçesine** göre yapılmalı. Bir log 100 karakter de 1 MB da olabilir.
- SQL bazı senaryolarda maliyeti yaklaşık %40 düşürdü ve cevapları daha doğru yaptı.
- Araç eklemek bedava değildir. Az sayıda esnek araç ve isteğe bağlı setler önerirler.
- Hata mesajı yol göstermeli: "unknown field 'stauts' – did you mean 'status'?"
- Yeni istemciler uzun sonuçları diske yazıyor. Format kazancı ileride azalabilir.

Ek bir yol: ajanın JavaScript'i Datadog'un sandbox'ında çalışır ve bağlama yalnızca dönüş değeri girer (https://docs.datadoghq.com/mcp_server/code_execution/).

### Maskeleme
Sensitive Data Scanner silme, kısmi maskeleme ve hash destekler. Bulut modunda veri maskelenmeden önce ortamınızdan çıkar. Yerinde maskeleme için Observability Pipelines gibi ek ürün gerekir (https://docs.datadoghq.com/security/sensitive_data_scanner/). MCP cevabına özel maskeleme belgede görülmedi. Erişim, kullanıcının kendi yetkileriyle sınırlanır (https://docs.datadoghq.com/bits_ai/mcp_server/).

### Deploy, commit ve yeni hata
- **Şüpheli commit:** Stack trace'teki bir satırı değiştirmiş, ilk hatadan önce yazılmış, en çok 90 günlük ve en yeni commit seçilir. GitHub entegrasyonu gerekir (https://docs.datadoghq.com/error_tracking/suspect_commits/).
- **Hatalı deploy:** Yeni sürüm öncekiyle kıyaslanır. Yeni hata türü veya artan oran aranır. Az, geçici veya her deploy'da görülen hatalar elenir (https://docs.datadoghq.com/watchdog/faulty_deployment_detection/).
- Belge açık bir uyarı da verir: yeni sürümde ilk kez görülen hata, o sürümün hatayı getirdiği anlamına gelmez (https://docs.datadoghq.com/tracing/services/deployment_tracking).
- **Gerileme:** Çözülmüş hata daha yeni sürümde görülürse yeniden açılır (https://docs.datadoghq.com/error_tracking/regression_detection/).

### Geçmiş çözüm hafızası
Bits, incelemelere verilen geri bildirimden hafıza üretir ve ilgili olanı tekrar kullanır. Belge eski düzeltmelerin bayatlayabileceği konusunda uyarır (https://docs.datadoghq.com/bits_ai/bits_investigation/improve_accuracy/).

### Güçlü ve zayıf yanlar
- **Güçlü:** Token tasarımı olgun. Log, deploy, hata ve inceleme tek yerde.
- **Zayıf:** Kapalı ve çok kalemli fiyat. Desenler 10.000 örnekle sınırlı. Maskeleme ayrı ücretli. 512 araç, set seçimini zorunlu kılar.

### Ne alalım
Token bütçeli sayfalama, `is_truncated` ile atlanan sayısı, "boş sonuç" ile "kaynak hatası" ayrımı, log için SQL veya toplama aracı, yazım önerili hatalar, deploy sonrası gürültü eleme kuralları.

## 2. Elastic Observability ve Kibana

### Lisans ve açık olmayan kısım
- Kibana'nın varsayılan kodu üç lisanslı: AGPL-3.0, SSPL v1 veya Elastic License 2.0. `x-pack` altındaki kod yalnızca **ELv2** (https://github.com/elastic/kibana/blob/main/LICENSE.txt).
- ELv2 yönetilen hizmet olarak sunmayı ve lisans anahtarını aşmayı yasaklar (https://www.elastic.co/licensing/elastic-license/faq). [Çıkarım] Bu kodu ürünümüze alamayız.

Abonelik tablosundan (https://www.elastic.co/subscriptions) **[Bizim okumamız]**:

| Özellik | En düşük kademe |
|---|---|
| Logsdb indeksleri, uyarı kuralları | Basic (ücretsiz) |
| Slack, Teams, PagerDuty, webhook bildirimleri | Basic (tabloda Gold işaretsiz) |
| Log kategorileme, Log Pattern Analysis, değişim noktası, log artışı açıklama | Platinum |
| Redact işlemcisi, SSO, alan düzeyi güvenlik | Platinum |
| Agent Builder: yerleşik ve özel araçlar, **API/MCP/A2A** | **Enterprise** |
| `pattern_text` ile desen tabanlı sıkıştırma, sentetik `_source` | Enterprise |

Yani kendi sunucusunda ücretsiz Elastic kullanan biri desen gruplama, maskeleme işlemcisi, SSO ve MCP alamaz.

### Kurulum yükü
Resmî Docker Compose sayfası Docker Desktop'a en az 4 GB bellek ister (https://www.elastic.co/docs/deploy-manage/deploy/self-managed/install-elasticsearch-docker-compose). Bu bir deneme kurulumudur. Üretim için resmî bir toplam boyut DOĞRULANAMADI. AI Assistant bilgi tabanı ayrıca 4 GB'lık ML düğümü ister (https://www.elastic.co/docs/solutions/observability/ai/observability-ai-assistant).

### Fiyat
Serverless (https://www.elastic.co/pricing/serverless-observability): Logs Essentials alımı 0,07 $/GB'dan, saklama 0,017 $/GB-ay'dan başlar. Complete 0,09 ve 0,019 $. Yönetilen LLM 1M token için 4,50 $ giriş, 21 $ çıkış. Kendi kendine barındırma fiyatı sayfada yok, satışa yönlendirir.

### SDK dilleri
EDOT: .NET, Java, Node, PHP, Python, Android, iOS, Browser, React Native. Log toplama Node, Python ve React Native'de teknik önizlemededir (https://www.elastic.co/docs/reference/opentelemetry/edot-sdks).

### Desen gruplama
- ES|QL `CATEGORIZE`: Platinum gerekir, varsayılan benzerlik eşiği 70 (https://www.elastic.co/docs/reference/query-languages/esql/functions-operators/grouping-functions/categorize).
- `categorize_text`: yalnızca ilk 100 token'a bakar. Büyük kümelerde çok zaman ve bellek harcar. Örnekleme önerilir (https://www.elastic.co/docs/reference/aggregations/search-aggregations-bucket-categorize-text-aggregation).
- Logs Categories ekranı ML işi ister (https://www.elastic.co/docs/solutions/observability/logs/categorize-log-entries).
- [Çıkarım] Desen sorgu anında hesaplanınca yüksek hacimde pahalı olur. Biz deseni alımda bir kez hesaplamalıyız.

### AI ve MCP
- AI Assistant 9.4'ten beri kullanımdan kalkıyor. Yerini Agent Builder aldı. Eski konuşmalar ve bilgi tabanı taşınmaz (https://www.elastic.co/docs/explore-analyze/ai-features/ai-chat-experiences/ai-agent-or-ai-assistant).
- MCP adresi `{KIBANA_URL}/api/agent_builder/mcp` (https://www.elastic.co/docs/explore-analyze/ai-features/agent-builder/mcp-server).
- Gözlem araçları: `observability.get_alerts`, `get_services`, `get_hosts`, `get_index_info`, `get_trace_metrics`, `get_service_topology`, `get_log_groups`, `get_log_change_points`, `get_metric_change_points`, `get_trace_change_points`, `get_traces`, `run_log_rate_analysis`, `get_anomaly_detection_jobs`, `get_logs`, `get_runtime_metrics`, `get_apm_correlations` (https://www.elastic.co/docs/explore-analyze/ai-features/agent-builder/tools/builtin-tools-reference).
- **`get_logs` tek çağrıda histogram, toplam sayı, örnekler ve desen kategorilerini döner** (aynı sayfa). Olay paketimize en yakın örnek bu.
- `get_downstream_dependencies`, `get_log_categories` ve `get_correlated_logs` 9.4'te kaldırıldı (aynı sayfa). [Çıkarım] Araç adlarını sürüm sözü saymalıyız.
- Ham API aracı büyük cevabı ajana gitmeden keser (aynı sayfa). Sayısal sınır belgede görülmedi.

### Maskeleme
- Maskeleme 9.6'da önizlemede, Enterprise ister ve varsayılan olarak kapalıdır (https://www.elastic.co/docs/explore-analyze/ai-features/anonymize-ai-requests).
- Aynı sayfa **"Agent Builder'ın MCP sunucusu üzerinden dış istemcilere dönen verinin hiç maskelenmediğini"** yazar.
- İyi fikir: aynı değer hep aynı etikete dönüşür (`EMAIL_ee45...`). Model değerleri ayırt edebilir. Sayfa bunun şifreleme olmadığını, küçük kümelerde tahmin edilebileceğini de söyler.
- Alımdaki Redact işlemcisi Grok kalıplarıyla çalışır (https://www.elastic.co/docs/reference/enrich-processor/redact-processor).

### Deploy, commit, hafıza
- `service.version` değişince APM otomatik deploy notu ekler. API ile elle de eklenir (https://www.elastic.co/docs/solutions/observability/apm/track-deployments-with-annotations).
- Commit eşleme ve "bu sürümden beri yeni" log listesi okuduğumuz sayfalarda görülmedi.
- Context Engine hafızası deneysel. AI indeksine erişen herkesle paylaşılır, kişisel veri yazılmaması istenir (https://www.elastic.co/docs/explore-analyze/ai-features/context-engine/save-and-retrieve-memories).

### Güçlü ve zayıf yanlar
- **Güçlü:** Arama ve toplama motoru. Log odaklı MCP araçları. OTel tabanlı SDK'lar.
- **Zayıf:** Önemli özellikler ücretli kademede. MCP çıkışı maskesiz. Araç seti hızlı değişiyor.

### Ne alalım
`get_logs` gibi tek çağrılık özet, tutarlı takma adlı maskeleme (MCP çıkışı dahil), sürüm değişince otomatik deploy notu.

## 3. Sentry

### Lisans ve açık olmayan kısım
- Sentry, self-hosted ve MCP deposu **FSL-1.1-Apache-2.0** (https://github.com/getsentry/sentry/blob/master/LICENSE.md, https://github.com/getsentry/self-hosted/blob/master/LICENSE.md, https://github.com/getsentry/toolkit/blob/HEAD/LICENSE.md).
- FSL rakip ticari ürün yapmayı yasaklar. Her sürüm yayımından iki yıl sonra Apache 2.0 olur (aynı lisans dosyası). [Çıkarım] Fikri alabiliriz, güncel kodu alamayız.
- Seer ve diğer AI özellikleri kapalı kaynaktır, self-hosted'da yoktur (https://develop.sentry.dev/self-hosted/).

### Kurulum yükü
En az 4 çekirdek, 16 GB RAM, 16 GB swap ve 20 GB disk. Önerilen RAM 32 GB (https://develop.sentry.dev/self-hosted/). Docker Compose dosyasında **53 servis** var **[Bizim sayımımız]** (https://github.com/getsentry/self-hosted/blob/master/docker-compose.yml). [Çıkarım] Bizim en net farkımız birkaç servisle çalışmak olabilir.

### Fiyat
Loglar: 5 GB dahil, sonrası 0,50 $/GB. Seer, LLM token maliyetine %5 ekler (https://docs.sentry.io/pricing/).

### SDK dilleri
.NET, Android, Apple, Dart/Flutter, Elixir, Go, Java, JavaScript, Kotlin, Native, PHP, PowerShell, Python, React Native, Ruby, Rust, Unity, Unreal, Godot ve konsollar. .NET tarafında Serilog, NLog, log4net ve Microsoft.Extensions.Logging ayrı listelenir (https://docs.sentry.io/platforms/).

### Gruplama
- Sıra: fingerprint, stack trace, exception, mesaj. Mesajla gruplama yedektir ve daha az güvenilirdir (https://docs.sentry.io/concepts/data-management/event-grouping/).
- Algoritma sürümlüdür. Yeni sürüm yalnızca yeni olaylara uygulanır. AI gruplama yalnızca birleştirir, bölmez. Arayüz gruplama nedenini gösterir (aynı sayfa).
- Log ekranında desen gruplama belgede görülmedi (https://docs.sentry.io/product/logs/).

### Deploy, commit ve yeni hata
- Durumlar: New (7 gün), Ongoing, Escalating, Regressed, Archived, Resolved. "Sonraki sürümde çözüldü" denebilir (https://docs.sentry.io/product/issues/states-triage/).
- Sürüm sayfası yeni, gerileyen ve çözülen sorunları ayırır, commit yazarlarını gösterir (https://docs.sentry.io/product/releases/release-details/).
- Şüpheli commit: uygulama karelerinde dosya ve satıra `git blame` yapılır, bir yıldan yeni en son commit seçilir. Olmazsa sürümün commit verisine düşülür. **Stack trace yoksa çalışmaz** (https://docs.sentry.io/product/issues/suspect-commits/).

### AI ve MCP
- Seer kök neden bulur, PR açar, Claude Code ve Cursor gibi ajanlara iş devreder. Yalnızca GitHub.com ve GitLab.com bulut destekler (https://docs.sentry.io/product/ai-in-sentry/seer/).
- Geçmiş çözümleri hatırlama okuduğumuz Seer sayfasında görülmedi. En yakın şey `find_related_issues`: benzer stack trace, aynı trace, aynı başlık ve üst gruba göre arar (https://github.com/getsentry/toolkit/blob/HEAD/packages/mcp-core/src/tools/catalog/find-related-issues.ts).
- MCP sunucusu self-hosted Sentry'ye stdio ile bağlanabilir (https://github.com/getsentry/toolkit). Seer araçları orada çalışmaz, çünkü Seer self-hosted'da yoktur.
- Başlıca okuma araçları: `search_logs`, `search_errors`, `search_events`, `search_issues`, `search_issue_events`, `search_traces`, `find_releases`, `get_release_details`, `find_related_issues`, `get_issue_details`, `get_issue_activity`, `get_issue_breadcrumbs`, `get_issue_tag_values`, `get_event_stacktrace`, `get_trace_details`, `analyze_issue_with_seer`, `find_dropped_events` (https://github.com/getsentry/toolkit/tree/HEAD/packages/mcp-core/src/tools/catalog). Adlar dosya adlarından çıkarıldı.

**Token kuralları (tasarım belgeleri çok değerli):**
- Sunucu talimatı 1.500 karakterin altında. Yedek kapı yaklaşık 20, en çok 25 araç gösterir. Cursor'ın toplam 45 araç sınırı anılır. Yalnızca çağrılabilir araçlar listelenir (https://github.com/getsentry/toolkit/blob/HEAD/design/mcp-tools.md).
- Uzun listeler kesilir ve kaç öğenin atıldığı söylenir. En çok 3 öneri verilir ve hepsi olduğu gibi çağrılabilir. Şüpheli commit gibi ek bilgi gelmezse cevap yine döner (https://github.com/getsentry/toolkit/blob/HEAD/design/mcp-tool-responses.md).
- Her PR'da araç tanımlarının token'ı CI'da ölçülür. Örnek raporda 73 araç **75.759 token** tutar (https://github.com/getsentry/toolkit/blob/HEAD/docs/operations/token-cost-tracking.md).

### Maskeleme
Sunucu tarafı temizleme varsayılan açıktır. Kart numarası benzeri değerleri ve `password`, `token`, `secret`, `bearer` gibi anahtarları siler. Belge aşırı silme örneği de verir: kurala `exp` eklenirse "Unexpected error" metni silinir (https://docs.sentry.io/security-legal-pii/scrubbing/server-side-scrubbing/).

### Zayıf yanlar
- Log araması yalnızca mesajda ve büyük/küçük harfe duyarlıdır. Tüm JSON'da arama yoktur. Sorgu penceresi plana göre 7, 14 veya 30 gündür (https://docs.sentry.io/product/logs/).
- Self-hosted ağırdır ve AI içermez (https://develop.sentry.dev/self-hosted/).

### Ne alalım
Sorun durum makinesi, "sonraki sürümde çözüldü", sürüme göre yeni/gerileyen listesi, gruplama nedenini gösterme, sürümlü gruplama algoritması, CI'da araç token ölçümü.

## 4. Karşılaştırma

Satırların kaynakları yukarıdaki bölümlerdedir.

| | Datadog | Elastic | Sentry |
|---|---|---|---|
| Kendi sunucunda | Görülmedi | Evet | Evet, 53 servis |
| Lisans | Kapalı | AGPL/SSPL/ELv2, x-pack ELv2 | FSL |
| Log deseni | 10.000 örnek | Platinum | Görülmedi |
| MCP | Var (SaaS) | Enterprise | Var, self-hosted destekli |
| MCP çıkışında maskeleme | Görülmedi | **Yok (belgede yazıyor)** | Alımda temizleme |
| Deploy sonrası yeni hata | Var | Deploy notu var, liste görülmedi | Var, güçlü |
| Şüpheli commit | Stack trace ile | Görülmedi | Stack trace ile |
| Geçmiş çözüm hafızası | Var | Deneysel | Görülmedi |

[Çıkarım] Boş alan: hafif kurulum, düz loglarda desen ve sürüm eşleme, maskeli ve bütçeli MCP, çözüm hafızası.

## 5. Token azaltma araçları

| Araç | Lisans | Ne yapar | Sonuç |
|---|---|---|---|
| Headroom, https://github.com/headroomlabs-ai/headroom | Apache-2.0 | Araç çıktısını sıkıştırır, aslını id ile geri verir | SRE hata ayıklama 55.957 → 24.340 token, %57 **[Üretici iddiası]** |
| context-compress, https://github.com/Open330/context-compress | MIT | Çıktıyı indeksler, 8 MCP aracıyla aratır | %93'e kadar **[Üretici iddiası]** |
| context-mode, https://github.com/mksglu/context-mode | ELv2 | Benzer yaklaşım | Ayrıntısı incelenmedi |
| RTK, https://github.com/rtk-ai/rtk | Apache-2.0 ve BUSL-1.1 | Komut çıktısını filtreler | %90'a kadar **[Üretici iddiası]** |
| mcp-compressor, https://github.com/atlassian-labs/mcp-compressor | Apache-2.0 | Araç tanımlarını kısaltır | %97'ye kadar **[Üretici iddiası]** (https://www.atlassian.com/blog/developer/mcp-compression-preventing-tool-bloat-in-ai-agents) |
| TOON, https://github.com/toon-format/toon | MIT | JSON yerine kısa format | Ölçümü incelenmedi |

**Kanıtın öbür yüzü**
- Headroom'un kendi belgesi, eski tablonun tekrarlanabilir bir ölçüme bağlanamadığını ve sayıların tek örnekli olduğunu kabul eder. Kısa ve yoğun içerikte az kazandırır (https://docs.headroomlabs.ai/docs/limitations). Doğruluk testlerinin hiçbiri olay teşhisi değildir.
- Bağımsız bir pilot (N=1) ortalama **%10,2** istek sıkıştırması ve tur başına yaklaşık 0,9 sn gecikme ölçtü. Yazar kendi ürününün ölçüm düzeneğini kullandığını belirtir (https://github.com/headroomlabs-ai/headroom/issues/645).
- Bir kullanıcı uzun kodlama oturumunda %0,3 bildirdi (https://github.com/headroomlabs-ai/headroom/issues/1696).
- RTK da çıktıda %90 kesintinin faturada %90 kesinti olmadığını yazar (https://github.com/rtk-ai/rtk).

**İstemci sınırı:** Claude Code MCP çıktısını varsayılan **25.000 token** ile sınırlar, 10.000'de uyarır, 50.000 karakteri aşan sonucu dosyaya yazar (https://code.claude.com/docs/en/mcp).

[Çıkarım] Bu araçlara bağımlı olmayalım. Alınacak fikirler: aslını id ile geri verme, hataları ve uç değerleri koruma, ilk ve son satırları tutma.

## 6. Log şablonu madenciliği

### Lisans
- Drain3 **MIT** (https://github.com/logpai/Drain3/blob/master/LICENSE.txt). Son push Şubat 2025, bakımı yavaş (https://github.com/logpai/Drain3).
- Loghub ve Loghub-2.0 **veri setleri yalnızca araştırma ve akademik kullanım** için serbest (https://github.com/logpai/loghub/blob/master/LICENSE, https://github.com/logpai/loghub-2.0/blob/main/LICENSE). [Çıkarım] Ürün CI'ında kullanmadan önce hukuki görüş alınmalı. Kendi sentetik setimizi üretmek daha güvenli.

### Yayımlanmış doğruluk
Ortalamalar, Loghub-2k / Loghub-2.0 (https://github.com/logpai/loghub-2.0/blob/main/RQs_experiments/RQ2/effectiveness_results.csv):

| | GA (gruplama) | FGA | PA (satır) | FTA (şablon) |
|---|---|---|---|---|
| Drain | 0,85 / 0,84 | 0,74 / 0,55 | 0,32 / 0,47 | 0,28 / 0,28 |
| AEL | 0,81 / 0,86 | 0,68 / 0,56 | - | - |
| LogPPT | 0,76 / 0,56 | 0,86 / 0,59 | 0,71 / 0,76 | 0,64 / 0,49 |

- GA sık görülen şablonlarla şişer. Nadir şablonlar için FGA ve FTA'ya bakılmalı. Parametresiz loglarda Drain 0,95'in üstündedir, 5'ten çok parametrede başarı çöker (https://arxiv.org/abs/2308.10828).
- [Çıkarım] Nadir ve yeni desenler tam da "deploy sonrası yeni" özelliğinin ihtiyacı. Drain burada en zayıf.

### Bilinen zayıflıklar
- Eğitilmiş mesaj sonradan eşleşmeyebilir. Şablon değiştikçe ağaçtaki yol tutmaz (https://github.com/logpai/Drain3/issues/48).
- Çoklu iş parçacığı ve çoklu süreç için tasarlanmamıştır. Geliştirici tek CPU'da saniyede binlerce mesaj der (https://github.com/logpai/Drain3/issues/16).
- Loghub-2.0 zamanlarından yaklaşık 8.500 satır/sn çıkar **[Bizim hesabımız]**, Python sürümü (https://github.com/logpai/loghub-2.0).
- [Çıkarım] Şablon metni zamanla değişir. Metnin hash'i kimlik olursa, eski bir desen "yeni" görünebilir. Kalıcı desen kimliği ve birleşme kaydı gerekir.

### Hazır yollar ve portlar
- **OTel Collector `drainprocessor`** (alfa): `log.record.template` yazar. Kalıcı anlık görüntü ve ısınma destekler. Her collector'ın ağacı ayrıdır, şablonlar başta farklı olabilir. **Parametre çıkarma ham değeri yazar**, yani kişisel veri sızabilir (https://github.com/open-telemetry/opentelemetry-collector-contrib/tree/main/processor/drainprocessor).
- **Go:** `Jaeyo/go-drain3` MIT, OTel bunu kullanır (https://github.com/Jaeyo/go-drain3). `faceair/drain` MIT (https://github.com/faceair/drain). Loki'nin desen kodu da faceair'in MIT başlığını taşır (https://github.com/grafana/loki/blob/main/pkg/pattern/drain/drain.go).
- **.NET:** `DrainDotNet` MIT, 3 yıldız, dosya odaklı (https://github.com/MrRazor22/DrainDotNet). [Çıkarım] Üretim için denenmemiş sayılmalı. Algoritma küçük, .NET'te kendimiz yazmak makul.

### Yüksek hacim için sonuç [Çıkarım]
1. SDK mesaj şablonunu göndersin (`"Order {id} failed"`). Kimlik şablonun hash'i olsun. Bu yol Drain'e hiç girmez.
2. Şablonsuz loglarda önce maskele, sonra maskeli metnin hash'ini önbellekte ara. Yalnızca önbellekte olmayan satır Drain'e gitsin.
3. Desen sayaçlarını alımda dakikalık topla. Sorgu ve MCP bu küçük tabloyu okusun.
4. Desen sayısına üst sınır koy, taşanları "diğer" say ve bunu göster.

## 7. Ajan ölçümleri

| Çalışma | Ne ölçer | Öne çıkan sonuç | Bize uygunluk |
|---|---|---|---|
| LogDx-CI, https://arxiv.org/abs/2605.28876 | 35 CI hatası, 11 log küçültme yöntemi | Ayrıntısı aşağıda | **Yöntem olarak en yakın** |
| RCAEval, https://github.com/phamquiluan/RCAEval | 735 vaka, RE2 ve RE3'te log var, MIT | Ajan modu token ve maliyet kaydeder | **Altyapı olarak en iyi** |
| OpenRCA, https://openreview.net/forum?id=M4qNIzQYpd | 335 arıza, 68 GB telemetri | En iyi %11,34 (makale) | Ağır |
| ORCA-bench, https://arxiv.org/abs/2607.28545 | 1.079 görev, arızasız kontrol dahil | En iyi %25,3 orta, %10,0 zor. En zayıf model raporların %40'ında olmayan neden uydurdu | Kontrol görevi fikri |
| SLS-Bench, https://arxiv.org/abs/2610.16412 | 90 olay, sentetik log | En iyi 0,73, olay başına 1,56–2,19 $ | Sentetik üretim fikri |
| ITBench-AA, https://artificialanalysis.ai/evaluations/itbench-aa | 59 görev, 3 tekrar | En iyi %56,2 | Tekrar düzeni |
| ClickHouse, https://clickhouse.com/blog/llm-observability-challenge | Ham SQL MCP ile 4 arıza | Claude Sonnet 4: inceleme başına 1,03–1,97M giriş token'ı, 3,15–5,97 $ **[Üretici iddiası]** | Ham MCP taban çizgisi |

**LogDx-CI ayrıntısı** (https://arxiv.org/abs/2605.28876):

| Yöntem (tek atış) | Puan | Token/vaka |
|---|---|---|
| grep + rtk + tail | 0,670 | 19.844 |
| grep | 0,639 | 88.355 |
| Son 200 satır | 0,614 | 6.108 |
| Ham log | 0,353 | 275.248 |
| Agresif filtre (`rtk-log`) | 0,249 | 810, emin yanlış %13,3 |

Ajan araç kullanabildiğinde puanlar 0,688–0,749 aralığına sıkışır. Fark maliyette ve araç sayısında kalır. Sınırları: küçük set, tek yazar, AI taslaklı etiketler, CI logları.

**Diğer dersler**
- Basit "son 200 satır" güçlü bir rakiptir. Mutlaka kıyasa girmeli.
- SLS-Bench'te incelenen araç çıktılarının **%21'i önceden hesaplanabilirdi**: şema, zaman aralığı, servis listesi, hata ve şablon özeti, dakikalık hacim (https://arxiv.org/abs/2610.16412). Olay paketinin içeriği için doğrudan kanıt. Yalnızca 10 iz incelenmiş.
- Datadog'da servis bağlamını önden yüklemek bazı durumlarda sonucu **kötüleştirdi**, çünkü alakasız sinyal getirdi. Değerlendirmeye alakasız bileşen eklemek başarıyı yaklaşık %11 düşürdü ama testi gerçekçi yaptı **[Üretici iddiası]** (https://www.datadoghq.com/blog/engineering/bits-ai-eval-platform/).
- RCAEval'de yalnızca prompt değişince 10 vakada AC@1 0,60'tan 1,00'e çıktı (https://github.com/phamquiluan/RCAEval/blob/HEAD/docs/AGENTS.md). Prompt bütün kollarda aynı olmalı.
- 11 alt sistemlik bir denetim, küçük farkla önde olan 8 yöntemden 6'sının bazı sistemlerde geri düştüğünü buldu. Vaka bazlı çıktı yayımlanmasını önerir (https://arxiv.org/abs/2606.29159).
- OpenRCA eleştirisi: bazı etiketli nedenler verideki sinyalden bulunamıyor (https://traversal.com/blog/openrca-isnt-root-cause-analysis-why-that-matters, rakip üretici). Vakalarımızda kanıtın logda gerçekten bulunduğunu elle doğrulamalıyız.

## 8. Önerilen tasarım ve ölçüm planı [Çıkarım]

### 8.1 MCP tasarımı
1. **Ana araç `get_incident_packet`.** İçinde: zaman aralığı, etkilenen servisler, dakikalık hacim, en çok artan ve **ilk kez görülen** desenler, desen başına 1–2 maskeli örnek, son deploy ve commit aralığı, benzer geçmiş olay.
2. **Bütçe.** Paket hedefi 2.000–4.000 token, `max_tokens` ile ayarlanır. Bu hedef bizim başlangıç tahminimiz, ölçümle değişmeli. Hiçbir cevap 10.000 token'ı aşmasın, çünkü Claude Code orada uyarır.
3. **Kesinti görünür olsun:** `is_truncated`, atlanan sayı, devam imleci, desen kimliği.
4. **Derine inme araçları:** `list_patterns`, `compare_windows`, `aggregate_logs`, `get_log_samples`, `get_log_context`, `find_similar_incidents`. Toplam 10 civarında araç.
5. **Format:** tablo için CSV benzeri, iç içe veri için kısa YAML. JSON seçenek olarak kalsın.
6. **Boş sonuç ile hata ayrılsın.**
7. **Alakasız sinyal pakete girmesin.** Her satırın neden orada olduğu yazılsın: "yeni", "12 kat arttı", "deploy'dan 3 dk sonra".
8. **Neden değil kanıt sunsun.** "Deploy sonrası ilk kez görüldü" densin, "deploy bozdu" denmesin.
9. **Maskeleme iki yerde:** alımda ve MCP çıkışında. Tutarlı takma ad, sunucuya özel anahtarlı HMAC ile üretilsin.
10. **Log metni güvenilmez veridir.** Log içine yazılmış talimatlar ajan için ayrı alanda, veri olarak işaretlensin.
11. **Araç tanımı token'ı CI'da ölçülsün,** üst sınırı aşan PR kırılsın.

### 8.2 "Kim bozdu"
- Stack trace varsa: uygulama karesi, blame, son commit.
- Yoksa: logu yazan kaynak dosya ve satır (SDK gönderebilir) veya mesaj şablonunun depoda aranması.
- O da yoksa: ilk görüldüğü sürümün commit aralığı. Güven düzeyi her zaman yazılsın.

### 8.3 Ölçüm: ham log arama ile olay paketi
**Kollar**

| Kol | İçerik |
|---|---|
| A | Yalnızca ham log arama aracı |
| B | A ve toplama/desen araçları |
| C | Yalnızca olay paketi, araç yok |
| D | Olay paketi ve derine inme araçları (ürün) |
| T | Son 200 satır ve grep taban çizgisi |

**Veri**
- RCAEval RE2 ve RE3'ten loglu vakalar.
- Kendi örnek uygulamamızda bilinen commit ile bozulmuş 30–50 vaka. "Yeni sürümden beri" ve "kim bozdu" soruları RCAEval'de olmadığı için gerekli.
- Vakaların en az %20'si **arızasız kontrol** olsun. Her vakada alakasız gürültü bulunsun.
- Hacim kademeleri: 10 bin, 1 milyon, 100 milyon satır. Paket token'ı hacimle büyümemeli.

**Kurallar**
- Aynı model, aynı prompt, aynı tur sınırı. En az 2 model, vaka başına en az 3 tekrar.
- Görev kör verilsin: vaka adı ve enjeksiyon zamanı sızmasın.
- Vakaların bir kısmı sona kadar saklansın, tasarım onlara göre ayarlanmasın.

**Ölçütler**
- Doğruluk: AC@1, AC@3, doğru sürüm ve commit, gerekli kanıtı bulma oranı.
- Zarar: **emin yanlış oranı**, kontrol vakasında uydurma arıza oranı.
- Maliyet: giriş, çıkış ve önbellek token'ı ayrı; araç tanımı token'ı; araç çağrısı; süre; dolar.
- Ana sayı: **doğru cevap başına toplam token.**
- Sonuç ortalama değil, vaka bazlı eşli farkla ve güven aralığıyla verilsin. Ham izler yayımlansın.

**Başarı eşiği önerisi:** D, A'ya göre toplam token'ı en az %70 azaltsın, AC@1 düşmesin, emin yanlış oranı artmasın. Bu eşik tahmindir, pilot sonrası sabitlenmeli.

**Sıra:** önce 10 vakalık pilot, sonra eşikleri yazıp sabitleme, sonra tam koşu.

## 9. DOĞRULANAMADI

| Konu | Nereye bakıldı |
|---|---|
| Datadog MCP'nin ayrı fiyatı | Fiyat listesi, AI kredileri sayfası, MCP belgesi |
| Datadog log araçlarının sayısal token sınırı | MCP ana sayfası ve araç sayfası. Sayı yalnızca `get_signals_for_scope` için var |
| Datadog desen algoritması | Log Patterns sayfası |
| Elastic üretim kurulumu için resmî toplam boyut ve fiyat | Docker Compose, abonelik ve fiyat sayfaları |
| Elastic'te commit eşleme | Deploy notu, yerleşik araçlar, Observability Agent Builder sayfaları |
| Sentry'de geçmiş çözüm hafızası | Seer sayfası, MCP araç kataloğu |
| Sentry loglarında desen gruplama | Logs ürün sayfası |
| OpenRCA 2.0'ın sonuçları | Arama sonuçları. Makale okunmadı |
| ORCA-bench için dolaşan %78,4 | Birincil olmayan bir sıralama sitesi. Kullanılmadı |
| Headroom ve benzerlerinin olay teşhisinde doğruluğu koruduğu | README, sınırlar sayfası, issue 645. Böyle bir ölçüm bulunamadı |
| `DrainDotNet` hızı ve üretim kullanımı | README, NuGet. Bağımsız ölçüm yok |

**Yöntem notu:** Sayfaların çoğu ham metin olarak indirilip arandı. Datadog araç sayısı, Sentry servis sayısı ve Elastic kademeleri bu ham dosyalardan çıkarıldı. Hiçbir ürün kurulmadı, hiçbir ölçüm tarafımızdan tekrarlanmadı.
