using System.Globalization;
using Microsoft.Data.Sqlite;
using StajEvrakSistemi.Core;
using StajEvrakSistemi.Data;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services;

/// <summary>
/// Ek-16 belgesinin yüklenmesi, listelenmesi ve silinmesi. Yükleme önce belge kurallarından
/// (kabul edilen format: .doc/.docx, PDF, JPEG, PNG) ve statü kısıtlarından geçer; geçen dosya depolama
/// klasörüne kopyalanır ve Documents tablosuna yazılır.
/// </summary>
public class DocumentService
{
    private readonly DatabaseManager _database;
    private readonly StatusWorkflowEngine _engine;
    private readonly string _storageRoot;
    private readonly Func<DateTime> _utcNow;

    public DocumentService(
        DatabaseManager database, StatusWorkflowEngine engine, string storageRoot, Func<DateTime>? utcNow = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        if (string.IsNullOrWhiteSpace(storageRoot))
            throw new ArgumentException("Depolama klasörü boş olamaz.", nameof(storageRoot));

        _storageRoot = Path.GetFullPath(storageRoot);
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>
    /// Öğrencinin kendi başvurusuna Ek-16 belgesi yükler.
    /// Başvuru Hatalı/Eksik statüsündeyse yükleme sonrası başvuru otomatik olarak Yüklendi statüsüne döner.
    /// </summary>
    /// <exception cref="DocumentValidationException">Dosya kurallara uymuyor (ör. kabul edilmeyen format).</exception>
    /// <exception cref="ForbiddenAccessException">Öğrenci değil ya da başkasının başvurusu.</exception>
    /// <exception cref="InvalidOperationException">Başvurunun statüsü değişikliğe izin vermiyor.</exception>
    public Ek16Document UploadDocument(User student, int internshipId, string sourceFilePath)
        => StoreDocument(student, internshipId, sourceFilePath, replaceDocumentId: null);

    public Ek16Document ReplaceCompletedDocument(User admin, int internshipId, int documentId, string sourceFilePath)
        => StoreDocument(admin, internshipId, sourceFilePath, documentId);

    private Ek16Document StoreDocument(User user, int internshipId, string sourceFilePath, int? replaceDocumentId)
    {
        if (user is null)
            throw new LoginRequiredException("Evrak yüklemek için giriş yapmalısınız.");
        if (replaceDocumentId is null && !user.HasPermission(Permission.UploadDocument))
            throw new ForbiddenAccessException("403 Yetkisiz Erişim: Evrağı yalnızca öğrenci yükleyebilir.");
        if (replaceDocumentId is not null && user.Role != UserRole.Admin)
            throw new ForbiddenAccessException("Tamamlanan belgeyi yalnızca yönetici değiştirebilir.");

        _engine.ValidateUpdateOperation(internshipId, user);
        DateTime uploadedAt = _utcNow();

        var candidate = new Ek16Document(internshipId, sourceFilePath);
        var errors = candidate.GetValidationErrors();
        if (errors.Count > 0)
            throw new DocumentValidationException(errors);

        string directory = Path.Combine(_storageRoot, internshipId.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(directory);
        string destination = Path.Combine(directory, $"{Guid.NewGuid():N}.{candidate.FileFormat}");
        File.Copy(sourceFilePath, destination);

        var document = new Ek16Document(internshipId, destination) { UploadedAt = uploadedAt };
        try
        {
            using var connection = _database.GetConnection();
            using var transaction = connection.BeginTransaction();
            var status = _engine.ValidateUpdateOperation(connection, transaction, internshipId, user);
            string? replacedPath = replaceDocumentId is int documentId
                ? FindCompletedDocument(connection, transaction, status, internshipId, documentId) : null;

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO Documents (InternshipId, DocumentType, FilePath, FileFormat, IsApproved, UploadedAt)
                VALUES ($internshipId, $type, $path, $format, 0, $uploadedAt);
                SELECT last_insert_rowid();
                """;
            command.Parameters.AddWithValue("$internshipId", internshipId);
            command.Parameters.AddWithValue("$type", document.DocumentType.ToString());
            command.Parameters.AddWithValue("$path", destination);
            command.Parameters.AddWithValue("$format", document.FileFormat);
            command.Parameters.AddWithValue("$uploadedAt", document.UploadedAt.ToString("o", CultureInfo.InvariantCulture));
            document.Id = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            InvalidateVerification(connection, transaction, internshipId);
            if (replaceDocumentId is int oldId)
            {
                DeleteDocumentRow(connection, transaction, oldId);
                _engine.ReopenAfterDocumentChange(connection, transaction, internshipId, user, "Yönetici tamamlanan Ek-16 belgesini değiştirdi.");
            }
            else if (status == ApplicationStatus.FaultyOrMissing)
                _engine.ChangeStatus(connection, transaction, internshipId, ApplicationStatus.Uploaded, user, "Belge yeniden yüklendi.");
            transaction.Commit();
            if (replacedPath is not null)
                RemoveStoredFile(replacedPath);
        }
        catch
        {
            RemoveStoredFile(destination);
            throw;
        }

        return document;
    }

    /// <summary>
    /// Başvurunun belgeleri. Öğrenci yalnızca kendi başvurusunun belgelerini, Admin hepsini görebilir.
    /// </summary>
    public IReadOnlyList<Ek16Document> GetDocuments(User user, int internshipId)
    {
        if (user is null)
            throw new LoginRequiredException("Evrakları görmek için giriş yapmalısınız.");

        using var connection = _database.GetConnection();
        UserGuard.EnsureUserInDatabase(connection, null, user);

        int ownerId = GetOwnerId(connection, internshipId);
        if (!user.HasPermission(Permission.ViewAllInternships) && ownerId != user.Id)
            throw new ForbiddenAccessException("403 Yetkisiz Erişim: Yalnızca kendi evraklarınızı görüntüleyebilirsiniz.");

        using var command = connection.CreateCommand();
        command.CommandText = $"{SelectDocuments} WHERE InternshipId = $id AND DocumentType = 'Ek16' ORDER BY Id;";
        command.Parameters.AddWithValue("$id", internshipId);
        return ReadDocuments(command);
    }

    public IReadOnlyDictionary<int, Ek16Document> GetLatestEk16Documents(User admin)
    {
        ArgumentNullException.ThrowIfNull(admin);
        if (!admin.HasPermission(Permission.ViewAllInternships))
            throw new ForbiddenAccessException("Tüm başvuruların belgelerini yalnızca yönetici görüntüleyebilir.");

        using var connection = _database.GetConnection();
        UserGuard.EnsureUserInDatabase(connection, null, admin);
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            {SelectDocuments}
            WHERE Id IN (SELECT MAX(Id) FROM Documents WHERE DocumentType = 'Ek16' GROUP BY InternshipId);
            """;
        return ReadDocuments(command).ToDictionary(document => document.InternshipId);
    }

    private const string SelectDocuments = """
        SELECT Id, FilePath, UploadedAt, IsApproved, RejectionReason,
               StudentApprovalPresent, AdvisorApprovalPresent, EmployerFieldsComplete,
               EmployerStampPresent, EmployerSignaturePresent, ApprovalReviewedByUserId, ApprovalReviewedAt,
               StudentFieldsVerified, StudentFieldsVerifiedAt, InternshipFieldsVerified, InternshipFieldsVerifiedAt,
               ContactFieldsVerified, ContactFieldsVerifiedAt, ApplicationFieldsVerified, ApplicationFieldsVerifiedAt,
               InternshipId
        FROM Documents
        """;

    private static IReadOnlyList<Ek16Document> ReadDocuments(SqliteCommand command)
    {
        var documents = new List<Ek16Document>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            bool? Flag(int index) => reader.IsDBNull(index) ? null : reader.GetInt32(index) == 1;
            var document = new Ek16Document(reader.GetInt32(20), reader.GetString(1))
            {
                Id = reader.GetInt32(0),
                UploadedAt = DateTime.Parse(reader.GetString(2), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
                ApprovalFields = new DocumentApprovalFields(Flag(5), Flag(6), Flag(7), Flag(8), Flag(9)),
                ApprovalReviewedByUserId = reader.IsDBNull(10) ? null : reader.GetInt32(10),
                ApprovalReviewedAt = reader.IsDBNull(11) ? null : DateTime.Parse(reader.GetString(11),
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
                StudentFieldsVerified = reader.GetInt32(12) == 1,
                StudentFieldsVerifiedAt = reader.IsDBNull(13) ? null : DateTime.Parse(reader.GetString(13),
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
                InternshipFieldsVerified = reader.GetInt32(14) == 1,
                ContactFieldsVerified = reader.GetInt32(16) == 1,
                ContactFieldsVerifiedAt = reader.IsDBNull(17) ? null : DateTime.Parse(reader.GetString(17),
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
                ApplicationFieldsVerified = reader.GetInt32(18) == 1,
                ApplicationFieldsVerifiedAt = reader.IsDBNull(19) ? null : DateTime.Parse(reader.GetString(19),
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
                InternshipFieldsVerifiedAt = reader.IsDBNull(15) ? null : DateTime.Parse(reader.GetString(15),
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)
            };
            document.RestoreState(reader.GetInt32(3) == 1, reader.IsDBNull(4) ? null : reader.GetString(4));
            documents.Add(document);
        }
        return documents;
    }

    // Belge inceleme sonucu yalnizca yonetici tarafindan ve son yuklenen Ek-16 icin kaydedilir.
    public IReadOnlyList<string> RecordApprovalFields(User admin, int documentId, DocumentApprovalFields fields)
    {
        if (admin is null)
            throw new LoginRequiredException("Belge inceleme sonucu icin giris yapmalisiniz.");
        ArgumentNullException.ThrowIfNull(fields);
        if (admin.Role != UserRole.Admin || !admin.HasPermission(Permission.ReviewDocument))
            throw new ForbiddenAccessException("Belge inceleme sonucunu yalnizca yonetici kaydedebilir.");

        using var connection = _database.GetConnection();
        using var transaction = connection.BeginTransaction();
        UserGuard.EnsureUserInDatabase(connection, transaction, admin);

        using var latest = connection.CreateCommand();
        latest.Transaction = transaction;
        latest.CommandText = """
            SELECT MAX(Id) FROM Documents
            WHERE DocumentType = 'Ek16' AND InternshipId =
                (SELECT InternshipId FROM Documents WHERE Id = $id AND DocumentType = 'Ek16');
            """;
        latest.Parameters.AddWithValue("$id", documentId);
        object? latestId = latest.ExecuteScalar();
        if (latestId is null or DBNull)
            throw new KeyNotFoundException("Incelenecek Ek-16 belgesi bulunamadi.");
        if (Convert.ToInt32(latestId, CultureInfo.InvariantCulture) != documentId)
            throw new InvalidOperationException("Inceleme sonucu son yuklenen Ek-16 belgesine ait olmali.");

        var errors = EngineerApprovalValidator.GetDocumentApprovalErrors(fields);
        string? rejectionReason = errors.Count == 0 ? null : string.Join(" ", errors);
        SaveApprovalFields(connection, transaction, admin, documentId, fields, rejectionReason, _utcNow());
        transaction.Commit();
        return errors;
    }

    internal static void SaveApprovalFields(SqliteConnection connection, SqliteTransaction transaction,
        User admin, int documentId, DocumentApprovalFields fields, string? rejectionReason, DateTime reviewedAt)
    {
        static object DbFlag(bool? value) => value.HasValue ? (value.Value ? 1 : 0) : DBNull.Value;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE Documents SET StudentApprovalPresent = $student, AdvisorApprovalPresent = $advisor,
                EmployerFieldsComplete = $employer, EmployerStampPresent = $stamp, EmployerSignaturePresent = $signature,
                ApprovalReviewedByUserId = $reviewer, ApprovalReviewedAt = $reviewedAt,
                IsApproved = CASE WHEN $valid = 1 THEN IsApproved ELSE 0 END,
                RejectionReason = $reason
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$student", DbFlag(fields.StudentApprovalPresent));
        command.Parameters.AddWithValue("$advisor", DbFlag(fields.AdvisorApprovalPresent));
        command.Parameters.AddWithValue("$employer", DbFlag(fields.EmployerFieldsComplete));
        command.Parameters.AddWithValue("$stamp", DbFlag(fields.EmployerStampPresent));
        command.Parameters.AddWithValue("$signature", DbFlag(fields.EmployerSignaturePresent));
        command.Parameters.AddWithValue("$reviewer", admin.Id);
        command.Parameters.AddWithValue("$reviewedAt", reviewedAt.ToString("o", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$valid", rejectionReason is null ? 1 : 0);
        command.Parameters.AddWithValue("$reason", (object?)rejectionReason ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", documentId);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Belgeyi siler (kayıt ve dosya). Başvuruyu silmeyle aynı kurallara tabidir: öğrenci Tamamlandı'da silemez, Admin silebilir.
    /// </summary>
    public void DeleteDocument(User user, int documentId, int? completedApplicationId = null)
    {
        if (user is null)
            throw new LoginRequiredException("Evrak silmek için giriş yapmalısınız.");
        if (completedApplicationId is not null && user.Role != UserRole.Admin)
            throw new ForbiddenAccessException("Tamamlanan belgeyi yalnızca yönetici silebilir.");

        using var connection = _database.GetConnection();
        using var transaction = connection.BeginTransaction();
        using var find = connection.CreateCommand();
        find.Transaction = transaction;
        find.CommandText = "SELECT InternshipId, FilePath FROM Documents WHERE Id = $id;";
        find.Parameters.AddWithValue("$id", documentId);

        int internshipId;
        string filePath;
        using (var row = find.ExecuteReader())
        {
            if (!row.Read())
                throw new KeyNotFoundException($"#{documentId} numaralı belge bulunamadı.");
            internshipId = row.GetInt32(0);
            filePath = row.GetString(1);
        }

        var status = _engine.ValidateDeleteOperation(connection, transaction, internshipId, user);
        if (completedApplicationId is int expectedId)
            FindCompletedDocument(connection, transaction, status, expectedId, documentId);

        DeleteDocumentRow(connection, transaction, documentId);
        InvalidateVerification(connection, transaction, internshipId);
        if (status is ApplicationStatus.Approved or ApplicationStatus.Completed)
            _engine.ReopenAfterDocumentChange(connection, transaction, internshipId, user, "Yönetici Ek-16 belgesini sildi.");
        transaction.Commit();

        RemoveStoredFile(filePath);
    }

    private static string FindCompletedDocument(SqliteConnection connection, SqliteTransaction transaction,
        ApplicationStatus status, int internshipId, int documentId)
    {
        if (status != ApplicationStatus.Completed)
            throw new InvalidOperationException("Bu işlem yalnızca tamamlanmış başvuruda yapılabilir.");
        using var latest = connection.CreateCommand();
        latest.Transaction = transaction;
        latest.CommandText = """
            SELECT Id, FilePath FROM Documents WHERE InternshipId = $id AND DocumentType = 'Ek16'
            ORDER BY Id DESC LIMIT 1;
            """;
        latest.Parameters.AddWithValue("$id", internshipId);
        using var row = latest.ExecuteReader();
        if (!row.Read() || row.GetInt32(0) != documentId)
            throw new InvalidOperationException("Son Ek-16 belgesi değişti. Sayfayı yenileyin.");
        return row.GetString(1);
    }

    private static void DeleteDocumentRow(SqliteConnection connection, SqliteTransaction transaction, int documentId)
    {
        using var delete = connection.CreateCommand();
        delete.Transaction = transaction;
        delete.CommandText = "DELETE FROM Documents WHERE Id = $id;";
        delete.Parameters.AddWithValue("$id", documentId);
        delete.ExecuteNonQuery();
    }

    private static void RemoveStoredFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The file is no longer referenced by the database.
        }
    }

    // Belge degisince onceki karsilastirma sonucu yeniden kullanilamaz.
    private static void InvalidateVerification(SqliteConnection connection, SqliteTransaction transaction, int internshipId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE Internships SET Ek16Verified = 0, Ek16VerifiedAt = NULL WHERE Id = $id;
            UPDATE Documents SET IsApproved = 0, RejectionReason = NULL,
                StudentFieldsVerified = 0, StudentFieldsVerifiedAt = NULL,
                InternshipFieldsVerified = 0, InternshipFieldsVerifiedAt = NULL,
                ContactFieldsVerified = 0, ContactFieldsVerifiedAt = NULL,
                ApplicationFieldsVerified = 0, ApplicationFieldsVerifiedAt = NULL, VerifiedFieldsJson = NULL,
                StudentApprovalPresent = NULL, AdvisorApprovalPresent = NULL, EmployerFieldsComplete = NULL,
                EmployerStampPresent = NULL, EmployerSignaturePresent = NULL, ApprovalReviewedAt = NULL,
                ApprovalReviewedByUserId = NULL WHERE InternshipId = $id;
            """;
        command.Parameters.AddWithValue("$id", internshipId);
        command.ExecuteNonQuery();
    }

    private static int GetOwnerId(SqliteConnection connection, int internshipId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT StudentId FROM Internships WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", internshipId);

        return command.ExecuteScalar() is long owner
            ? (int)owner
            : throw new KeyNotFoundException($"#{internshipId} numaralı staj başvurusu bulunamadı.");
    }
}
