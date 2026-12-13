# Google Form aktarımı

## Test formunu bağlama

Proje şartnamesinin §4.6 bölümünde form soruları listelenmemiştir. Resmî bağlantı, zorunlu sorular ve soru türleri eDestek üzerinden teyit edilmelidir. Demo için düzenleyebildiğiniz ayrı bir ekip test formu ve kurgu öğrenci bilgileri kullanın.

1. Test formuna **Aktarım işlem anahtarı** adlı kısa yanıt sorusu ekleyin. Aktarım sırasında Apps Script bu soruya tekil işlem anahtarını yazar.
2. Google Apps Script projesine [Code.gs](../integrations/google-forms/Code.gs) dosyasını ekleyin. Proje saat dilimini `Europe/Istanbul` yapın. Proje ayarlarındaki komut dosyası özelliklerinde aşağıdaki değerleri girin.

   | Özellik | Değer |
   | --- | --- |
   | `FORM_ID` | Formun düzenleme bağlantısındaki kimlik, `/forms/d/<kimlik>/edit`. |
   | `FORM_KEY` | Uygulamadaki `GoogleForm:FormKey` ile aynı sabit anahtar. |
   | `OPERATION_QUESTION_ID` | Aktarım işlem anahtarı sorusunun sayısal kimliği. |
   | `SHARED_SECRET` | Rastgele, en az 32 karakterlik gizli anahtar. |

   Önce `FORM_ID` girip `logQuestionIds` işlevini editörde çalıştırın. Çalıştırma günlüğündeki sayısal kimlikleri hem işlem anahtarı sorusu hem de uygulamanın alan eşleştirmesi için kullanın.
3. Apps Script'i web uygulaması olarak dağıtın. Dağıtımı formu düzenleyebilen ekip hesabı çalıştırmalı ve C# sunucusu web uygulamasına erişebilmeli. C# istemcisi Google oturumu açmadığı için dağıtımın oturum açmadan erişim seçeneğine izin vermesi gerekir. İstekler ortak gizli anahtarla denetlenir. `/exec` ile biten dağıtım adresini kopyalayın. [Google web uygulaması kılavuzu](https://developers.google.com/apps-script/guides/web)
4. Uygulamanın `GoogleForm` bölümünü [README örneğine](../README.md) göre test formuna uyarlayın. `ResponseUrls` öğrenciye verilen yanıt bağlantılarını, `Fields` ise Ek-16 alanı ile form sorusu kimliğinin eşleşmesini taşır. Apps Script adresini `GoogleForm__AppsScriptUrl` ortam değişkenine, ortak anahtarı `GoogleForm__SharedSecret` ortam değişkenine yazın. Gizli anahtarı Git'e eklemeyin.

Test göndericisi kısa ve uzun metin, tarih, açılır liste, çoktan seçmeli ve onay kutusu sorularını destekler. Seçenekler formda yazıldığı biçimle eşleşmelidir. Örneğin `WorkDays` alanı, `Monday, Tuesday` biçiminde İngilizce gün adları üretir. Tarih sorusunda yılı etkinleştirin. Hesaba bağlı e-posta toplama ve dosya yükleme gibi alanlar bu akışın dışında kalır.

## Aktarımın işleyişi

- Başvuru tamamlanırken son onaylı Ek-16'nın doğrulanmış alanları eşleştirilir. Durum geçişi ve aktarım kaydı aynı SQLite işlemi içinde yazılır. Eski onaylarda doğrulanmış alan kopyası yoksa belge mevcut kurallarla yeniden karşılaştırılır.
- Form bağlantısı isteğe bağlıdır. Form ayarı veya başvurunun form bağlantısı yoksa aktarım kaydı oluşmaz. Eksik form eşleştirmesi, Apps Script adresi veya gizli anahtar tamamlanan başvurunun yönetici raporunda gösterilir. Ayarları güncelledikten sonra uygulamayı yeniden başlatın. Eski tamamlanmış başvurular için rapordan **Gönderimi başlat** seçilebilir.
- Kuyruk çalışanı hazır kaydı alır, önce deneme bilgilerini saklar ve ardından Apps Script'e gönderir. Geçici hatalarda ilk dört bekleme süresi 15, 30, 60 ve 120 saniyedir. Otomatik denemelerde kayıtlı yanıt kopyası kullanılır. Yönetici **Gönderimi yeniden dene** düğmesine bastığında son onaylı belge güncel soru ayarlarıyla yeniden eşleştirilir. Hedef form anahtarı ve işlem anahtarı korunur.
- Apps Script bir seferde bir gönderim işler ve işlem anahtarıyla eşleşen Google yanıtını arar. Önceki yanıt bulunursa aynı yanıt kimliğini döndürür. Yeni yanıt ancak aynı anahtarı taşıyan kayıt bulunamadığında oluşturulur. [Google Forms yanıt gönderimi](https://developers.google.com/apps-script/reference/forms/form-response)
- Tamamlanan başvuru yeni bir belge için yeniden açılırsa bekleyen eski aktarım iptal edilir. Devam eden gönderim bitene kadar belge değişikliği bekler. Daha önce gönderilmiş yanıt Google Form'da kalır. Yeni onaylanan belge ayrı bir aktarım oluşturur.
- Yönetici raporundaki kart, `GoogleFormTransferSummary` üzerinden durum, deneme sayısı, sonraki deneme ve hata bilgisini alır. Bu model panelde de kullanılabilir.

## Final demosu ve kontroller

1. Öğrenci formuna örneğin `https://example.com/form` yazıp uyarının açıldığını gösterin. Ardından tanımlı test formu bağlantısıyla başvuruyu kaydedin.
2. Kurgu Ek-16 yükleyin. Yönetici incelemesinde bir eksik işaretleyip başvurunun tamamlanamadığını gösterin. Düzeltilen ve doğrulanan belgeyi **Onayla ve tamamla** ile tamamlayın.
3. Yönetici raporundaki **Google Form aktarımı** kartının **Gönderildi** durumuna geçtiğini kontrol edin. Google Form'un **Yanıtlar** sekmesinde o işlem anahtarına ait tek bir yanıt bulunduğunu doğrulayın.
4. Algoritmayı anlatırken belge doğrulamasını, aynı işlemde kuyruk kaydının oluşturulmasını ve Apps Script'teki işlem anahtarı kontrolünü gösterin.

Depo kökünden yerel kontroller:

```sh
dotnet run --project tests/GoogleForms
node --test tests/GoogleForms/AppsScript.test.cjs
```

.NET kontrolü Word okuma, veri seti karşılaştırması, onay, SQLite kuyruğu ve yeniden denemeyi geçici bir veritabanıyla çalıştırır. Node kontrolü Apps Script'i yerel Google Forms benzetimiyle çalıştırır ve yanıt kaydedildikten sonra bağlantı kesildiğinde tek kayıt kaldığını doğrular. Canlı test için yukarıdaki ekip formu ve web uygulaması dağıtımı gerekir.
