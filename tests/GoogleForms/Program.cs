using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using StajEvrakSistemi.Core;
using StajEvrakSistemi.Data;
using StajEvrakSistemi.Models;
using StajEvrakSistemi.Services;
using StajEvrakSistemi.Services.GoogleForms;
using StajEvrakSistemi.Web;

using var scratch = new ScratchDirectory();
var time = new TestClock(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero));
DateTime UtcNow() => time.GetUtcNow().UtcDateTime;
var database = new DatabaseManager(Path.Combine(scratch.Path, "test.db"));
database.InitializeDatabase();

const string formUrl = "https://docs.google.com/forms/d/e/DemoForm/viewform";
const string endpoint = "https://script.google.com/macros/s/demo/exec";
const string email = "deniz.ornek@example.com";
const string address = "Kampüs Yurdu Blok B / Kocaeli";
const string department = "Yazılım Mühendisliği";
const string company = "Örnek Şirket";
const string phone = "+90 500 000 00 01";
var start = new DateTime(2027, 2, 5);
var end = new DateTime(2027, 2, 25);
GoogleFormOptions Options(GoogleFormSourceField firstField, string questionId = "101", string formKey = "demo") => new()
{
    FormKey = formKey,
    ResponseUrls = [formUrl],
    Fields =
    [
        new() { Source = firstField, QuestionId = questionId, Required = true },
        new() { Source = GoogleFormSourceField.StartDate, QuestionId = "102", Required = true },
        new() { Source = GoogleFormSourceField.NetWorkDays, QuestionId = "103", Required = true }
    ],
    AppsScriptUrl = endpoint,
    SharedSecret = new string('x', 32)
};

var options = Options(GoogleFormSourceField.StudentNumber);
var store = new GoogleFormTransferStore(database);
var reader = new Ek16DocumentReader(NullLogger<Ek16DocumentReader>.Instance);
var matcher = new Ek16MatcherService(database, UtcNow);
GoogleFormCompletion Completion(GoogleFormOptions settings) =>
    new(database, new GoogleFormMapper(settings), store, matcher, reader);
var completion = Completion(options);
var workflow = new StatusWorkflowEngine(database, UtcNow, completion);
var internships = new InternshipService(database, workflow, UtcNow);
var documents = new DocumentService(database, workflow, Path.Combine(scratch.Path, "uploads"), UtcNow);
var admin = new Admin("10000000146", "Demo Yönetici", "forms-demo@kocaeli.edu.tr");
var student = new Student("12345678950", "DEMO001", "Deniz Örnek", email, phone);
var auth = new AuthService(database, UtcNow);
auth.Register(admin, "demo");
auth.Register(student, "demo");
string dataset = Path.Combine(scratch.Path, "students.csv");
File.WriteAllText(dataset,
    "StudentNumber,IdentityNumber,FullName,Nationality,Department,AcademicYear,BirthDate,Address,PreviousInternshipDays,Email,Phone,HealthAidStatus\n"
    + $"DEMO001,12345678950,Deniz Örnek,T.C.,{department},2026-2027,2003-04-15,{address},0,{email},{phone},\n");
new DatasetImportService(database).ImportDatasetToDatabase(dataset, admin);

string docx = Path.Combine(scratch.Path, "ek16.docx");
WriteDocument(docx, [
    "Öğrenci No: DEMO001", "Kimlik No: 12345678950", "Ad Soyad: Deniz Örnek", $"Bölüm: {department}",
    "Öğretim Yılı: 2026-2027", "Yarıyıl: Bahar", "Başlangıç Tarihi: 05.02.2027", "Bitiş Tarihi: 25.02.2027",
    $"İşyeri Adı: {company}", "Mühendis Sayısı: 5", $"İkametgâh Adresi: {address}", $"Telefon: {phone}", $"E-posta: {email}"
]);

Check(!GoogleFormUrlValidator.IsValid("https://example.com/form"), "invalid URL is rejected");
Check(new GoogleFormMapper(options).IsRegisteredResponseUrl(formUrl + "?usp=sharing"), "response URL alias");
Check(!new GoogleFormMapper(options).IsRegisteredResponseUrl(formUrl.Replace("DemoForm", "Other")), "unregistered form");

var (firstApp, firstDoc, firstFields) = BeginReview();
var validReview = new DocumentApprovalFields(false, false, true, true, true);
Check(documents.GetLatestEk16Documents(admin)[firstApp].GetReadingStatus() == Ek16ReadingStatus.Pending,
    "a new document starts with pending review");
matcher.ReviewScannedDocument(admin, firstApp, firstDoc,
    firstFields with { Address = "Sahil Apartmanı / İstanbul" }, validReview);
Throws(() => workflow.ApproveAndComplete(firstApp, admin), "different free-form addresses must block approval");
matcher.ReviewScannedDocument(admin, firstApp, firstDoc, firstFields, validReview with { EmployerStampPresent = false });
Throws(() => workflow.ApproveAndComplete(firstApp, admin), "missing stamp must block approval");
Check(documents.GetLatestEk16Documents(admin)[firstApp].GetReadingStatus() == Ek16ReadingStatus.NeedsCorrection,
    "a missing stamp is shown as a failed review even when the read fields match");
Check(store.GetSummary(firstApp, firstDoc) is null, "no queue entry for rejected review");
matcher.ReviewScannedDocument(admin, firstApp, firstDoc, firstFields, validReview);
Check(documents.GetLatestEk16Documents(admin)[firstApp].GetReadingStatus() == Ek16ReadingStatus.Passed,
    "a saved successful review is shown as passed");

var missingFax = Completion(Options(GoogleFormSourceField.Fax));
var brokenMappingWorkflow = new StatusWorkflowEngine(database, UtcNow, missingFax);
Throws(() => brokenMappingWorkflow.ApproveAndComplete(firstApp, admin), "missing required mapped field");
Check(internships.GetApplication(admin, firstApp).Status == ApplicationStatus.UnderReview
    && store.GetSummary(firstApp, firstDoc) is null && !documents.GetDocuments(admin, firstApp).Single().IsApproved,
    "approval, completion, and queue roll back together");

workflow.ApproveAndComplete(firstApp, admin);
Check(internships.GetApplication(admin, firstApp).Status == ApplicationStatus.Completed, "application completes");
var initial = store.GetSummary(firstApp, firstDoc)!;
var reopenedStore = new GoogleFormTransferStore(new DatabaseManager(Path.Combine(scratch.Path, "test.db")));
var transfer = reopenedStore.Get(initial.Id)!;
Check(transfer.Status == GoogleFormTransferStatus.Pending && transfer.Payload.Answers.Count == 3, "queue survives a new database connection");
Check(transfer.Payload.Answers[0].Value == "DEMO001" && transfer.Payload.Answers[1].Value == "2027-02-05",
    "stored payload uses verified Ek-16 fields");
Check(store.Enqueue(firstApp, firstDoc, transfer.Payload, time.GetUtcNow()) == initial.Id, "same document queues once");

var recorded = new Dictionary<string, string>();
string? lastResponse = null;
bool loseFirstResponse = true;
var google = new TestHttpClientFactory(async (request, token) =>
{
    if (request.Method == HttpMethod.Get)
    {
        Check(request.RequestUri?.Host == "script.googleusercontent.com" && request.Content is null, "redirect is a Google GET");
        return Json($"{{\"ok\":true,\"responseId\":\"{lastResponse}\"}}");
    }

    Check(request.RequestUri?.AbsoluteUri == endpoint, "POST uses the configured script URL");
    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
    string key = body.RootElement.GetProperty("operationKey").GetString()!;
    if (!recorded.TryGetValue(key, out lastResponse))
        recorded[key] = lastResponse = $"response-{recorded.Count + 1}";
    if (loseFirstResponse)
    {
        loseFirstResponse = false;
        throw new HttpRequestException("connection lost after remote insert");
    }

    return new HttpResponseMessage(HttpStatusCode.Found)
    {
        Headers = { Location = new Uri("https://script.googleusercontent.com/macros/echo?user_content_key=demo") }
    };
});
var worker = new GoogleFormTransferWorker(reopenedStore, new GoogleFormClient(google, options), time,
    NullLogger<GoogleFormTransferWorker>.Instance);
Check(await worker.ProcessNextAsync(default), "first send starts");
Check(reopenedStore.Get(initial.Id) is { Status: GoogleFormTransferStatus.Pending, AttemptCount: 1 },
    "connection failure schedules retry");
Check(!await worker.ProcessNextAsync(default), "retry respects schedule");
time.Advance(TimeSpan.FromSeconds(15));
Check(await worker.ProcessNextAsync(default), "worker sends after retry delay");
Check(reopenedStore.Get(initial.Id) is { Status: GoogleFormTransferStatus.Succeeded, AttemptCount: 2,
    GoogleResponseId: "response-1" } && recorded.Count == 1, "retry after a lost response keeps one remote answer");
Check(!await worker.ProcessNextAsync(default) && !completion.QueueFromReport(admin, firstApp, initial.Id, time.GetUtcNow())
    && !completion.QueueFromReport(admin, firstApp, null, time.GetUtcNow()),
    "successful entries cannot be retried");

var (secondApp, secondDoc, secondFields) = BeginReview();
matcher.ReviewScannedDocument(admin, secondApp, secondDoc, secondFields, validReview);
workflow.ChangeStatus(secondApp, ApplicationStatus.Approved, admin, "");
Check(store.GetSummary(secondApp, secondDoc) is null, "Approved alone does not enqueue");
using (var legacyConnection = database.GetConnection())
using (var legacyCommand = legacyConnection.CreateCommand())
{
    legacyCommand.CommandText = "UPDATE Documents SET VerifiedFieldsJson = NULL WHERE Id = $id;";
    legacyCommand.Parameters.AddWithValue("$id", secondDoc);
    legacyCommand.ExecuteNonQuery();
}
workflow.ChangeStatus(secondApp, ApplicationStatus.Completed, admin, "");
var second = store.GetSummary(secondApp, secondDoc)!;
Check(internships.GetApplication(admin, secondApp).Status == ApplicationStatus.Completed
    && store.Get(second.Id)?.Payload.Answers[0].Value == "DEMO001", "legacy approval is revalidated and queued");
var secondKey = store.Get(second.Id)!.OperationKey;
var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var finish = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
var blockingHttp = new TestHttpClientFactory((_, token) =>
{
    started.SetResult();
    return finish.Task.WaitAsync(token);
});
var blockedWorker = new GoogleFormTransferWorker(store, new GoogleFormClient(blockingHttp, options), time,
    NullLogger<GoogleFormTransferWorker>.Instance);
var processing = blockedWorker.ProcessNextAsync(default);
await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
Check(!await worker.ProcessNextAsync(default), "a second worker cannot claim an active transfer");
Throws(() => documents.DeleteDocument(admin, secondDoc, secondApp), "active transfer blocks reopening");
finish.SetResult(Json("{\"ok\":false,\"code\":\"invalid_answers\"}"));
await processing;
Check(store.GetSummary(secondApp, secondDoc)?.Status == GoogleFormTransferStatus.Failed, "invalid mapping needs intervention");
var corrected = Completion(Options(GoogleFormSourceField.StudentNumber, questionId: "201"));
var differentForm = Completion(Options(GoogleFormSourceField.StudentNumber, formKey: "different"));
Check(!corrected.QueueFromReport(admin, firstApp, second.Id, time.GetUtcNow()), "retry cannot affect another application");
Check(!differentForm.QueueFromReport(admin, secondApp, second.Id, time.GetUtcNow()), "retry cannot change the target form");
Check(corrected.QueueFromReport(admin, secondApp, second.Id, time.GetUtcNow()), "admin can retry with corrected mapping");
var remapped = store.Get(second.Id)!;
Check(remapped is { Status: GoogleFormTransferStatus.Pending, LastError: null }
    && remapped.OperationKey == secondKey && remapped.Payload.Answers[0] == new GoogleFormAnswer("201", "DEMO001"),
    "manual retry recomputes the payload while retaining the operation key");
documents.DeleteDocument(admin, secondDoc, secondApp);
Check(store.Get(second.Id) is { Status: GoogleFormTransferStatus.Failed } &&
    !await worker.ProcessNextAsync(default), "reopening cancels queued work for replaced document");

var (thirdApp, thirdDoc, thirdFields) = BeginReview();
matcher.ReviewScannedDocument(admin, thirdApp, thirdDoc, thirdFields, validReview);
workflow.ApproveAndComplete(thirdApp, admin);
var third = store.GetSummary(thirdApp, thirdDoc)!;
using var cancelled = new CancellationTokenSource();
var stoppedHttp = new TestHttpClientFactory((_, token) =>
{
    cancelled.Cancel();
    return Task.FromCanceled<HttpResponseMessage>(token);
});
var stoppingWorker = new GoogleFormTransferWorker(store, new GoogleFormClient(stoppedHttp, options), time,
    NullLogger<GoogleFormTransferWorker>.Instance);
try
{
    await stoppingWorker.ProcessNextAsync(cancelled.Token);
    throw new Exception("cancelled send completed");
}
catch (OperationCanceledException)
{
}
Check(!await worker.ProcessNextAsync(default), "unfinished request remains claimed until its lease expires");
time.Advance(TimeSpan.FromMinutes(2));
Check(await worker.ProcessNextAsync(default)
    && store.Get(third.Id) is { Status: GoogleFormTransferStatus.Succeeded, AttemptCount: 2 },
    "a new worker recovers an interrupted send");

var unexpectedRedirect = new TestHttpClientFactory((request, _) =>
{
    Check(request.Method == HttpMethod.Post, "untrusted redirect is not followed");
    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)
    {
        Headers = { Location = new Uri("https://example.com/macros/echo") }
    });
});
Check(await new GoogleFormClient(unexpectedRedirect, options).SendAsync(transfer, default) is
    { ResponseId: null, Retryable: false }, "untrusted redirect is an error");

var incompleteClient = new GoogleFormClient(google, new GoogleFormOptions { FormKey = "demo", AppsScriptUrl = endpoint });
Check(!incompleteClient.IsConfigured && incompleteClient.ConfigurationError?.Contains("gizli anahtar") == true,
    "partially configured transport exposes an error without stopping the application");

var (laterApp, laterDoc, laterFields) = BeginReview();
matcher.ReviewScannedDocument(admin, laterApp, laterDoc, laterFields, validReview);
var unconfiguredCompletion = Completion(new GoogleFormOptions());
new StatusWorkflowEngine(database, UtcNow, unconfiguredCompletion).ApproveAndComplete(laterApp, admin);
Check(store.GetSummary(laterApp, laterDoc) is null && unconfiguredCompletion.GetMappingError(formUrl) is not null,
    "completion without the optional mapping produces no job and reports why");
Check(completion.QueueFromReport(admin, laterApp, null, time.GetUtcNow())
    && !completion.QueueFromReport(admin, laterApp, null, time.GetUtcNow()),
    "after setup the administrator can enqueue a completed document only once");

var (correctionApp, oldDoc, correctionFields) = BeginReview();
matcher.ReviewScannedDocument(admin, correctionApp, oldDoc, correctionFields with { CompanyName = "Yanlış şirket" }, validReview);
workflow.ChangeStatus(correctionApp, ApplicationStatus.FaultyOrMissing, admin, "İşyeri adını düzeltin.");
var replacement = documents.UploadDocument(student, correctionApp, docx);
var latest = documents.GetLatestEk16Documents(admin)[correctionApp];
Check(latest.Id == replacement.Id && latest.GetReadingStatus() == Ek16ReadingStatus.Pending,
    "OCR result follows the latest upload when a student submits a correction");

Console.WriteLine("Google Forms mapping, setup diagnostics, verified and legacy completion, rollback, retry, dedup and recovery checks passed.");
Console.WriteLine("Ek-16 review status and replacement checks passed.");

(int ApplicationId, int DocumentId, ScannedDocumentFields Fields) BeginReview()
{
    int id = internships.CreateApplication(student, new InternshipApplication
    {
        AcademicYear = "2026-2027", Semester = "Bahar", StartDate = start, EndDate = end, CompanyName = company,
        Department = department, Address = address, Phone = phone, Email = email, EngineerCount = 5,
        WorkDays = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday],
        GoogleFormUrl = formUrl
    });
    var document = documents.UploadDocument(student, id, docx);
    workflow.ChangeStatus(id, ApplicationStatus.UnderReview, admin, "");
    var (fields, error) = reader.Read(document);
    Check(error is null && fields.StudentNumber == "DEMO001", $"Word fixture is readable: {error}");
    return (id, document.Id, fields);
}

static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK)
{
    Content = new StringContent(value, Encoding.UTF8, "application/json")
};

static void WriteDocument(string path, string[] lines)
{
    using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
    Write("[Content_Types].xml", "<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types' />");
    XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    Write("word/document.xml", new XElement(w + "document", new XElement(w + "body",
        lines.Select(line => new XElement(w + "p", new XElement(w + "r", new XElement(w + "t", line)))))).ToString());

    void Write(string name, string content)
    {
        using var output = new StreamWriter(zip.CreateEntry(name).Open());
        output.Write(content);
    }
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static void Throws(Action operation, string message)
{
    try { operation(); }
    catch (InvalidOperationException) { return; }
    throw new Exception(message);
}

sealed class TestClock(DateTimeOffset initial) : TimeProvider
{
    private DateTimeOffset _now = initial;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan interval) => _now += interval;
}

sealed class TestHttpClientFactory(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(new Handler(send));

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}

sealed class ScratchDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("staj-form-checks-").FullName;
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(Path, recursive: true);
    }
}
