using System.Globalization;
using System.Text.Json;
using System.Xml;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using StajEvrakSistemi.Core;
using StajEvrakSistemi.Models;
using StajEvrakSistemi.Services;
using StajEvrakSistemi.Web;

namespace StajEvrakSistemi.Controllers;

[Authorize(Roles = RolePermissions.RoleAdmin)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class AdminController(
    InternshipService internships,
    DocumentService documents,
    DatasetImportService datasets,
    Ek17ExportService ek17,
    ILogger<AdminController> logger) : Controller
{
    private const int SearchMaxLength = 120;
    private const string NoEk17Selection = "Ek-17 için en az bir tamamlanan başvuru seçin.";
    private const string InvalidEk17Selection = "Seçimde artık tamamlanmış durumda olmayan veya bulunamayan başvurular var. Listeyi kontrol edip yeniden seçin.";
    private static readonly CompareInfo StudentNameComparison = CultureInfo.InvariantCulture.CompareInfo;

    [HttpGet]
    public IActionResult Index(bool completed = false, ApplicationStatus? status = null, string? q = null,
        Ek16ReadingStatus? ocr = null)
    {
        q = q?.Trim();
        if (!ModelState.IsValid || q?.Length > SearchMaxLength || (status.HasValue && !Enum.IsDefined(status.Value))
            || (ocr.HasValue && !Enum.IsDefined(ocr.Value)))
            return BadRequest();

        return Dashboard(completed, completed ? null : status, string.IsNullOrEmpty(q) ? null : q, ocr);
    }

    [HttpPost]
    public IActionResult PreviewEk17([FromForm] int[]? applicationIds)
    {
        if (!ModelState.IsValid || applicationIds?.Any(id => id <= 0) == true)
            return BadRequest();

        if (applicationIds is not { Length: > 0 })
            return Ek17SelectionError(NoEk17Selection);

        var admin = HttpContext.GetCurrentUser();
        var selectedIds = applicationIds.ToHashSet();
        var selected = internships.GetCompletedApplications(admin)
            .Where(application => selectedIds.Contains(application.Id))
            .OrderByDescending(application => application.Id)
            .ToArray();

        if (selected.Length != selectedIds.Count)
            return Ek17SelectionError(InvalidEk17Selection);

        var students = internships.GetApplicationStudents(admin);
        var rows = selected.Select(application => new Ek17PreviewRow(application,
            students.GetValueOrDefault(application.StudentId))).ToArray();

        return View(rows);
    }

    [HttpPost]
    public IActionResult DownloadEk17([FromForm] int[]? applicationIds)
    {
        if (!ModelState.IsValid || applicationIds?.Any(id => id <= 0) == true)
            return BadRequest();
        if (applicationIds is not { Length: > 0 })
            return Ek17SelectionError(NoEk17Selection);

        try
        {
            var workbook = ek17.CreateWorkbook(HttpContext.GetCurrentUser(), applicationIds.ToHashSet());
            return workbook is null ? Ek17SelectionError(InvalidEk17Selection)
                : File(workbook, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "Ek-17.xlsx");
        }
        catch (Exception error) when (error is InvalidDataException or IOException or FormatException or JsonException or XmlException)
        {
            logger.LogWarning(error, "Ek-17 oluşturulamadı.");
            return Ek17SelectionError("Ek-17 oluşturulamadı. Seçilen başvuruların kayıtlarını kontrol edin.");
        }
    }

    [HttpPost]
    public async Task<IActionResult> ImportDataset(IFormFile? dataset, CancellationToken cancellationToken)
    {
        if (dataset is null || dataset.Length == 0)
            return Dashboard(error: "Yüklemek için bir veri seti dosyası seçin.");

        string extension = Path.GetExtension(dataset.FileName).ToLowerInvariant();
        if (extension is not (".csv" or ".json"))
            return Dashboard(error: "Yalnızca .csv ve .json veri setleri yüklenebilir.");

        DirectoryInfo? temporaryDirectory = null;
        string? temporaryFile = null;
        try
        {
            temporaryDirectory = Directory.CreateTempSubdirectory("staj-dataset-");
            temporaryFile = Path.Combine(temporaryDirectory.FullName, "dataset" + extension);
            await using (var destination = System.IO.File.Create(temporaryFile))
            {
                await dataset.CopyToAsync(destination, cancellationToken);
            }

            var result = datasets.ImportDatasetToDatabase(temporaryFile, HttpContext.GetCurrentUser());
            return Dashboard(result: result);
        }
        catch (InvalidDataException exception)
        {
            return Dashboard(error: exception.UserMessage());
        }
        catch (JsonException)
        {
            return Dashboard(error: "JSON okunamadı. Dosyanın geçerli bir JSON dizisi içerdiğini kontrol edin.");
        }
        catch (IOException exception)
        {
            logger.LogWarning(exception, "Veri seti için dosya işlemi başarısız oldu.");
            return Dashboard(error: "Veri seti dosyası okunamadı. Dosyayı yeniden yükleyin.");
        }
        finally
        {
            try
            {
                if (temporaryFile is not null)
                    System.IO.File.Delete(temporaryFile);
                temporaryDirectory?.Delete();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Veri seti için geçici dosya temizlenemedi.");
            }
        }
    }

    /// <summary>
    /// Ekrandaki listeyi (aynı sekme ve filtrelerle) Excel'in doğrudan açtığı CSV olarak indirir.
    /// Türkçe Excel için noktalı virgül ayırıcı ve UTF-8 BOM kullanılır.
    /// </summary>
    [HttpGet]
    public IActionResult ExportCsv(bool completed = false, ApplicationStatus? status = null, string? q = null,
        Ek16ReadingStatus? ocr = null)
    {
        q = q?.Trim();
        if (!ModelState.IsValid || q?.Length > SearchMaxLength || (status.HasValue && !Enum.IsDefined(status.Value))
            || (ocr.HasValue && !Enum.IsDefined(ocr.Value)))
            return BadRequest();

        var turkish = CultureInfo.GetCultureInfo("tr-TR");
        var rows = BuildRows(completed, completed ? null : status, string.IsNullOrEmpty(q) ? null : q, ocr).Rows;
        var csv = new System.Text.StringBuilder();
        void Line(params string?[] cells) => csv.AppendJoin(';', cells.Select(Cell)).Append("\r\n");
        Line("Başvuru no", "Öğrenci", "Öğrenci no", "Bölüm", "İşyeri", "Öğretim yılı", "Yarıyıl", "Staj başlangıcı",
            "Staj bitişi", "Net staj günü", "Durum", "OCR sonucu", "E-posta", "Telefon");
        foreach (var row in rows)
        {
            var a = row.Application;
            Line(a.Id.ToString(CultureInfo.InvariantCulture), row.StudentName, row.StudentNumber, a.Department, a.CompanyName,
                a.AcademicYear, a.Semester, a.StartDate.ToString("dd.MM.yyyy", turkish), a.EndDate.ToString("dd.MM.yyyy", turkish),
                a.NetWorkDays.ToString("0.##", turkish), StatusWorkflowEngine.GetDisplayName(a.Status),
                row.ReadingStatus.GetDisplayName(), a.Email, a.Phone);
        }
        byte[] bytes = [.. System.Text.Encoding.UTF8.GetPreamble(), .. System.Text.Encoding.UTF8.GetBytes(csv.ToString())];
        string name = $"staj-basvurulari{(completed ? "-tamamlanan" : "")}-{DateTime.Now:yyyyMMdd}.csv";
        return File(bytes, "text/csv; charset=utf-8", name);
    }

    // Excel'de "=", "+", "-", "@" ile başlayan hücre formül olarak çalışmasın diye başına ' eklenir.
    private static string Cell(string? value)
    {
        string text = value ?? "";
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            text = "'" + text;
        return text.IndexOfAny([';', '"', '\n', '\r']) >= 0 ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
    }

    private ViewResult Dashboard(bool completed = false, ApplicationStatus? status = null, string? search = null,
        Ek16ReadingStatus? ocr = null, DatasetImportResult? result = null, string? error = null)
    {
        var (applicationRows, reviewQueue, summary) = BuildRows(completed, status, search, ocr);
        return View("Index", new AdminDashboard(applicationRows, reviewQueue, completed, status, search, ocr, result, error, summary));
    }

    private (List<AdminApplicationRow> Rows, List<AdminApplicationRow> ReviewQueue, AdminSummary Summary) BuildRows(
        bool completed, ApplicationStatus? status, string? search, Ek16ReadingStatus? ocr)
    {
        var admin = HttpContext.GetCurrentUser();
        var all = internships.GetApplications(admin, null);
        var summary = new AdminSummary(all.Count, all.Select(a => a.StudentId).Distinct().Count(),
            all.Count(a => a.Status == ApplicationStatus.Uploaded), all.Count(a => a.Status == ApplicationStatus.UnderReview),
            all.Count(a => a.Status == ApplicationStatus.FaultyOrMissing), all.Count(a => a.Status == ApplicationStatus.Approved),
            all.Count(a => a.Status == ApplicationStatus.Completed));
        var applications = completed
            ? internships.GetCompletedApplications(admin)
            : status is null ? all : internships.GetApplications(admin, status);
        IReadOnlyList<InternshipApplication> underReview = completed ? [] : status == ApplicationStatus.UnderReview
            ? applications
            : internships.GetApplications(admin, ApplicationStatus.UnderReview);
        var students = internships.GetApplicationStudents(admin);
        var latestDocuments = documents.GetLatestEk16Documents(admin);
        // Türkçe adlar, Türkçe karakter girmeden de aranabilsin.
        string? normalizedSearch = search?.Replace('ı', 'i');

        AdminApplicationRow CreateRow(InternshipApplication application) => new(application,
            students.GetValueOrDefault(application.StudentId), latestDocuments.GetValueOrDefault(application.Id).GetReadingStatus());

        var applicationRows = applications
            .Select(CreateRow)
            .Where(row => normalizedSearch is null || MatchesSearch(row, normalizedSearch))
            .Where(row => ocr is null || row.ReadingStatus == ocr)
            .OrderByDescending(row => row.Application.Id)
            .ToList();
        var reviewQueue = underReview.Select(CreateRow).ToList();
        return (applicationRows, reviewQueue, summary);
    }

    private static bool MatchesSearch(AdminApplicationRow row, string search) =>
        (row.Student is not null && StudentNameComparison.IndexOf(row.Student.FullName.Replace('ı', 'i'), search,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0) ||
        row.StudentNumber?.Contains(search, StringComparison.OrdinalIgnoreCase) == true;

    private RedirectToActionResult Ek17SelectionError(string message)
    {
        TempData["Ek17SelectionError"] = message;
        return RedirectToAction(nameof(Index), new { completed = true });
    }
}
