# Ölçüm sonuçları

Tarih: 2026-12-22 ve 2026-12-23. Bütün ölçümler tek bir geliştirme bilgisayarında yapıldı. Makine başka işlerle doluydu (işlemci %100'e yakın, boş bellek az), bu yüzden hızlar **alt sınır** gibi okunmalı. Sunucuya özel makinede ölçüm yapılmadı.

## 1. AI kaç token harcıyor

**Soru:** Bir AI ajanı arızanın nedenini, olay paketi ve araçlarımızla, ham log aramasına göre daha az token harcayarak ve doğruluk kaybetmeden bulabiliyor mu?

**Yöntem:** Her senaryo 8 saatlik, yaklaşık 76 bin satırlık yapay log üretir; arıza son bir saatte başlar. Model `claude-sonnet-5-6`, orta düşünme düzeyi, her senaryo ve kol için 3 tekrar. Doğru sayılması için cevap hem arızalı servisi hem kök nedeni bulmalı. Arızasız kontrol senaryolarında "arıza yok" demeli. Token sayısı, önbellekten okunanlar dahil bütün girdi ve çıktının toplamıdır. Kod: [bench/TokenBench](../bench/TokenBench), ham sonuçlar: [results](../bench/TokenBench/results).

| Kol | Model ne görüyor |
|---|---|
| A | Yalnızca ham log arama aracı (yaygın log MCP'lerinin yaptığı) |
| T | Son 200 satır, araç yok |
| C | Yalnızca olay paketi, araç yok |
| D | Ürünün MCP araçları: olay paketi ve inceleme araçları |

### Kör sınav: asıl sonuç

Dört senaryoyu paketin kodunu görmeyen ayrı bir ajan yazdı. Sonucu gördükten sonra paket değiştirilmedi.

| Kol | Doğru | Emin ama yanlış | Ortalama token | Doğru cevap başına token | Tur | Liste fiyatı |
|---|---|---|---|---|---|---|
| A, ham arama | 11/12 | 0 | 322.429 | 351.741 | 21,3 | 0,366 $ |
| **D, ürün** | **11/12** | **0** | **42.082** | **45.907** | **10,3** | **0,065 $** |
| C, yalnız paket | 9/12 | 0 | 4.277 | 5.702 | 1 | 0,026 $ |

Ürün aynı doğrulukla **7,7 kat az token** harcadı. Hedef 5 kattı. Para farkı daha küçük, 5,6 kat, çünkü ham aramanın tokenlarının çoğu ucuz önbellek okumasıdır.

Yanlışlar:
- Sunucu saati kayması (`skew`): paket belirtiyi gösteriyor ama hangi sunucunun saatinin ileri olduğunu göstermiyor. C üç kez, D bir kez bulamadı. **Bilinen zayıflık.**
- Fiyat dosyası (`import`): A bir kez ilgisiz bir deploy'u suçladı.

### Geliştirme senaryoları

Paket bu senaryolara bakılarak iyileştirildi, o yüzden son satırlar sınav değil, gerileme testidir.

| Tur | Senaryo | A | T | C | D |
|---|---|---|---|---|---|
| İlk paket | 10 | 29/30 · 397.805 | 28/30 · 13.460 | 23/30 · 7.234 | 30/30 · 48.766 |
| İkinci paket, o ana dek görülmemiş dört senaryo | 4 | 12/12 · 408.949 | 0/12 · 12.466 | 9/12 · 3.931 | 11/12 · 39.632 |
| Son paket | 14 | yeniden ölçülmedi | yeniden ölçülmedi | 42/42 · 3.836 | 42/42 · 25.482 |

- İlk pakette C altı kez emin ama yanlış cevap verdi. Eksikler: hatanın tek sunucuda yoğunlaştığı, duran iş satırı, trafik artışının etkisi. Üçü de pakete eklendi.
- İkinci turda "sessizce duran iş" kaçtı: iş pencerenin ortasında durmuştu, sayacı sıfır değildi. Son paket, satırın son görülmesinden bu yana kaç kez daha gelmesi gerektiğini hesaplar.
- "Son 200 satır" (T) ucuzdur ve hata o an sürüyorsa çoğu kez yeter. Ne zaman başladığını, neyin değiştiğini ve duran bir işi gösteremez.

### Sınırlar

- Loglar yapaydır. Gerçek bir şirketin logunda denenmedi.
- Tek model denendi. 12 cevaplık kollarda bir cevaplık fark anlamlı değildir; "doğruluk aynı" ifadesi bu örnek boyutunda geçerlidir.
- Fiyatlar model liste fiyatından hesaplandı.

## 2. Yük

Yükleyici her satıra sıra numarası verir, sonunda veritabanındaki satırlarla karşılaştırır. Kod: [bench/LoadTest](../bench/LoadTest).

| Deneme | Hız | Yanıt süresi | Kayıp | Çift |
|---|---|---|---|---|
| 3 milyon satır, 8 bağlantı | 254 bin satır/sn | ortanca 24 ms | 0 | 0 |
| 6 milyon satır, 64 bağlantı, Docker ağı içinde | 81 bin satır/sn | ortanca 688 ms | 0 | 0 |
| 1 milyon satır, sabit 20 bin satır/sn | 20 bin satır/sn | ortanca 124 ms, %99'u 622 ms altında | 0 | 0 |

İlk iki satırın farkı üründen değil, koşuldan: ikincisinde yükleyici, sunucu ve veritabanı aynı kısıtlı Docker makinesini paylaşıyordu. Yanıt, satırlar diske yazıldıktan sonra verilir. Disk kullanımı satır başına yaklaşık 57 bayt (13 milyon satır 745 MB).

**Sorgular**, 10 milyon satırda: arama, süzme, grafik, servisler ve kalıpların çoğunun ortancası yarım saniyenin altında. En yavaşlar öznitelik karşılaştırmalı grafik (1,3 sn) ve olay paketi (1,2 sn). Saniyede 20 bin satır yazılırken süreler benzer kaldı.

## 3. Bozulunca ne oluyor

`bench/LoadTest/chaos.sh` yük sürerken bir parçayı bozar, sonra satırları sayar.

| Senaryo | Sonuç |
|---|---|
| Veritabanı yük sırasında kapandı, sonra açıldı | kayıp 0, çift 0 |
| Sunucu üç kez `kill -9` ile öldürüldü | kayıp 0, çift 0 |
| Kuyruk sınırı doldu (30 MB) | 323 istek 503 aldı ve yeniden denedi; kayıp 0, çift 0 |
| Disk gerçekten doldu (25 MB'lık disk) | 374 istek 503 aldı ve yeniden denedi; kayıp 0, çift 0 |

İlk denemede sunucuyu öldürmek 500 bin satırda 19 bin çift kayıt üretmişti: satırlar diske yazılmış ama yanıt gidememişti, istemci de yeniden göndermişti. SDK'lar artık her partiye bir kimlik verir (`X-Batch-Id`), sunucu 10 dakika içinde aynı kimliği ikinci kez yazmaz.

## 4. SDK'lar

`sdks/e2e/run.mjs`: her SDK 1.202 satır gönderir. Sunucu önce kapalıdır, sonra 503 verir, sonra çalışır. Satırlar API ve MCP üzerinden sayılır.

- Serilog, Microsoft.Extensions.Logging, NLog, Node, pino, winston, Python, Go, Java (Logback appender), Log4j2, PHP, Ruby, Rust: 13/13, her birinde 1.202/1.202 satır, hata türü ve kod satırıyla.
- Tarayıcı SDK'sı: başka bir adresteki sayfadan log, yakalanmamış hata ve reddedilen promise geldi.
- Yanlış anahtar, hiç açılmayan sunucu ve hiç cevap vermeyen sunucu: uygulama en geç 8,1 saniyede kapandı, takılmadı.
- Kuyruk taşması: 15.000 satırın 10.500'ü geldi, 4.500'lük kayıp tek satırda doğru sayıyla bildirildi.
- Temiz kurulum: `tools/try-install.sh` ürünü sıfırdan kurar, 13 SDK'yı dener, yeniden başlatır, kaldırır.
