using Microsoft.Extensions.Logging.Abstractions;
using StajEvrakSistemi.Models;
using StajEvrakSistemi.Services;
using StajEvrakSistemi.Services.Ocr;

// Ek-16 OCR kontrolleri. Örnek belgeler kurgu verilerle üretilmiş el yazısı fontlu formlardır.
// Çalıştırma (depo kökünden): dotnet run --project tests/Ocr

string root = FindRepositoryRoot();
string samples = Path.Combine(root, "tests", "Ocr", "Ornekler");
using var engine = new TesseractOcrEngine(Path.Combine(root, "StajEvrakSistemi", "tessdata"));
if (!engine.IsInstalled)
    return Fail("tessdata klasöründe tur/eng dil verisi bulunamadı.");

var reader = new Ek16OcrReader(engine, NullLogger<Ek16OcrReader>.Instance);
var documentReader = new Ek16DocumentReader(NullLogger<Ek16DocumentReader>.Instance, reader);
int failures = 0;

void Check(bool condition, string message)
{
    Console.WriteLine((condition ? "  OK    " : "  HATA  ") + message);
    if (!condition)
        failures++;
}

Ek16FieldReading Field(Ek16OcrResult result, string name) => result.Fields.Single(field => field.Field == name);
Ek16MarkRegion? Mark(Ek16OcrResult result, Ek16MarkOwner owner) => result.Marks.FirstOrDefault(mark => mark.Owner == owner);

Console.WriteLine("Biçim kontrolleri");
Check(Ek16FieldFormat.Check("id", "10000000146") == FormatCheck.Verified, "kontrol hanesi tutan kimlik numarası doğrulanır");
Check(Ek16FieldFormat.Check("id", "1000000014") == FormatCheck.Invalid, "10 haneli kimlik numarası geçersiz");
Check(Ek16FieldFormat.Check("phone", "+90 532 123 45 67") == FormatCheck.Valid, "+90 telefon geçerli");
Check(Ek16FieldFormat.Check("phone", "+40 522.123 45 61") == FormatCheck.Invalid, "bozuk okunan telefon geçersiz");
Check(Ek16FieldFormat.Check("email", "ayse yilmaz Dornek.com") == FormatCheck.Invalid, "@ olmayan e-posta geçersiz");
Check(Ek16FieldFormat.Check("term", "Bahar") == FormatCheck.Valid, "yarıyıl Bahar geçerli");
Check(Ek16FieldFormat.Check("term", "Pahar") == FormatCheck.Invalid, "tek harfi bozuk yarıyıl OCR hatası sayılır");
Check(Ek16FieldFormat.Check("term", "Yaz Okulu") == FormatCheck.NotApplicable, "yarıyıl kapalı listeyle sınırlanmaz");
Check(Ek16FieldFormat.Normalize("start", "06, 07.2026") == "06.07.2026", "tarihte virgül ve boşluk düzeltilir");

// Görüntü örnekleri iki yerel motorla da okunur: PaddleOCR (varsayılan) ve Tesseract.
using (var paddle = new PaddleOcrEngine())
    await ImageChecks(paddle);
await ImageChecks(engine);

async Task ImageChecks(OcrEngine ocrEngine)
{
    Console.WriteLine($"\n=== {ocrEngine.Name}");
    var reader = new Ek16OcrReader(ocrEngine, NullLogger<Ek16OcrReader>.Instance);
    var imageDocuments = new Ek16DocumentReader(NullLogger<Ek16DocumentReader>.Instance, reader);
    Console.WriteLine("El yazılı JPEG (1,8° eğik)");
    var handwritten = await reader.ReadUncachedAsync(1, Path.Combine(samples, "ek16_el_yazili.jpg"), "jpg");
    Check(Math.Abs(handwritten.SkewAngles[0] - 1.8) < 0.3, $"eğim bulundu ({handwritten.SkewAngles[0]}°)");
    Check(handwritten.Fields.Count(field => field.Status == OcrFieldStatus.Read) >= 12, "en az 12 alan okundu");
    Check(Field(handwritten, "StudentNumber").Value == "210201045", "öğrenci numarası okundu");
    Check(Field(handwritten, "IdentityNumber").Value == "10000000146", "kimlik numarası okundu");
    Check(handwritten.ScannedFields.AcademicYear == "2025-2026", "öğretim yılı okundu");
    Check(handwritten.ScannedFields.EngineerCount == 7, "mühendis sayısı okundu");
    Check(Field(handwritten, "Phone") is var phone && (phone.NeedsAttention || phone.Value == "+90 532 123 45 67"),
        "telefon doğru okundu ya da kontrol için işaretlendi");
    Check(Field(handwritten, "Fax").Status == OcrFieldStatus.Empty, "boş faks alanı boş sayıldı");
    Check(Mark(handwritten, Ek16MarkOwner.Student)?.IsFilled == false, "öğrenci onay alanı boş");
    Check(Mark(handwritten, Ek16MarkOwner.Advisor)?.IsFilled == false, "danışman onay alanı boş");
    Check(Mark(handwritten, Ek16MarkOwner.Employer) is { IsFilled: true, StampLikely: true }, "işveren kaşesi ve imzası bulundu");
    var suggestion = handwritten.SuggestApprovalFields();
    Check(suggestion is { StudentApprovalPresent: false, AdvisorApprovalPresent: false, EmployerStampPresent: true, EmployerSignaturePresent: true },
        "onay önerisi kurallara uygun");

    Console.WriteLine("Kaşesiz belge");
    var unstamped = await reader.ReadUncachedAsync(2, Path.Combine(samples, "ek16_kasesiz.jpg"), "jpg");
    Check(Mark(unstamped, Ek16MarkOwner.Employer)?.IsFilled == false, "işveren bölgesi boş");
    Check(unstamped.SuggestApprovalFields().EmployerStampPresent == false, "kaşe yok önerisi");

    Console.WriteLine("Boş form");
    var blank = await reader.ReadUncachedAsync(3, Path.Combine(samples, "ek16_bos.png"), "png");
    Check(blank.Fields.All(field => field.Status != OcrFieldStatus.Read), "hiçbir alan okunmuş sayılmadı");
    Check(blank.EmptyFields.Count >= 15, $"boş alanlar işaretlendi ({blank.EmptyFields.Count})");
    var (_, blankError) = imageDocuments.Read(new Ek16Document(3, Path.Combine(samples, "ek16_bos.png")));
    Check(blankError?.Contains("boş alanlar", StringComparison.Ordinal) == true,
        "boş formun inceleme raporu boş alanları ayrı bildirir");

    Console.WriteLine("Çok düşük çözünürlük");
    var lowQuality = await reader.ReadUncachedAsync(4, Path.Combine(samples, "ek16_dusuk_kalite.jpg"), "jpg");
    Check(lowQuality.QualityWarning is not null, "çözünürlük uyarısı verildi");

    Console.WriteLine("Taranmış PDF");
    var (scanned, scannedError) = imageDocuments.Read(new Ek16Document(1, Path.Combine(samples, "ek16_taranmis.pdf")));
    Check(scanned.StudentNumber == "210201045" && scannedError is not null, "taranmış PDF OCR'a gitti, okunamayan alanlar bildirildi");
}

Console.WriteLine("Belge okuyucu yolu");
var (word, wordError) = documentReader.Read(new Ek16Document(1, Path.Combine(samples, "ek16_word.docx")));
Check(wordError is null && word.Phone == "+90 532 123 45 67" && word.AcademicYear == "2025-2026", "Word belgesi doğrudan okundu");

// Fakülte sayfasındaki resmi Ek-16 (mf.kocaeli.edu.tr, staj aşamaları) doldurulmuş hâli:
// aynı etiketler öğrenci, firma, yetkili ve onay bölümlerinde tekrar eder.
Console.WriteLine("Resmi Ek-16 şablonu");
var (official, officialError) = documentReader.Read(new Ek16Document(1, Path.Combine(samples, "ek16_resmi_sablon.docx")));
Check(officialError is null && official.IdentityNumber == "10000000146" && official.FullName == "Ayşe Yılmaz",
    "kimlik no/uyruk ve ad soyad öğrenci bölümünden okundu (yetkili ve onay adları karışmadı)");
Check(official.CompanyName == "Örnek Yazılım A.Ş." && official.EngineerCount == 6 && official.Fax is null,
    "firma bölümündeki Adı işyeri adı sayıldı, boş faks boş kaldı");
Check(official.Email == "ayse.yilmaz@example.com" && official.Phone == "+90 532 111 22 33",
    "tek kutudaki e-posta / telefon ayrıldı, 0532 biçimi +90'a çevrildi (firma telefonu alınmadı)");
Check(official.DeclaredWorkDays == 20 && official.PreviousInternshipDays == 0
    && official.StartDate == new DateTime(2026, 7, 6) && official.EndDate == new DateTime(2026, 8, 3),
    "staj gün sayısı, önceki staj günü ve tarihler okundu");
Check(official.HealthAidStatus == "1" && official.Abroad == false && official.WorkDays?.Count == 5,
    "sağlık statüsü kutucuğu, yurtdışı (H) ve hafta sonu (H) okundu");

Console.WriteLine(failures == 0 ? "\nEk-16 OCR kontrollerinin hepsi geçti." : $"\n{failures} kontrol başarısız.");
return failures == 0 ? 0 : 1;

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}

static string FindRepositoryRoot()
{
    for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        if (File.Exists(Path.Combine(directory.FullName, "StajEvrakSistemi.sln")))
            return directory.FullName;
    throw new DirectoryNotFoundException("Depo kökü bulunamadı.");
}
