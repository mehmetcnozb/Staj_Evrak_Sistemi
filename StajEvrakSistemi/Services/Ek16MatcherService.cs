using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using StajEvrakSistemi.Core;
using StajEvrakSistemi.Data;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services;

/// <summary>
/// Ogrenci ve iletisim bilgilerini veri setiyle, form alanlarini okunmus belgeyle karsilastirir.
/// Belge dogrulamasi yalnizca son yuklenen belgenin alanlari birlikte uyusursa kaydedilir.
/// </summary>
public class Ek16MatcherService
{
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    private const string SelectApplications = """
        SELECT i.Id, i.StudentId, u.StudentNumber, u.IdentityNumber, u.FullName, i.Department, i.AcademicYear, u.IsForeign,
               i.StartDate, i.EndDate, i.WorkDays, i.Address, i.Phone, i.Email, i.Fax,
               i.Semester, i.CompanyName, i.EngineerCount, i.Status
        FROM Internships i
        JOIN Users u ON u.Id = i.StudentId
        """;

    private readonly DatabaseManager _database;
    private readonly Func<DateTime> _utcNow;

    public Ek16MatcherService(DatabaseManager database, Func<DateTime>? utcNow = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>
    /// Basvuruyu veri setiyle karsilastirir. Tek basina belge dogrulamasi vermez.
    /// </summary>
    public Ek16ComparisonResult CompareWithEk16(User user, int applicationId)
    {
        using var connection = _database.GetConnection();
        using var transaction = connection.BeginTransaction();

        var application = LoadAuthorizedApplication(connection, transaction, user, applicationId);

        var result = Compare(connection, transaction, application);
        if (!result.IsMatched && application.Status != ApplicationStatus.Completed)
            InvalidateVerification(connection, transaction, applicationId);
        transaction.Commit();
        return result;
    }

    /// <summary>
    /// Yonetici icin tum basvurulari veri setiyle karsilastirir. Belge dogrulamasi vermez.
    /// </summary>
    public IReadOnlyList<Ek16ComparisonResult> CompareAllApplicationsWithEk16(User admin)
    {
        using var connection = _database.GetConnection();
        using var transaction = connection.BeginTransaction();

        EnsureActor(connection, transaction, admin);
        if (admin.Role != UserRole.Admin || !admin.HasPermission(Permission.ViewAllInternships))
            throw new ForbiddenAccessException("Toplu karşılaştırmayı yalnızca yönetici yapabilir.");

        var results = LoadApplications(connection, transaction, applicationId: null)
            .Select(application => Compare(connection, transaction, application))
            .ToList();

        transaction.Commit();
        return results;
    }

    /// <summary>
    /// Okunmus ogrenci, staj ve iletisim alanlariyla formu karsilastirir. Bu on kontrol veri kaydetmez.
    /// </summary>
    /// <exception cref="KeyNotFoundException">Basvuru bulunamadi.</exception>
    public ScannedDocumentComparisonResult CompareFormWithScannedDocument(
        User user, int applicationId, ScannedDocumentFields scanned)
    {
        ArgumentNullException.ThrowIfNull(scanned);

        using var connection = _database.GetConnection();
        using var transaction = connection.BeginTransaction();

        var app = LoadAuthorizedApplication(connection, transaction, user, applicationId);
        var discrepancies = GetScannedDiscrepancies(app, scanned);
        discrepancies.AddRange(ContactDocumentValidator.Compare(GetApplicationDetails(app), scanned));
        discrepancies.AddRange(ApplicationDocumentValidator.Compare(GetApplicationDetails(app), scanned));
        var internship = GetInternshipComparison(app, scanned);
        discrepancies.AddRange(internship.Discrepancies);

        return new ScannedDocumentComparisonResult(applicationId, discrepancies.Distinct().ToArray(), _utcNow(),
            internship.CalculatedWorkDays, internship.DocumentCalculatedWorkDays);
    }

    /// <summary>
    /// Son belgenin ogrenci bilgilerini basvuru sahibi ve veri setiyle birlikte dogrular.
    /// Staj, iletisim, yariyil ve isyeri alanlarini da basvuruyla karsilastirir.
    /// Okunmus alanlarin belirtilen belgeden alinmasi, belge okuyucunun sorumlulugundadir.
    /// </summary>
    /// <exception cref="KeyNotFoundException">Basvuru veya belge bulunamadi.</exception>
    public Ek16ComparisonResult CompareScannedDocumentWithDataset(
        User user, int applicationId, int documentId, ScannedDocumentFields scanned) =>
        CompareScannedDocumentWithDataset(user, applicationId, documentId, scanned, approval: null);

    internal Ek16ComparisonResult PreviewDocumentComparison(User admin, int applicationId,
        Ek16DocumentReading reading, DateTime uploadedAt)
    {
        if (admin.Role != UserRole.Admin || !admin.HasPermission(Permission.ReviewDocument))
            throw new ForbiddenAccessException("Bu işlemi yalnızca yönetici yapabilir.");

        using var connection = _database.GetConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var app = LoadAuthorizedApplication(connection, transaction, admin, applicationId);
        return CompareDocument(connection, transaction, app, reading, uploadedAt);
    }

    public void ReviewScannedDocument(User admin, int applicationId, int documentId, ScannedDocumentFields scanned,
        DocumentApprovalFields approval, string? readError = null, IReadOnlyDictionary<string, string?>? corrections = null)
    {
        ArgumentNullException.ThrowIfNull(approval);
        if (admin.Role != UserRole.Admin || !admin.HasPermission(Permission.ReviewDocument))
            throw new ForbiddenAccessException("Bu işlemi yalnızca yönetici yapabilir.");

        CompareScannedDocumentWithDataset(admin, applicationId, documentId, scanned, approval, readError, corrections);
    }

    private Ek16ComparisonResult CompareScannedDocumentWithDataset(
        User user, int applicationId, int documentId, ScannedDocumentFields scanned, DocumentApprovalFields? approval, string? readError = null, IReadOnlyDictionary<string, string?>? corrections = null)
    {
        ArgumentNullException.ThrowIfNull(scanned);

        using var connection = _database.GetConnection();
        using var transaction = connection.BeginTransaction();

        var result = CompareScannedDocumentWithDataset(connection, transaction, user, applicationId, documentId,
            scanned, approval, readError, ApplicationStatus.UnderReview, corrections);
        transaction.Commit();
        return result;
    }

    internal void RefreshCompletedReview(SqliteConnection connection, SqliteTransaction transaction,
        User admin, Ek16Document document, ScannedDocumentFields scanned, string? readError)
    {
        if (!admin.HasPermission(Permission.ReviewDocument))
            throw new ForbiddenAccessException("Bu işlemi yalnızca yönetici yapabilir.");

        CompareScannedDocumentWithDataset(connection, transaction, admin, document.InternshipId, document.Id,
            scanned, document.ApprovalFields, readError, ApplicationStatus.Completed);
    }

    private Ek16ComparisonResult CompareScannedDocumentWithDataset(SqliteConnection connection, SqliteTransaction transaction,
        User user, int applicationId, int documentId, ScannedDocumentFields scanned,
        DocumentApprovalFields? approval, string? readError, ApplicationStatus expectedStatus,
        IReadOnlyDictionary<string, string?>? corrections = null)
    {
        var app = LoadAuthorizedApplication(connection, transaction, user, applicationId);
        if (user.Role == UserRole.Student && app.Status == ApplicationStatus.Completed)
            throw new ForbiddenAccessException("Tamamlanan belgeyi yalnızca yönetici değiştirebilir.");
        if (approval is not null && app.Status != expectedStatus)
            throw new InvalidOperationException("Başvurunun mevcut durumunda inceleme kaydedilemez.");
        var (uploadedAt, analysis, savedCorrections) = GetLatestDocument(connection, transaction, applicationId, documentId);

        // Ham OCR verisi değişmez; yalnızca son belgeye ait yönetici incelemesi uygulanır.
        var reading = analysis ?? new Ek16DocumentReading(documentId, scanned, readError);
        if (corrections is not null)
        {
            if (approval is null || user.Role != UserRole.Admin || !user.HasPermission(Permission.ReviewDocument))
                throw new ForbiddenAccessException("OCR alanlarını yalnızca yönetici inceleyebilir.");
            savedCorrections = ManualOcrReview.Create(reading, corrections, savedCorrections, user.Id, _utcNow());
            using var save = connection.CreateCommand();
            save.Transaction = transaction;
            save.CommandText = "UPDATE Documents SET OcrCorrectionsJson = $json WHERE Id = $id;";
            save.Parameters.AddWithValue("$json", JsonSerializer.Serialize(savedCorrections));
            save.Parameters.AddWithValue("$id", documentId);
            save.ExecuteNonQuery();
        }
        reading = ManualOcrReview.Apply(reading, savedCorrections);
        var result = CompareDocument(connection, transaction, app, reading, uploadedAt, approval);
        SaveVerification(connection, transaction, result, documentId);

        if (approval is not null)
        {
            var errors = result.Discrepancies.Select(item => item.Message).Distinct().ToArray();
            string? rejectionReason = errors.Length == 0 ? null : string.Join("\n", errors);
            if (expectedStatus == ApplicationStatus.UnderReview)
                DocumentService.SaveApprovalFields(connection, transaction, user, documentId, approval, rejectionReason, result.ComparedAt);
            else if (rejectionReason is not null)
                throw new InvalidOperationException($"Son onaylı Ek-16 yeniden doğrulanamadı. {rejectionReason}");
            SaveReviewedFields(connection, transaction, documentId, reading.Fields, result.MatchedRecord, rejectionReason);
        }

        return result;
    }

    private Ek16ComparisonResult CompareDocument(SqliteConnection connection, SqliteTransaction transaction,
        ApplicationInfo app, Ek16DocumentReading reading, DateTime uploadedAt, DocumentApprovalFields? approval = null)
    {
        // Referans kayıt, belgeden okunan kimlik yerine başvuru sahibine göre seçilir.
        var reference = Compare(connection, transaction, app);
        var scanned = reading.Fields;
        var internship = GetInternshipComparison(app, scanned);
        var readIssues = Ek16ReadingValidator.GetIssues(reading).ToArray();
        var deliveryErrors = InternshipDateValidator.GetDocumentDeliveryErrors(uploadedAt, app.StartDate);
        var approvalErrors = approval is null ? Array.Empty<string>() : EngineerApprovalValidator.GetDocumentApprovalErrors(approval);
        var documentIssues = GetScannedDiscrepancies(app, scanned)
            .Concat(CompareOptionalDatasetFields(reference.MatchedRecord, scanned))
            .Concat(internship.Discrepancies)
            .Concat(ContactDocumentValidator.Compare(GetApplicationDetails(app), scanned))
            .Concat(ApplicationDocumentValidator.Compare(GetApplicationDetails(app), scanned));
        // Boş bir alan için genel "okunamadı" hatasını yineleme, diğer karşılaştırma sonuçlarını koru.
        var unreadFields = readIssues.Select(issue => issue.Field).ToHashSet();
        var discrepancies = reference.Discrepancies.Concat(readIssues)
            .Concat(documentIssues.Where(issue => issue.OfficialValue is not null || !unreadFields.Contains(issue.Field)))
            .Concat(deliveryErrors.Concat(approvalErrors)
                .Select(message => new Ek16Discrepancy(Ek16Field.Record, null, null, message)))
            .Distinct().ToArray();
        return new Ek16ComparisonResult(app.Id, app.StudentId, app.StudentNumber, app.FullName,
            reference.MatchedRecord, discrepancies, reference.ComparedAt, reading.DocumentId,
            internship.CalculatedWorkDays, internship.DocumentCalculatedWorkDays);
    }

    private static void SaveReviewedFields(SqliteConnection connection, SqliteTransaction transaction,
        int documentId, ScannedDocumentFields scanned, OfficialStudentRecord? reference, string? rejectionReason)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE Documents SET VerifiedFieldsJson = $fields WHERE Id = $id;";
        // Bu isteğe bağlı alanlar yalnızca veri setinde karşılığı varsa doğrulanmıştır.
        var verified = scanned with
        {
            BirthDate = reference?.BirthDate is null ? null : scanned.BirthDate,
            PreviousInternshipDays = reference?.PreviousInternshipDays is null ? null : scanned.PreviousInternshipDays,
            HealthAidStatus = reference?.HealthAidStatus is null ? null : scanned.HealthAidStatus
        };
        command.Parameters.AddWithValue("$fields", rejectionReason is null ? JsonSerializer.Serialize(verified) : DBNull.Value);
        command.Parameters.AddWithValue("$id", documentId);
        command.ExecuteNonQuery();
    }

    private static IEnumerable<Ek16Discrepancy> CompareOptionalDatasetFields(
        OfficialStudentRecord? reference, ScannedDocumentFields scanned)
    {
        if (reference is null)
            yield break;

        foreach (var (field, label, documentValue, referenceValue) in new[]
        {
            (Ek16Field.BirthDate, "Doğum tarihi", scanned.BirthDate?.ToString("dd.MM.yyyy"),
                reference.BirthDate?.ToString("dd.MM.yyyy")),
            (Ek16Field.PreviousInternshipDays, "Önceki staj günü", scanned.PreviousInternshipDays?.ToString(),
                reference.PreviousInternshipDays?.ToString()),
            (Ek16Field.HealthAidStatus, "Sağlık yardımı statüsü", scanned.HealthAidStatus, reference.HealthAidStatus)
        })
        {
            if (documentValue is not null && referenceValue is not null
                && NormalizeText(documentValue) != NormalizeText(referenceValue))
                yield return new Ek16Discrepancy(field, documentValue, referenceValue,
                    $"{label} uyuşmuyor: Ek-16 belgesinde '{documentValue}', veri setinde '{referenceValue}'.");
        }
    }

    private static InternshipComparisonResult GetInternshipComparison(ApplicationInfo app, ScannedDocumentFields scanned) =>
        InternshipDocumentValidator.Compare(GetApplicationDetails(app), scanned);

    private static InternshipApplication GetApplicationDetails(ApplicationInfo app) => new()
    {
        StartDate = app.StartDate, EndDate = app.EndDate, WorkDays = app.WorkDays.ToList(),
        Address = app.Address, Phone = app.Phone, Email = app.Email, Fax = app.Fax,
        Semester = app.Semester, CompanyName = app.CompanyName ?? string.Empty, EngineerCount = app.EngineerCount
    };

    private static void EnsureActor(SqliteConnection connection, SqliteTransaction transaction, User user)
    {
        if (user is null)
            throw new LoginRequiredException("Karşılaştırma için giriş yapmalısınız.");
        UserGuard.EnsureUserInDatabase(connection, transaction, user);
    }

    private static ApplicationInfo LoadAuthorizedApplication(
        SqliteConnection connection, SqliteTransaction transaction, User user, int applicationId)
    {
        EnsureActor(connection, transaction, user);
        var app = LoadApplications(connection, transaction, applicationId).SingleOrDefault()
            ?? throw new KeyNotFoundException("Karşılaştırılacak başvuru bulunamadı.");
        if (!user.HasPermission(Permission.ViewAllInternships)
            && !(user.HasPermission(Permission.ViewOwnInternships) && app.StudentId == user.Id))
            throw new ForbiddenAccessException("Yalnızca kendi başvurunuzun bilgilerini karşılaştırabilirsiniz.");
        return app;
    }

    private static (DateTime UploadedAt, Ek16DocumentReading? Reading, IReadOnlyList<OcrFieldCorrection> Corrections) GetLatestDocument(
        SqliteConnection connection, SqliteTransaction transaction, int applicationId, int documentId)
    {
        using var latest = connection.CreateCommand();
        latest.Transaction = transaction;
        latest.CommandText = """
            SELECT Id, UploadedAt, AnalysisJson, OcrCorrectionsJson FROM Documents WHERE InternshipId = $id AND DocumentType = 'Ek16'
            ORDER BY Id DESC LIMIT 1;
            """;
        latest.Parameters.AddWithValue("$id", applicationId);
        using var row = latest.ExecuteReader();
        if (!row.Read() || row.GetInt32(0) != documentId)
            throw new InvalidOperationException("Karşılaştırma son yüklenen Ek-16 belgesine ait olmalı.");
        var uploadedAt = DateTime.Parse(row.GetString(1), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        return (uploadedAt, row.IsDBNull(2) ? null : Ek16AnalysisStore.ParseResult(documentId, row.GetString(2)),
            ManualOcrReview.Parse(row.IsDBNull(3) ? null : row.GetString(3)));
    }

    private static List<Ek16Discrepancy> GetScannedDiscrepancies(ApplicationInfo app, ScannedDocumentFields scanned)
    {
        var errors = GetApplicationValidationErrors(app);
        CompareWithScanned(errors, Ek16Field.StudentNumber, "Öğrenci numarası", app.StudentNumber, scanned.StudentNumber, false);
        CompareWithScanned(errors, Ek16Field.IdentityNumber, "Kimlik numarası", app.IdentityNumber, scanned.IdentityNumber, false);
        CompareWithScanned(errors, Ek16Field.FullName, "Ad soyad", app.FullName, scanned.FullName, true);
        CompareWithScanned(errors, Ek16Field.Department, "Bolum", app.Department, scanned.Department, true);
        CompareWithScanned(errors, Ek16Field.AcademicYear, "Öğretim yılı", app.AcademicYear, scanned.AcademicYear, false);
        if (!string.IsNullOrWhiteSpace(scanned.IdentityNumber))
            CheckIdentity(errors, scanned.IdentityNumber.Trim(), app.IsForeign, "Belgedeki");
        return errors;
    }

    private static List<Ek16Discrepancy> GetApplicationValidationErrors(ApplicationInfo app)
    {
        var errors = new List<Ek16Discrepancy>();
        errors.AddRange(ContactDocumentValidator.GetApplicationErrors(GetApplicationDetails(app)));
        errors.AddRange(ApplicationDocumentValidator.GetApplicationErrors(GetApplicationDetails(app)));
        CheckIdentity(errors, app.IdentityNumber?.Trim(), app.IsForeign, "Kayitli");
        if (!FormatValidator.IsValidStudentNumber(app.StudentNumber))
            errors.Add(new(Ek16Field.StudentNumber, app.StudentNumber, null, "Kayıtlı öğrenci numarası boş olamaz."));
        if (!InternshipDateValidator.IsAcademicYearValid(app.AcademicYear))
            errors.Add(new(Ek16Field.AcademicYear, app.AcademicYear, null, "Kayıtlı öğretim yılının biçimi geçersiz."));
        return errors;
    }

    private static void CheckIdentity(List<Ek16Discrepancy> errors, string? identity, bool isForeign, string source)
    {
        if (!IdentityNumberValidator.IsValidForNationality(identity, isForeign, validateChecksum: true))
            errors.Add(new(Ek16Field.IdentityNumber, identity, null, isForeign
                ? $"{source} yabancı kimlik numarası 11 rakamdan oluşmalı ve 99 ile başlamalı."
                : $"{source} T.C. kimlik numarasının biçimi veya kontrol haneleri geçersiz."));
    }

    private Ek16ComparisonResult Compare(
        SqliteConnection connection, SqliteTransaction transaction, ApplicationInfo app, string source = "başvuruda")
    {
        DateTime now = _utcNow();
        var official = FindBestRecord(connection, transaction, app);
        var discrepancies = GetApplicationValidationErrors(app);

        if (official is null)
        {
            var notFound = new Ek16Discrepancy(
                Ek16Field.Record,
                $"{app.StudentNumber ?? "-"} / {app.IdentityNumber ?? "-"}",
                null,
                $"Öğrenci Ek-16 staj listesinde bulunamadı (öğrenci no: {app.StudentNumber ?? "yok"}, " +
                $"kimlik no: {app.IdentityNumber ?? "yok"}).");

            discrepancies.Add(notFound);
            return new Ek16ComparisonResult(app.Id, app.StudentId, app.StudentNumber, app.FullName, null, discrepancies, now);
        }

        discrepancies.AddRange(ContactDocumentValidator.CompareWithReference(GetApplicationDetails(app), official));
        CheckIdentity(discrepancies, official.IdentityNumber, official.IsForeign, "Veri setindeki");
        if (app.IsForeign != official.IsForeign)
            discrepancies.Add(new(Ek16Field.Nationality, app.IsForeign ? "Yabanci" : "T.C.", official.Nationality,
                "Kayıtlı uyruk seçimi veri setindeki uyrukla uyuşmuyor."));

        CompareExact(discrepancies, Ek16Field.StudentNumber, "Öğrenci numarası", app.StudentNumber, official.StudentNumber, source);
        CompareExact(discrepancies, Ek16Field.IdentityNumber, "T.C./Yabancı kimlik numarası", app.IdentityNumber, official.IdentityNumber, source);
        CompareText(discrepancies, Ek16Field.FullName, "Ad soyad", app.FullName, official.FullName, source);
        CompareText(discrepancies, Ek16Field.Department, "Bölüm", app.Department, official.Department, source);
        CompareExact(discrepancies, Ek16Field.AcademicYear, "Öğretim yılı (dönem)", app.AcademicYear, official.AcademicYear, source);

        return new Ek16ComparisonResult(app.Id, app.StudentId, app.StudentNumber, app.FullName, official, discrepancies, now);
    }

    /// <summary>
    /// Öğrenci no veya kimlik no ile eşleşen Ek-16 kayıtları arasından en uygununu seçer:
    /// iki numarası da tutan ve aynı öğretim yılına ait kayıt önceliklidir.
    /// </summary>
    private static OfficialStudentRecord? FindBestRecord(SqliteConnection connection, SqliteTransaction transaction, ApplicationInfo app)
    {
        if (app.StudentNumber is null && app.IdentityNumber is null)
            return null;

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT Id, StudentNumber, IdentityNumber, FullName, Nationality, Department, AcademicYear, BirthDate, Address,
                   PreviousInternshipDays, Email, Phone, HealthAidStatus, ImportedAt, ImportedBy
            FROM OfficialStudentRecords
            WHERE StudentNumber = $studentNumber OR IdentityNumber = $identity
            ORDER BY Id;
            """;
        command.Parameters.AddWithValue("$studentNumber", (object?)app.StudentNumber ?? DBNull.Value);
        command.Parameters.AddWithValue("$identity", (object?)app.IdentityNumber ?? DBNull.Value);

        var candidates = new List<OfficialStudentRecord>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                candidates.Add(MapRecord(reader));
        }

        return candidates
            .OrderByDescending(r =>
                (r.StudentNumber == app.StudentNumber ? 4 : 0)
                + (r.IdentityNumber == app.IdentityNumber ? 4 : 0)
                + (r.AcademicYear == app.AcademicYear ? 2 : 0))
            .FirstOrDefault();
    }

    // source: karşılaştırmanın sol tarafını anlatan ifade ("başvuruda" ya da "Ek-16 belgesinde").
    private static void CompareExact(
        List<Ek16Discrepancy> discrepancies, Ek16Field field, string label, string? applicationValue, string officialValue,
        string source = "başvuruda")
    {
        string? value = applicationValue?.Trim();
        if (string.IsNullOrEmpty(value))
            discrepancies.Add(new Ek16Discrepancy(field, null, officialValue,
                $"{label} {source} yok; Ek-16 listesinde '{officialValue}'."));
        else if (value != officialValue)
            discrepancies.Add(new Ek16Discrepancy(field, value, officialValue,
                $"{label} uyuşmuyor: {source} '{value}', Ek-16 listesinde '{officialValue}'."));
    }

    // Ad soyad ve bölüm büyük/küçük harf ve fazla boşluk farkı gözetmeden karşılaştırılır.
    private static void CompareText(
        List<Ek16Discrepancy> discrepancies, Ek16Field field, string label, string? applicationValue, string officialValue,
        string source = "başvuruda")
    {
        if (string.IsNullOrWhiteSpace(applicationValue))
            discrepancies.Add(new Ek16Discrepancy(field, null, officialValue,
                $"{label} {source} yok; Ek-16 listesinde '{officialValue}'."));
        else if (NormalizeText(applicationValue) != NormalizeText(officialValue))
            discrepancies.Add(new Ek16Discrepancy(field, applicationValue.Trim(), officialValue,
                $"{label} uyuşmuyor: {source} '{applicationValue.Trim()}', Ek-16 listesinde '{officialValue}'."));
    }

    // Belgeden okunamayan alan da uyuşmazlık sayılır: belge okunaklı değilse teslime hazır olmaz.
    private static void CompareWithScanned(
        List<Ek16Discrepancy> discrepancies, Ek16Field field, string label,
        string? applicationValue, string? scannedValue, bool ignoreCaseAndSpacing)
    {
        string? application = applicationValue?.Trim();
        string? scanned = scannedValue?.Trim();

        if (string.IsNullOrEmpty(scanned))
        {
            discrepancies.Add(new Ek16Discrepancy(field, application, null,
                $"{label} Ek-16 belgesinden okunamadı."));
            return;
        }

        if (string.IsNullOrEmpty(application))
        {
            discrepancies.Add(new Ek16Discrepancy(field, null, scanned,
                $"{label} başvuruda girilmemiş; Ek-16 belgesinde '{scanned}'."));
            return;
        }

        bool same = ignoreCaseAndSpacing
            ? NormalizeText(application) == NormalizeText(scanned)
            : application == scanned;

        if (!same)
            discrepancies.Add(new Ek16Discrepancy(field, application, scanned,
                $"{label} uyuşmuyor: başvuruda '{application}', Ek-16 belgesinde '{scanned}'."));
    }

    private static string NormalizeText(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpper(Turkish);

    private static void SaveVerification(
        SqliteConnection connection, SqliteTransaction transaction, Ek16ComparisonResult result, int documentId)
    {
        if (!result.IsMatched)
        {
            InvalidateVerification(connection, transaction, result.ApplicationId);
            return;
        }
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE Internships SET Ek16Verified = $verified, Ek16VerifiedAt = $verifiedAt, NetWorkDays = $days
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$verified", 1);
        command.Parameters.AddWithValue("$verifiedAt", result.ComparedAt.ToString("o", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$id", result.ApplicationId);
        command.Parameters.AddWithValue("$days", (double)result.CalculatedWorkDays!.Value);
        command.ExecuteNonQuery();

        using var document = connection.CreateCommand();
        document.Transaction = transaction;
        document.CommandText = """
            UPDATE Documents SET StudentFieldsVerified = 1, StudentFieldsVerifiedAt = $at,
                InternshipFieldsVerified = 1, InternshipFieldsVerifiedAt = $at,
                ContactFieldsVerified = 1, ContactFieldsVerifiedAt = $at,
                ApplicationFieldsVerified = 1, ApplicationFieldsVerifiedAt = $at
            WHERE Id = $documentId AND InternshipId = $applicationId;
            """;
        document.Parameters.AddWithValue("$at", result.ComparedAt.ToString("o", CultureInfo.InvariantCulture));
        document.Parameters.AddWithValue("$documentId", documentId);
        document.Parameters.AddWithValue("$applicationId", result.ApplicationId);
        document.ExecuteNonQuery();
    }

    private static void InvalidateVerification(SqliteConnection connection, SqliteTransaction transaction, int applicationId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE Internships SET Ek16Verified = 0, Ek16VerifiedAt = NULL WHERE Id = $id;
            UPDATE Documents SET StudentFieldsVerified = 0, StudentFieldsVerifiedAt = NULL,
                InternshipFieldsVerified = 0, InternshipFieldsVerifiedAt = NULL,
                ContactFieldsVerified = 0, ContactFieldsVerifiedAt = NULL,
                ApplicationFieldsVerified = 0, ApplicationFieldsVerifiedAt = NULL, IsApproved = 0, VerifiedFieldsJson = NULL
            WHERE InternshipId = $id;
            """;
        command.Parameters.AddWithValue("$id", applicationId);
        command.ExecuteNonQuery();
    }

    private static List<ApplicationInfo> LoadApplications(
        SqliteConnection connection, SqliteTransaction transaction, int? applicationId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = applicationId is null
            ? $"{SelectApplications} ORDER BY i.Id;"
            : $"{SelectApplications} WHERE i.Id = $id;";
        if (applicationId is not null)
            command.Parameters.AddWithValue("$id", applicationId.Value);

        var applications = new List<ApplicationInfo>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string? Str(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
            DateTime Date(int index) => !reader.IsDBNull(index)
                && DateTime.TryParseExact(reader.GetString(index), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var value) ? value : default;
            var days = reader.IsDBNull(10) ? Array.Empty<DayOfWeek>() : reader.GetString(10).Split(',')
                .Select(value => Enum.TryParse<DayOfWeek>(value.Trim(), true, out var day) && Enum.IsDefined(day)
                    ? day : (DayOfWeek)(-1)).ToArray();
            applications.Add(new ApplicationInfo(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6), reader.GetInt32(7) == 1, Date(8), Date(9), days,
                Str(11), Str(12), Str(13), Str(14), Str(15), Str(16), reader.IsDBNull(17) ? 0 : reader.GetInt32(17),
                Enum.Parse<ApplicationStatus>(reader.GetString(18))));
        }
        return applications;
    }

    private static OfficialStudentRecord MapRecord(SqliteDataReader reader) =>
        new(studentNumber: reader.GetString(1),
            identityNumber: reader.GetString(2),
            fullName: reader.GetString(3),
            nationality: reader.GetString(4),
            department: reader.GetString(5),
            academicYear: reader.GetString(6),
            birthDate: reader.IsDBNull(7) ? null : DateTime.ParseExact(reader.GetString(7), "yyyy-MM-dd", CultureInfo.InvariantCulture),
            address: reader.IsDBNull(8) ? null : reader.GetString(8),
            previousInternshipDays: reader.IsDBNull(9) ? null : reader.GetInt32(9),
            email: reader.IsDBNull(10) ? null : reader.GetString(10),
            phone: reader.IsDBNull(11) ? null : reader.GetString(11),
            healthAidStatus: reader.IsDBNull(12) ? null : reader.GetString(12))
        {
            Id = reader.GetInt32(0),
            ImportedAt = DateTime.Parse(reader.GetString(13), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
            ImportedByUserId = reader.IsDBNull(14) ? null : reader.GetInt32(14)
        };

    private sealed record ApplicationInfo(
        int Id,
        int StudentId,
        string? StudentNumber,
        string? IdentityNumber,
        string FullName,
        string? Department,
        string AcademicYear,
        bool IsForeign,
        DateTime StartDate,
        DateTime EndDate,
        IReadOnlyList<DayOfWeek> WorkDays,
        string? Address, string? Phone, string? Email, string? Fax,
        string? Semester, string? CompanyName, int EngineerCount, ApplicationStatus Status);
}
