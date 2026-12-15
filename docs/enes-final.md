# Enes’in final raporu ve demosu

## Öğrenci ve yönetici ekranları

Öğrenci kendi başvurusunda son yüklediği Ek-16 için düzeltilecek alanları ve yönetici gerekçesini görebilir. Yeni bir belge yüklendiğinde ekranda yeni belgenin kontrol sonucu esas alınır. Resmî veri setindeki karşılaştırma değerleri yönetici raporunda gösterilir.

Yönetici OCR raporunda belgeden okunan alanı, başvuru ve veri setindeki beklenen değeri ve uyuşmazlık gerekçesini görür. Görüntüden okunan alanlarda boş alan, okunamayan alan ve düşük güven durumları ayrı gösterilir. Yönetici panelindeki OCR filtresi son belgenin kaydedilen kontrol durumunu öğrenci adı, numarası ve başvuru durumu ile birlikte arar.

## Ek-17 çıktısı

Yönetici Tamamlandı sekmesinde başvuruları seçer. Sistem indirme isteğinde seçimin tamamını yeniden doğrular. Geçerli seçim için resmî MF-OGR-EK-17 formu doldurulur. Öğretim yılı, yarıyıl ve bölüm grupları ayrı form sayfalarına yazılır. Her form sayfasında en fazla 17 kayıt yer alır. Tarihler ve yarım gün değerleri Excel'de düzenlenebilir türlerde saklanır. [Ek-17 kullanım kılavuzu](ek17.md)

```mermaid
flowchart TD
    A[Öğrenci Ek-16 yükler] --> B[Yönetici okunan ve beklenen alanları karşılaştırır]
    B --> C{İnceleme uygun mu?}
    C -->|Hayır| D[Öğrenci kendi raporunu açıp belgeyi düzeltir]
    D --> A
    C -->|Evet| E[Başvuru tamamlanır]
    E --> F[Yönetici tamamlanan başvuruları seçer]
    F --> G[Sistem seçimi yeniden doğrular ve Ek-17 Excel çıktısını verir]
```

## Demo adımları

1. Kurgu öğrenci veri setini yükleyin. Öğrenci olarak başvuruya Ek-16 ekleyin ve yönetici olarak incelemeyi açın.
2. Eksik kaşeyi veya alan uyuşmazlığını kaydedin. Yönetici panelinde **Hatalı veya eksik** sonucuna göre filtreleyin. Öğrenci hesabında kendi raporundaki düzeltme maddelerini gösterin.
3. Düzeltilen belgeyi yükleyin ve doğrulayın. Yönetici olarak başvuruyu tamamlayın. Google Form bağlantısı kullanılıyorsa aktarım durumunu başvuru raporunda gösterin.
4. **Tamamlandı** sekmesinde birden fazla başvuru seçin. Önizlemeyi açın ve **Ek-17 Excel dosyasını indir** düğmesine basın. Excel'de kayıtların seçime uyduğunu ve yazdırma önizlemesinde formun tek A4'e sığdığını gösterin.

## Tekrarlanabilir kontroller

```sh
dotnet build StajEvrakSistemi.sln
dotnet run --project tests/Ocr
dotnet run --project tests/GoogleForms/GoogleForms.Checks.csproj
dotnet run --project tests/Ek17
node --test tests/GoogleForms/AppsScript.test.cjs
```
