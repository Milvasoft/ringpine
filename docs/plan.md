# Ürün planı

Tarih: 2026-12-22, son güncelleme 2026-12-23. **Durum:** 0.1 kapsamı yazıldı ve denendi; sonuçlar [measurements.md](measurements.md) dosyasında. Dayanak: [docs/research](research/) altındaki kaynaklı araştırma ve [bench](../bench/) altındaki kendi ölçümlerimiz.

## 1. Ne yapıyoruz

Kendi sunucuna tek komutla kurulan, açık kaynak bir log ürünü. Logu toplar, saklar, aratır, gösterir. Farkı şu: bir hata olduğunda insana da AI ajanına da binlerce satır yerine **kanıtlı, küçük bir olay paketi** verir.

**Hedef kullanıcı:** birkaç servisi olan ve AI ajanıyla kod yazan yazılım ekipleri. İlk giriş kapısı .NET ekipleri, çünkü Serilog/CLEF uyumuyla geçiş yalnızca adres değiştirmektir.

**Yapmayacaklarımız:** PromQL, APM profil aracı, SIEM kuralları.

## 2. Rakiplerdeki boşluklar ve cevabımız

| Boşluk (kaynak: araştırma dosyaları) | Bizim cevabımız |
|---|---|
| "Bu deploy'dan beri yeni hata" açık log ürünlerinin belgelerinde görülmedi | Kalıplar girişte çıkarılır ve kalıcı saklanır: ilk/son görülme, sürüm, sayı |
| Maskeleme yok, ücretli veya MCP çıkışında uygulanmıyor | Açık sürümde, varsayılan açık, hem girişte hem AI çıkışında |
| Yük altında sessiz veri kaybı | Onay yalnızca kayıt diske yazılınca verilir. Dolunca 429/503 ve `Retry-After` |
| MCP cevapları ve araç listeleri çok büyük | 8 araç, her cevapta token bütçesi, CI'da araç tanımı ölçümü |
| Yatay ölçek ücretli (Seq, Parseable) | Giriş ve sorgu sunucusu açık sürümde çoğaltılabilir. Veritabanı kopyalanabilir ve parçalara ayrılabilir; `tests/cluster` ile denendi |
| Kalıp kimliği ve sonuç geçici (Loki 3 saat) | Kalıcı kalıp tablosu ve birleşme kaydı |
| Geçmiş çözüm hafızası yok veya ücretli | Çözüm notu kalıba bağlanır, sonraki olayda pakete girer |

## 3. Mimari

```
SDK / OTLP / CLEF ──► giriş ──► disk kuyruğu ──► işleyici ──► ClickHouse
                      (kimlik,    (fsync,          (kalıp,        (log, kalıp,
                       sınır,      sonra 200)       parti)         dakikalık sayaç)
                       maskeleme)
                                                                       ▲
arayüz ─┐                                                              │
MCP ────┴──► sorgu API'si ──► olay paketi üretici ─────────────────────┘
```

- **Sunucu:** .NET 10, tek imaj. `ROLE=all|ingest|query` ile bölünür. Durumunu yalnızca disk kuyruğunda tutar, bu yüzden giriş ve sorgu ayrı ayrı çoğaltılabilir.
- **Kurulum:** `docker compose up -d`, iki konteyner: sunucu ve veritabanı.
- **Arayüz:** React ve TypeScript, sunucunun içinden sunulur.
- **Giriş uçları:** OTLP/HTTP (protobuf ve JSON), OTLP/gRPC, CLEF (Seq uyumlu), düz JSON satırları. Sonra: Elasticsearch `_bulk`, Loki push, GELF.

### Kullanıcılar ve uyarılar
- Kullanıcı, rol, sağlayıcı, kanal ve kurallar veritabanındaki `meta` tablosundadır; her sorgu sunucusu 5 saniyede bir bellek kopyasını yeniler. Veritabanı kapalıyken giriş, diskteki son kopyayla sürer.
- Her API ucu istediği yetkiyi taşır. Yetkisi yazılmamış uç varsa sunucu açılmaz.
- Oturum imzalı çerezdir. Parola değişince ya da hesap kapanınca eski oturumlar düşer. Rol değişikliği bir sonraki istekte geçerlidir.
- Kuralları aynı anda tek sunucu denetler; sıra `meta` tablosundaki süreli kayıtla tutulur.
- Dışarı giden isteklerde bulut üst veri adresleri kapalıdır. İç ağ adresleri açıktır, çünkü ürün iç ağda çalışır.
- Projeler ekipleri ve müşterileri ayırır: anahtar projeye bağlıdır, üye yalnızca kendi projelerini görür. SAML ve açık oturum listesi vardır. Şifreli SAML yanıtı desteklenmez.

### Yüksek hacim kuralları
1. Kayıt diske yazılmadan 200 dönülmez.
2. Kuyruk dolarsa 429/503 ve `Retry-After`. Bozuk veri 400. Hiçbir satır sessizce düşmez; düşen her şey sayılır ve arayüzde görünür.
3. Veritabanına büyük partiler yazılır. SDK her partiye kimlik verir (`X-Batch-Id`), sunucu 10 dakika içinde aynı kimliği ikinci kez yazmaz; yanıtı kaybolan partinin yeniden gönderilmesi çift kayıt üretmez.
4. Veritabanı kapanırsa giriş sürer, kuyruk disk sınırına kadar biriktirir.
5. Sorgu ve yazma ayrı kaynak profili kullanır. Her sorgunun süre, bellek ve satır sınırı vardır.
6. SDK'lar sınırlı bellek kuyruğu, parti, sıkıştırma, geri çekilmeli yeniden deneme ve düşen kayıt sayacı taşır. Uygulamayı asla bekletmez.

## 4. Veri modeli

- `logs`: zaman, seviye, servis, ortam, sunucu, sürüm, mesaj, şablon, kalıp kimliği, trace/span kimliği, hata türü, stack trace, kaynak dosya ve satır, öznitelikler.
- `patterns`: kalıp kimliği, şablon, seviye, servis, ilk görülme, ilk görüldüğü sürüm, son görülme, toplam.
- `pattern_minutes`: kalıp ve servis başına dakikalık sayaç. Karşılaştırma ve paket bunu okur, ham logu taramaz.
- `deploys`: servis, sürüm, commit, zaman. API ile gelir; gelmezse sürüm alanı değişince otomatik oluşur.
- `resolutions`: kalıp, neden, düzeltme, commit, yazan, onay.
- `metrics`: OTLP'den gelen temel metrikler (CPU, bellek, yeniden başlatma). Loglardan çıkan oran ve süreler `pattern_minutes` ve `logs` üzerinden hesaplanır.

**Kalıp kimliği:** SDK mesaj şablonu gönderirse şablonun özeti. Göndermezse önce değişkenler ayıklanır, sonra kalan metnin özeti önbellekte aranır. Yalnızca bulunamayan satır Drain ağacına gider. Kalıp sayısı servis başına sınırlıdır, taşan "diğer" sayılır ve gösterilir.

## 5. AI entegrasyonu

**Olay paketi** (hedef 2.000-4.000 token): zaman aralığı, etkilenen servisler, deploy'lar, deploy'dan sonra ilk kez görülen ve trafikten hızlı artan kalıplar, bunların zamana ve sunuculara dağılımı, ilk kez çıkan ve sessizce duran olağan satırlar, kalıp başına 1-2 maskeli örnek, istek zinciri, kod dosyası/satırı ve ilgili commit, benzer geçmiş çözüm. Her satırda neden orada olduğu yazar. Paket neden iddia etmez, kanıt sunar.

**MCP araçları:** `get_incident_packet`, `list_patterns`, `compare_windows`, `search_logs`, `aggregate_logs`, `get_log`, `get_trace`, `record_resolution`.

**Kurallar:** her cevapta token bütçesi, kesinti ve atlanan sayı; tablo için CSV; boş sonuç ile hata ayrımı; log metni "güvenilmez veri" olarak işaretlenir; gruplama ve karşılaştırma AI'sız çalışır.

**Arayüzde AI:** kullanıcı kendi anahtarını girer, "Açıkla" düğmesi aynı paketi modele yollar. Anahtar girilmezse ürünün geri kalanı eksiksiz çalışır.

## 6. SDK'lar

| Dil | İlk sürüm |
|---|---|
| .NET | Serilog sink'i, Microsoft.Extensions.Logging, NLog |
| JavaScript | Node istemcisi, pino, winston, tarayıcı |
| Python | `logging` handler'ı |
| Java/Kotlin | Logback appender'ı, Log4j2 appender'ı |
| Go | `log/slog` handler'ı |
| PHP | Monolog handler'ı |
| Ruby | `Logger` uyumlu istemci |
| Rust | `tracing` katmanı |
| Diğerleri | OTLP |

Hepsi aynı uç noktayı ve aynı test senaryosunu kullanır: gönder, sunucuyu kapat, geri aç, sayıyı karşılaştır.

## 7. Motor seçimi

Adaylar ClickHouse (Apache-2.0) ve VictoriaLogs (Apache-2.0). Ölçüm: [bench/EngineBench](../bench/EngineBench). Sonuçlar ve karar aşağıya işlenir.

### Ölçüm (2026-12-22)

Koşul: 5 milyon satır (1,6 GB JSON), motor başına 4 çekirdek ve 4 GB RAM, aynı makine. Makine başka işlerle doluydu; mutlak hızlar referans değildir, yalnızca karşılaştırma için kullanılır.

| Ölçüm (sorgular 2. turun ortancası) | ClickHouse 26.8 | VictoriaLogs 1.56 |
|---|---|---|
| Yazma, sorgu altındayken 2,5 milyon satır | 172.332 satır/sn | 178.661 satır/sn |
| Boşta bellek | 816 MB | 9 MB |
| Yük sonrası bellek | 1,2 GB | 644 MB |
| Disk | 232 MB (48,6 bayt/satır) | ölçülemedi |
| 24 saatlik histogram | 99 ms | 155 ms |
| Trace getirme | 13 ms | 17 ms |
| Nadir kelime | 8 ms | 3 ms |
| Yaygın kelime sayımı | 48 ms | 160 ms |
| Tek serviste son 200 hata | 53 ms | 9 ms |
| Öznitelik süzme | 349 ms | 19 ms |
| Deploy sonrası yeni kalıp | 89 ms | 77 ms |

İlk yükleme turunda VictoriaLogs 44.709, ClickHouse 105.581 satır/sn yaptı. Bu fark tekrar etmedi, bu yüzden yazma hızında bir kazanan yok.

**Karar: ClickHouse.** Hız belirleyici olmadı; ikisi de yeterli. Belirleyen üç şey:
1. Açık sürümde küme içi replikasyon, parçalama ve S3 var. VictoriaLogs'ta küme içi replikasyon yok, S3 henüz yayımlanmadı.
2. Kalıp geçmişi, dakikalık sayaç ve süre dağılımı yazma anında özet tabloya iner (materialized view). VictoriaLogs'ta bunun için ikinci bir veritabanı gerekirdi.
3. Metrik ve metadata aynı motorda durur, kurulum iki konteynerde kalır.

Bedeli bellek: ClickHouse boşta bile 800 MB ister. Zayıf olduğu öznitelik süzmesi için öznitelik değerlerine metin indeksi eklendi; 10 milyon satırda tek değer araması yarım saniyenin altında kaldı. İndekssiz karşılaştırma yapılmadı.

## 8. Lisans

**Apache-2.0.** Karar 2026-12-23'te verildi, sunucu ve SDK'ların tamamı için geçerli. Gerekçe: SDK'lar müşterinin uygulamasına gömülür, bu yüzden izin veren bir lisans şart. Rakiplerin çoğu AGPL veya SSPL; şirketlerin hukuk ekipleri bunlarda takılıyor. Apache-2.0 patent izni de verir. Bedeli: bir bulut şirketi ürünü alıp satabilir. Bu risk kabul edildi.

## 9. İsim

**Ringpine** (halka + çam, logodaki ağaç halkaları). Karar 2026-12-23'te verildi; önceki çalışma adı Logback, QOS.ch'nin Java kütüphanesiyle aynıydı. Paket depolarında ve GitHub'da aynı adda bir ürün görülmedi, resmi marka kayıtlarına bakılmadı. Ad, paket kimlikleri ve ad alanları [brand.json](../brand.json) içindedir, `tools/rename.mjs` hepsini birlikte değiştirir.

## 10. Sürüm sırası

1. **0.1:** giriş, kuyruk, ClickHouse, arama, canlı akış, arayüz, kalıplar, maskeleme, deploy, olay paketi, MCP, SDK'lar, loglardan metrik, temel OTLP metrikleri. **Bitti.**
2. **0.2:** kullanıcılar, roller, tek oturum açma (OIDC, LDAP), iki adımlı giriş, uyarı kuralları, bildirim merkezi ve kanallar, işlem kaydı, profil, ayarlar. **Bitti.**
3. **0.3:** projeler ve kotalar, sorun takibi, izler, panolar, metrik uyarıları, saklama kuralları, yedek ve geri yükleme, soğuk depo, Elasticsearch/Loki/GELF girişleri, SAML, dışa aktarma, Çince ve Fransızca, ClickHouse kümesi, hazır imaj, Helm. **Bitti.**

## 11. Test planı

- **Erişim ve uyarı:** `tests/access/run.mjs` gerçek Keycloak, OpenLDAP ve posta sunucusuyla: giriş, roller, yetki yükseltme denemeleri, 2FA, kanallar, kurallar, yeniden başlatma.
- **Özellikler:** `tests/features/run.mjs` projeler, sorunlar, saklama, yedek, soğuk depo, dış biçimler.
- **Küme:** `tests/cluster/run.mjs` iki parça ve ikişer kopya: kopya ve parça kapanması, disk kaybı, yedekle taşıma. Gönderilen = bulunan.
- **Birim:** ayrıştırıcılar, maskeleme, kalıp çıkarma, kuyruk.
- **Uçtan uca:** her SDK'dan gelen log arayüzde, API'de ve MCP'de görünür.
- **Dayanıklılık:** veritabanı kesintisi, sunucuyu öldürme, disk dolması, ani yük. Gönderilen = bulunan.
- **Yük:** sürekli hız ve ani yük; yazarken sorgu gecikmesi.

## 12. Token ölçümü

İlk 10 senaryo, sonra eklenen 4'er senaryoluk iki sınav seti; aynı model ve aynı prompt, senaryo başına en az 3 tekrar.

| Kol | İçerik |
|---|---|
| A | Yalnızca ham log arama aracı |
| T | Son 200 satır |
| C | Yalnızca olay paketi |
| D | Olay paketi ve inceleme araçları (ürün) |

Ölçülen: doğruluk, emin ama yanlış cevap oranı, giriş/çıkış token'ı, araç çağrısı, **doğru cevap başına token**. En az iki senaryo arızasız kontroldür.

**Hedef:** D, A'dan en az 5 kat az token harcar ve doğruluğu düşmez. Tutmazsa paket tasarımı düzeltilir ve yeniden ölçülür. Sonuç ne çıkarsa olduğu gibi yazılır.

**Sonuç (2026-12-23):** paketin görmediği dört senaryoda D ve A aynı doğrulukta (11/12), D 7,7 kat az token harcadı. Hedef tuttu. Ayrıntı ve sınırlar: [measurements.md](measurements.md).
