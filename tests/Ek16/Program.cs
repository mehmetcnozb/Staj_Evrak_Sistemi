using System.IO.Compression;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using StajEvrakSistemi.Core;
using StajEvrakSistemi.Data;
using StajEvrakSistemi.Models;
using StajEvrakSistemi.Services;
using StajEvrakSistemi.Services.GoogleForms;
using StajEvrakSistemi.Web;

// Depo kökünde: dotnet run --project tests/Ek16
using var temp = new TestDirectory();
string Sample(string name) => Path.Combine(AppContext.BaseDirectory, "Ornekler", name);
DateTime Now() => new(2026, 5, 20, 9, 0, 0, DateTimeKind.Utc);
var database = new DatabaseManager(Path.Combine(temp.Path, "test.db"));
database.InitializeDatabase();
var auth = new AuthService(database, Now);
const string phone = "+90 532 123 45 67", email = "ayse.yilmaz@ornek.com";
const string address = "Yahya Kaptan Mah. Ali Cad. No:5 D:3 İzmit/Kocaeli";
const string department = "Bilgisayar Mühendisliği";
var student = new Student("10000000146", "210201045", "Ayşe Yılmaz", email, phone);
var admin = new Admin("12345678950", "Test Yönetici", "ek16@kocaeli.edu.tr");
auth.Register(student, "demo");
auth.Register(admin, "demo");
string dataset = Path.Combine(temp.Path, "students.csv");
File.WriteAllText(dataset,
    "StudentNumber,IdentityNumber,FullName,Nationality,Department,AcademicYear,BirthDate,Address,PreviousInternshipDays,Email,Phone,HealthAidStatus\n"
    + $"210201045,10000000146,Ayşe Yılmaz,T.C.,{department},2025-2026,2003-03-14,{address},0,{email},{phone},\n");
new DatasetImportService(database).ImportDatasetToDatabase(dataset, admin);

const string url = "https://docs.google.com/forms/d/e/DemoForm/viewform";
var mapper = new GoogleFormMapper(new GoogleFormOptions
{
    FormKey = "test", ResponseUrls = [url],
    Fields = [
        new() { Source = GoogleFormSourceField.EndDate, QuestionId = "101", Required = true },
        new() { Source = GoogleFormSourceField.NetWorkDays, QuestionId = "102", Required = true }
    ]
});
var transfers = new GoogleFormTransferStore(database);
var matcher = new Ek16MatcherService(database, Now);
var reader = new Ek16DocumentReader(NullLogger<Ek16DocumentReader>.Instance);
var completion = new GoogleFormCompletion(database, mapper, transfers, matcher, reader);
var workflow = new StatusWorkflowEngine(database, Now, completion);
var internships = new InternshipService(database, workflow, Now);
var documents = new DocumentService(database, workflow, Path.Combine(temp.Path, "uploads"), Now);
int appId = internships.CreateApplication(student, new InternshipApplication
{
    AcademicYear = "2025-2026", Semester = "Bahar", Department = department,
    StartDate = new(2026, 7, 6), EndDate = new(2026, 8, 3),
    WorkDays = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday],
    CompanyName = "Örnek Yazılım A.Ş.", EngineerCount = 7, Address = address, Phone = phone, Email = email,
    GoogleFormUrl = url
});
var review = new DocumentApprovalFields(false, false, true, true, true);

// Örnekte 31 Temmuz yazıyor. 15 Temmuz tatili çıkarıldığında 20. iş günü 3 Ağustos.
string original = Sample("ek16_word.docx");
string corrected = WordCopy(original, "duzeltilmis.docx", "31.07.2026", "03.08.2026");
var (fields, error) = reader.Read(new Ek16Document(appId, corrected));
Check(error is null && fields.EndDate == new DateTime(2026, 8, 3), "Düzeltilmiş Word belgesi okunamadı.");

// Görüntü tanıma tests/Ocr'da sınanır. Burada her kusuru tek başına içeren OCR sonuçları kullanılır.
var signature = new Ek16MarkRegion(Ek16MarkOwner.Employer, Ek16MarkKind.Signature, "İmza", 0, default, .02, 0, true);
var stamp = signature with { Kind = Ek16MarkKind.Stamp, Label = "Kaşe", IsFilled = false, InkRatio = 0 };
var unstamped = UploadScan("ek16_kasesiz.jpg", fields, [], [signature, stamp]);
VerifyRejection(unstamped, "İşveren kaşesi eksik.");

var wrongDate = await UploadWord(original);
Check(wrongDate.Fields.EndDate == new DateTime(2026, 7, 31), "Örneğin bitiş tarihi okunamadı.");
VerifyRejection(wrongDate, "Staj bitisi form ve belgede uyusmuyor.");

var phoneIssue = new Ek16FieldReading(nameof(ScannedDocumentFields.Phone), "Telefon", null, 0,
    OcrFieldStatus.Unreadable, 0, null);
var unreadable = UploadScan("ek16_el_yazili.jpg", fields with { Phone = null }, [phoneIssue], []);
VerifyRejection(unreadable, "Telefon alanı okunamadı.");
Check(Latest().RejectionReason?.Contains("Telefon alanı boş") == false, "Okunamayan telefon boş gösterilmemeli.");

// Formda 7 mühendis ve olumlu yönetici incelemesi olsa da sayı belgenin kendisinde bulunmalı.
string missingCount = WordCopy(corrected, "muhendis-eksik.docx", "Mühendis Sayısı: 7", "Mühendis Sayısı: ");
var incomplete = await UploadWord(missingCount);
Check(incomplete.Fields.EngineerCount is null, "Örnekte mühendis sayısı boş olmalı.");
VerifyRejection(incomplete, "Mühendis sayısı Ek-16 belgesinde eksik.");

var blank = new Ek16FieldReading(nameof(ScannedDocumentFields.EngineerCount), "Mühendis sayısı", null, 0,
    OcrFieldStatus.Empty, 0, null);
var blankScan = UploadScan("ek16_el_yazili.jpg", fields with { EngineerCount = null }, [blank], []);
VerifyRejection(blankScan, "Mühendis sayısı alanı boş.");
Check(Latest().RejectionReason?.Split('\n').Count(line => line.StartsWith("Mühendis sayısı")) == 1,
    "Boş alan hatası raporda tekrarlanmamalı.");

var fixedDocument = await UploadWord(corrected);
Check(fixedDocument.Fields.Phone == phone && fixedDocument.Fields.EndDate == new DateTime(2026, 8, 3),
    "Düzeltme kendi belge kimliğiyle yeniden okunmalı.");
workflow.ChangeStatus(appId, ApplicationStatus.UnderReview, admin, "");
MustFail(() => matcher.ReviewScannedDocument(admin, appId, unreadable.DocumentId, fields, review),
    "Önceki belge için inceleme kaydedilememeli.");
matcher.ReviewScannedDocument(admin, appId, fixedDocument.DocumentId, fixedDocument.Fields, review);
var verified = Latest();
Check(verified.GetReadingStatus() == Ek16ReadingStatus.Passed, $"Düzeltilen belge doğrulanamadı. {verified.RejectionReason}");
Check(transfers.GetSummary(appId, fixedDocument.DocumentId) is null, "İnceleme aktarım başlatmamalı.");
workflow.ApproveAndComplete(appId, admin);
Check(internships.GetApplication(admin, appId).Status == ApplicationStatus.Completed && Latest().IsApproved
    && workflow.GetHistory(appId).TakeLast(2).Select(entry => entry.NewStatus)
        .SequenceEqual([ApplicationStatus.Approved, ApplicationStatus.Completed]),
    "Düzeltilen belge onaylanıp başvuru tamamlanmalı.");
// Test gerçek bir Google Form'a gönderim yapmaz. Tamamlandı geçişinin oluşturduğu işi kontrol eder.
var transfer = transfers.GetSummary(appId, fixedDocument.DocumentId);
Check(transfer is { Status: GoogleFormTransferStatus.Pending, AttemptCount: 0 }
    && transfers.Get(transfer.Id)!.Payload.Answers.SequenceEqual([new GoogleFormAnswer("101", "2026-08-03"), new("102", "20")])
    && new[] { unstamped, wrongDate, unreadable, incomplete, blankScan }
        .All(old => transfers.GetSummary(appId, old.DocumentId) is null),
    "Tamamlandı geçişinde doğrulanan tarih ve net staj günü Google Form kuyruğuna alınmalı.");
Console.WriteLine("Düzeltilen Ek-16 yeniden okundu, onaylandı ve Google Form aktarımı kuyruğa alındı.");

// Resmi şablonda yarıyıl kutusu bulunmaması hata değildir; varsa uyuşmazlık yine engellenir.
var details = internships.GetApplication(admin, appId);
Check(!ApplicationDocumentValidator.Compare(details, fields with { Semester = null }).Any(x => x.Field == Ek16Field.Semester),
    "Yarıyıl yazılmayan resmi Ek-16 reddedilmemeli.");
Check(ApplicationDocumentValidator.Compare(details, fields with { Semester = "Güz" }).Any(x => x.Field == Ek16Field.Semester),
    "Fiilen belirtilen farklı yarıyıl otomatik geçmemeli.");
details.Address = "Yahya Kaptan Mah. Ali Blv. No:5 D:3 İzmit/Kocaeli";
Check(!ContactDocumentValidator.Compare(details, fields with { Address = "Ali Bulvarı Yahya Kaptan Mahallesi No:5 Daire:3 İzmit / Kocaeli" })
    .Any(x => x.Field == Ek16Field.Address), "Serbest adres sırası ve kısaltmalar eşdeğer olmalı.");
Check(ContactDocumentValidator.Compare(details, fields with { Address = "Ali Bulvarı Yahya Kaptan Mahallesi No:6 Daire:3 İzmit/Kocaeli" })
    .Any(x => x.Field == Ek16Field.Address), "Farklı bina numarası kabul edilmemeli.");
Check(ContactDocumentValidator.Compare(details, fields with { Address = null }).Any(x => x.Field == Ek16Field.Address),
    "Boş adres kabul edilmemeli.");

// İkinci başvuru: el yazısı OCR hatası, elle doğrulama, veritabanı kaydı ve onay.
details.Address = address;
appId = internships.CreateApplication(student, details);
var box = new OcrBox(10, 10, 100, 30);
var deptOcr = new Ek16FieldReading(nameof(ScannedDocumentFields.Department), "Bölüm", "Bilgisayar Muhendisli", .81, OcrFieldStatus.Read, 0, box);
var yearOcr = new Ek16FieldReading(nameof(ScannedDocumentFields.AcademicYear), "Öğretim yılı", "2015-226", .31, OcrFieldStatus.LowConfidence, 0, box);
var birthOcr = new Ek16FieldReading(nameof(ScannedDocumentFields.BirthDate), "Doğum tarihi", "14.03.203", .4, OcrFieldStatus.LowConfidence, 0, box);
var emptyPhone = new Ek16FieldReading(nameof(ScannedDocumentFields.Phone), "Telefon", null, 0, OcrFieldStatus.Empty, 0, box);
var fake = UploadScan("ek16_el_yazili.jpg", fields with { Department = deptOcr.Value, AcademicYear = null, BirthDate = null, Semester = null, Phone = null },
    [deptOcr, yearOcr, birthOcr, emptyPhone], []);
workflow.ChangeStatus(appId, ApplicationStatus.UnderReview, admin, "");
var fixes = new Dictionary<string, string?> { [deptOcr.Field] = department, [yearOcr.Field] = "2025-2026", [birthOcr.Field] = "14.03.2003" };
var invalid = new Dictionary<string, string?>(fixes) { [emptyPhone.Field] = phone };
MustFail(() => matcher.ReviewScannedDocument(admin, appId, fake.DocumentId, fake.Fields, review, corrections: invalid),
    "Gerçekten boş telefon elle doldurulmamalı.");
matcher.ReviewScannedDocument(admin, appId, fake.DocumentId, fake.Fields, review, corrections: fixes);
MustFail(() => workflow.ApproveAndComplete(appId, admin), "Boş telefon düzeltilmeden onaylanmamalı.");
workflow.ChangeStatus(appId, ApplicationStatus.FaultyOrMissing, admin, "Telefon eksik");

var recoverable = UploadScan("ek16_el_yazili.jpg", fields with { Department = deptOcr.Value, AcademicYear = null, BirthDate = null, Semester = null },
    [deptOcr, yearOcr, birthOcr], []);
workflow.ChangeStatus(appId, ApplicationStatus.UnderReview, admin, "");
matcher.ReviewScannedDocument(admin, appId, recoverable.DocumentId, recoverable.Fields, review);
MustFail(() => workflow.ApproveAndComplete(appId, admin), "Yeni belge eski düzeltmeleri devralmamalı.");
var wrongFix = new Dictionary<string, string?>(fixes) { [deptOcr.Field] = "Makine Mühendisliği" };
matcher.ReviewScannedDocument(admin, appId, recoverable.DocumentId, recoverable.Fields, review, corrections: wrongFix);
MustFail(() => workflow.ApproveAndComplete(appId, admin), "Elle yazılan gerçek uyuşmazlık onaylanmamalı.");
matcher.ReviewScannedDocument(admin, appId, recoverable.DocumentId, recoverable.Fields, review, corrections: fixes);
Check(Latest().RejectionReason is null, $"OCR düzeltmeleri tekrar doğrulanamadı: {Latest().RejectionReason}");
using (var conn = database.GetConnection())
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = "SELECT AnalysisJson, OcrCorrectionsJson FROM Documents WHERE Id = $id;";
    cmd.Parameters.AddWithValue("$id", recoverable.DocumentId);
    using var row = cmd.ExecuteReader();
    Check(row.Read(), "Belgeler kaydı bulunamadı.");
    var raw = JsonSerializer.Deserialize<Ek16DocumentReading>(row.GetString(0))!;
    var audit = JsonSerializer.Deserialize<OcrFieldCorrection[]>(row.GetString(1))!;
    Check(raw.Fields.Department == deptOcr.Value && audit.Length == 3
        && audit.All(item => item.ReviewedBy == admin.Id && item.ReviewedAt == Now()), "Ham OCR ve yönetici kayıtları korunmalı.");
}
matcher.ReviewScannedDocument(admin, appId, recoverable.DocumentId, recoverable.Fields, review);
workflow.ApproveAndComplete(appId, admin);
Check(Latest().IsApproved && internships.GetApplication(admin, appId).Status == ApplicationStatus.Completed,
    "Yönetici tarafından doğrulanan OCR hataları son onayı engellememeli.");
Console.WriteLine("Yarıyıl, adres ve denetimli OCR doğrulama kontrolleri geçti.");


Ek16Document Latest() => documents.GetLatestEk16Documents(admin)[appId];

string WordCopy(string source, string name, string before, string after)
{
    string path = Path.Combine(temp.Path, name);
    File.Copy(source, path);
    using var archive = ZipFile.Open(path, ZipArchiveMode.Update);
    var entry = archive.GetEntry("word/document.xml")!;
    string xml;
    using (var input = new StreamReader(entry.Open()))
        xml = input.ReadToEnd();
    Check(xml.Contains(before), $"Word örneğinde beklenen alan bulunamadı: {before}");
    entry.Delete();
    using var output = new StreamWriter(archive.CreateEntry("word/document.xml").Open());
    output.Write(xml.Replace(before, after));
    return path;
}

Ek16Document Upload(string path)
{
    var previous = documents.GetDocuments(admin, appId).LastOrDefault();
    var doc = documents.UploadDocument(student, appId, path);
    var latest = Latest();
    Check(doc.Id != previous?.Id && latest.Id == doc.Id && latest.GetReadingStatus() == Ek16ReadingStatus.Pending
        && latest.ApprovalReviewedAt is null && internships.GetApplication(student, appId).Status == ApplicationStatus.Uploaded,
        "Yeni belge önceki incelemeyi devralmamalı.");
    return doc;
}

void VerifyRejection(Ek16DocumentReading reading, string expected)
{
    workflow.ChangeStatus(appId, ApplicationStatus.UnderReview, admin, "");
    // Yönetici bütün onay alanlarını uygun işaretlese bile belge hatası geçerli kalmalı.
    matcher.ReviewScannedDocument(admin, appId, reading.DocumentId, reading.Fields, review, reading.Error);
    var document = Latest();
    Check(document.Id == reading.DocumentId && document.GetReadingStatus() == Ek16ReadingStatus.NeedsCorrection
        && document.RejectionReason?.Contains(expected) == true, $"Raporda beklenen hata bulunamadı. {expected}");
    MustFail(() => workflow.ApproveAndComplete(appId, admin), $"Onay engellenmedi. {expected}");
    Check(internships.GetApplication(student, appId).Status == ApplicationStatus.UnderReview
        && !Latest().IsApproved && transfers.GetSummary(appId, document.Id) is null, "Hatalı belge aktarılmamalı.");
    workflow.ChangeStatus(appId, ApplicationStatus.FaultyOrMissing, admin, expected);
    Console.WriteLine($"Ek-16 #{document.Id} raporlandı ve onay engellendi. {expected}");
}

Ek16DocumentReading UploadScan(string file, ScannedDocumentFields values, Ek16FieldReading[] issues, Ek16MarkRegion[] marks)
{
    var doc = Upload(Sample(file));
    var ocr = new Ek16OcrResult(doc.Id, "test", 1, [0], issues, marks, values, Now());
    var reading = new Ek16DocumentReading(ocr, null);
    using var connection = database.GetConnection();
    using var command = connection.CreateCommand();
    command.CommandText = "UPDATE Documents SET AnalysisJson = $json WHERE Id = $id AND AnalysisJson IS NULL;";
    command.Parameters.AddWithValue("$id", doc.Id);
    command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(reading));
    Check(command.ExecuteNonQuery() == 1, "Yeni yüklemede eski analiz bulunmamalı.");
    return reading;
}

async Task<Ek16DocumentReading> UploadWord(string path)
{
    var doc = Upload(path);
    using var worker = new Ek16AnalysisWorker(new Ek16AnalysisStore(database), reader, TimeProvider.System,
        NullLogger<Ek16AnalysisWorker>.Instance);
    await worker.StartAsync(default);
    try
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var connection = database.GetConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT AnalysisJson FROM Documents WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", doc.Id);
        string? json;
        while ((json = command.ExecuteScalar() as string) is null)
            await Task.Delay(25, timeout.Token);
        var reading = JsonSerializer.Deserialize<Ek16DocumentReading>(json)!;
        Check(reading.DocumentId == doc.Id && reading.Error is null, "Arka plan analizi son belgeye ait olmalı.");
        return reading;
    }
    finally
    {
        await worker.StopAsync(default);
    }
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void MustFail(Action action, string message)
{
    try { action(); }
    catch (InvalidOperationException) { return; }
    throw new InvalidOperationException(message);
}

sealed class TestDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("ek16-checks-").FullName;
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(Path, recursive: true);
    }
}
