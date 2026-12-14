# Klasör istisnaları ve sistem dosyası koruması — tasarım

Tarih: 2026-12-14 · Durum: onay bekliyor

## Amaç

Bugün ArchiveX'in veri klasörünü veya kasasını (vault) içeren bir klasör (ör. `C:\`, kullanıcı profili) kaynak olarak eklenemiyor:
kayıt "overlaps ArchiveX's own data or managed vault" hatasıyla reddediliyor (`SqliteSourceService.RegisterAsync`). Kullanıcı bu
klasörleri ekleyebilsin; ArchiveX kendi dosyalarını ve sistem klasörlerini güvenli biçimde dışarıda bıraksın.

## Kapsam

Kullanıcının istediği:

1. ArchiveX veri klasörleri ve kasası zorunlu istisna; kullanıcı değiştiremez.
2. Sistem klasörleri varsayılan olarak dışlanır; kullanıcı taramaya dahil edebilir. Kritik sistem dosyalarında taşıma, silme ve
   yeniden adlandırma her durumda engellenir.
3. Kullanıcı kendi klasör istisnalarını sonradan ekleyip kaldırabilir.
4. İstisnalar yeniden tarama, otomatik tarama ve klasör izlemede de uygulanır.
5. Junction, sembolik bağlantı ve alternatif yol yazımları korumayı aşamaz.
6. İç içe kaynak ekleme koruması aynen devam eder.
7. İstisna ayarları kalıcı saklanır.
8. Güvenlik ve regresyon testleri.

Kapsam dışı: tek tek dosya istisnası, joker/desen ekranı, iç içe kaynaklar, yeni otomasyon ya da eşitleme özellikleri.

## Yaklaşımlar

| Yaklaşım | Artı / eksi | Karar |
|---|---|---|
| **A. Kaynak başına klasör yolu istisnaları + tek bir koruma politikası** (tarayıcı, izleyici, işlem planlayıcı ve yürütücü aynı politikayı sorar) | Kuralın tek yeri var; tüm yollar tutarlı. Yeni saklama alanı gerekir | **Seçildi** |
| B. Mevcut ada göre dışlama (`Sources.exclusions_json`) | Az iş; ama `ArchiveX` veya `Windows` adlı her klasörü atlar, yol güvencesi vermez | Reddedildi |
| C. `C:\` eklenince alt klasörleri ayrı kaynaklar olarak kaydetmek | Çekirdek değişmez; ama kökteki dosyalar ve yeni klasörler kaçar, onlarca kaynak oluşur | Reddedildi |

## Tasarım

### Üç ayrı küme

| Küme | İçerik | Tarama | Taşı / sil / ad değiştir | Kullanıcı değiştirebilir mi |
|---|---|---|---|---|
| **ArchiveX'e ait** | `IAppPaths.Root` (veritabanı, yedekler, loglar, ayarlar, önbellek), geçerli kasa, plugin sandbox profil klasörleri | Asla | Asla (hedef olarak da) | Hayır |
| **Kritik sistem** | `%WINDIR%`, `Program Files`, `Program Files (x86)`, `ProgramData`; her sürücü kökünde `Recovery`, `Boot`, `EFI`, `System Volume Information`, `$RECYCLE.BIN`, `pagefile.sys`, `hiberfil.sys`, `swapfile.sys`, `bootmgr` | Varsayılan dışarıda, dahil edilebilir | Her zaman engelli | Yalnızca taramayı |
| **Varsayılan istisna** | Kullanıcıların `AppData` klasörleri | Varsayılan dışarıda, dahil edilebilir | Normal | Evet |

Kullanıcının kendi eklediği klasörler dördüncü, serbestçe eklenip kaldırılan listedir.

Sistem klasörlerinin yeri Windows'tan sorulur; `C:\` sabit yazılmaz. Koruma yalnızca ekleme anında değil, kaynağın kök klasörü ne
olursa olsun geçerlidir (`C:\Windows` doğrudan kaynak olarak eklenmişse de taşıma/silme/ad değiştirme engellenir).

Engellenen işlemler: ad değiştirme, taşıma (kaynak ya da hedef), Geri Dönüşüm Kutusu'na gönderme, geri alma (undo/roll-back) ve
**kritik klasörlerin içine kopyalama** (tasarımcı kararı: oraya yazmak da sistemi bozabilir). Kritik bir dosyayı başka yere
kopyalamak ve salt okumak serbest. Bu, bugün çalışan bazı işlemleri (ör. `ProgramData` altındaki bir kaynakta ad değiştirme) artık
engeller.

### Kayıt

- İstek reddedilmez, **kök klasör bir ArchiveX klasörünün içinde değilse**. ArchiveX klasörünün kendisi ya da altı yine reddedilir.
- Kök, ArchiveX'e ait bir klasör ya da varsayılan istisna içeriyorsa eklemeden önce "Bu klasörde atlanacaklar" penceresi açılır:
  ArchiveX satırı kilitli, sistem ve AppData satırları işaretli (kaldırılabilir), "Klasör ekle" düğmesi, İptal / Ekle.
- Başka kaynakla çakışma kuralları (ADR-109) değişmez. İstisna olan bir klasör ayrı kaynak olarak **eklenemez**.

### Sonradan düzenleme

Kaynaklar sayfasında her klasör için "İstisnalar…" aynı pencereyi açar. Değişiklik kaydedilince bir yeniden tarama kuyruğa girer.
Tarama sürerken yapılan değişiklik bir sonraki taramada geçerli olur; kaydetme o taramayı iptal edip yenisini kuyruğa alır.

### Zaten kataloglanmış öğeler

Sonradan istisna yapılan klasördeki öğeler, onay penceresinde sayısı gösterilerek **ArchiveX Çöp Kutusu'na** alınır; diskteki
dosyalara dokunulmaz. İstisna kaldırılınca aynı öğeler etiket ve koleksiyonlarıyla geri gelir (klasörü kaynaktan kaldırıp yeniden
eklemedeki davranışın aynısı, ADR-156). İstisna altındaki hiçbir öğe "Missing" işaretlenmez.

Çöp'e alınan konum "istisna ile gizlendi" diye ayrıca işaretlenir (kullanıcının kendi sildiklerinden ayrılır). Çöp sayfasından tek
tek geri yükleme reddedilir ve "istisnayı kaldırın" denir; tarayıcı bu konumları uzlaştırmaya almaz. Öğenin başka kaynakta ya da
kasada kopyası varsa öğe Çöp'e gitmez; yalnız o konum gizlenir ve üzerinde dosya işlemi yapılamaz.

### Kenar durumlar (tasarımcı kararları)

- **İstisna klasörüne taşıma** (undo dahil) engellenir; kopyalama serbesttir ama kopya kataloglanmaz. Aksi hâlde dosya sessizce
  kütüphaneden kaybolur.
- **Diğer yazma yolları** (metadata ve plugin dışa aktarma, kasa taşıma) kritik klasörleri reddeder; ArchiveX'e ait klasörler
  için mevcut kontrolleri sürer. LAN alımı bu işin **kapsamı dışındadır** (ayrı issue).
- **Yarım kalmış işlemin devam/geri alması** kritik klasöre dokunacaksa engellenir; hiçbir şey silinmez, satır "engellendi" olur ve
  dosyanın tam yolu gösterilir.
- **Kökü bilerek sistem ya da AppData içinde seçilen kaynak** (ör. `C:\Windows`) taranır; işlem engeli yine geçerlidir.
- `$RECYCLE.BIN` ve `System Volume Information` her zaman dışarıda kalır (bugünkü davranış); pencerede açılabilir seçenek değildir.
- **İstisna klasörü yeniden adlandırılır ya da taşınırsa** istisna onu izler (göreli yol + klasör kimliği saklanır). Kimlik yoksa ve
  yol bulunamıyorsa pencerede "klasör bulunamadı" uyarısı gösterilir.

### Saklama

Kaynak başına, **kaynağın köküne göre göreli** klasör yolları (kaynak taşınsa da geçerli kalır) ve hangi varsayılanların açıldığı.
Yeni bir şema göçü (17). Zorunlu küme saklanmaz; her seferinde çalışma anında hesaplanır (kasa taşınırsa istisna da taşınır).
Mevcut ada göre dışlamalar olduğu gibi kalır. Mevcut kaynakların davranışı taramada değişmez: varsayılan istisnalar yalnızca yeni
eklenen kaynaklara uygulanır (tasarımcı kararı: güncellemeden sonra öğeler kendiliğinden Çöp'e gitmesin). Zorunlu küme ve kritik
işlem engeli tüm kaynaklara uygulanır.

### Yol güvenliği

- Bir klasörün korunup korunmadığı yazılışına göre değil kimliğine göre karar verilir: disk seri numarası + klasör dosya kimliği
  zinciri (ADR-107/109'daki `GetFolderChainAsync`) ve Windows'un çözdüğü son yol. 8.3 adları, `subst`, eşlenmiş sürücü, `\\?\`,
  `\\localhost\C$`, mount point ve junction aynı sonucu verir.
- Tarayıcı bağlantıları zaten izlemiyor; ek olarak her klasöre girerken korunan klasör kimlikleriyle karşılaştırır. Dosya kimliği
  vermeyen diskte (FAT, bazı ağ paylaşımları) çözülmüş göreli yol kullanılır.
- Dosya işlemlerinde kontrol hem planlamada (önizlemede sorun olarak görünür) hem yürütmede, her satır diske dokunmadan hemen önce
  yapılır. Dosya kimliğinin desteklenmemesi (FAT/exFAT, bazı paylaşımlar) hata sayılmaz; çözülmüş yolla karar verilir. Yol da
  çözülemiyorsa işlem **engellenir** (fail closed). Uzak sunuculardaki `Windows` klasörleri kritik sayılmaz; bu makineye dönen UNC
  yolları sayılır.

### İzleme ve otomasyon

- Klasör izleyici olayın yolunu yalnızca istisna filtresi için kullanır; istisna altındaki olaylar yok sayılır, hiçbir yol saklanmaz
  (ADR-118 korunur). Bu olmadan `C:\` izlenince ArchiveX'in kendi veritabanı yazıları taramayı sürekli tetikler.
- Zamanlanmış ve otomatik taramalar aynı tarayıcıyı kullandığı için istisnalar kendiliğinden geçerli olur.
- Otomasyonun başlattığı dosya işlemleri aynı planlayıcı ve yürütücüden geçtiği için aynı engeller geçerlidir.

## Onayla gelen koşullar (2026-12-14)

- Onaylanan seçenek: sonradan istisna yapılan klasörün öğeleri ArchiveX Çöp Kutusu'na gider.
- İstisna nedeniyle kaldırılan kayıtların fiziksel dosyalarına hiçbir koşulda dokunulmaz.
- Bu kayıtlar normal silinenlerden ayrı işaretlenir (`LibraryItems.exclusion_trashed`, `FileLocations.excluded_by`).
- Çöp boşaltma bu kayıtların metadata'sını silmez. ArchiveX'te bugün Çöp boşaltma işlemi yok; bu iş de eklemez. İleride eklenirse
  `exclusion_trashed` kayıtları atlamak zorundadır (ADR'ye yazılır).
- İstisna kaldırılınca etiket, koleksiyon, favori ve açıklama korunur (kayıt silinmez, yalnız işaretlenir).
- Kimliği doğrulanamayan klasör istisna sayılmaz (tasarımcı kararı): kayıtlı yolda artık başka bir klasör varsa hiçbir öğe Çöp'e
  gitmez ve istisna o klasöre aktarılmaz. İçeriği sızmasın diye o klasör taranmadan bekletilir (yeni öğe eklenmez, mevcutlar
  "Missing" olmaz) ve istisna penceresinde yeniden onay istenir.
- CI yalnız ilgili testler için kullanılır; iş akışı test filtresi sunmayıp tüm paketi çalıştırdığından bu işte CI
  başlatılmaz, testler yerelde koşulur.

## Testler

- Kayıt: ArchiveX klasörünü içeren kök kabul edilir; ArchiveX klasörünün kendisi ve altı reddedilir; çakışan kaynaklar hâlâ reddedilir.
- Tarama: zorunlu küme hiçbir ayarla kataloglanmaz; taşınmış kasa; yeniden tarama ve devam ettirilen tarama; istisna altı "Missing" olmaz.
- İstisna ekle/kaldır: öğeler Çöp'e gider ve etiket/koleksiyonlarıyla geri gelir; ayar yeniden açılışta korunur; şema 17 göçü.
- Aşma denemeleri: junction, symlink, 8.3 ad, `subst`, `\\?\`, `\\localhost\C$` ile hem tarama hem taşı/sil/ad değiştir.
- İşlemler: kritik küme için planlayıcı ve yürütücü (önizlemeden sonra junction değiştirilmesi dahil); undo/roll-back.
- İzleyici: istisna altındaki yazılar tarama başlatmaz; dışındakiler başlatır.
- Testler gerçek `C:\Windows`'a yazmaz; korunan kök listesi testte sahte klasörlerle enjekte edilir.

## Bilinen sınırlar

- `C:\` kaynakken C:'de başka kaynak eklenemez ve kasa C:'de yeni bir yere taşınamaz (mevcut çakışma koruması).
- `C:\` taraması uzun sürer, erişilemeyen klasörler "inaccessible" olarak raporlanır. Performans iyileştirmesi bu işin parçası değil;
  uygulama sonunda büyük ağaçla ölçülür.

- Kritik küme yalnız **çalışan Windows kurulumunu** (ve her sürücü kökündeki listelenen adları) kapsar. İkinci bir sistem
  diskindeki `Windows` / `Program Files` korunmaz.

## Planlayıcıya bırakılanlar

Sınıf ve tablo adları, politika servisinin katman yerleşimi, pencere düzeni ayrıntıları, en/tr metinler, ADR ve `docs/SECURITY.md`
güncellemeleri (İngilizce).
