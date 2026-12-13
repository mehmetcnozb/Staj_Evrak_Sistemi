using System.Text.Json;
using Microsoft.Data.Sqlite;
using StajEvrakSistemi.Core;
using StajEvrakSistemi.Data;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services.GoogleForms;

public sealed class GoogleFormCompletion(DatabaseManager database, GoogleFormMapper mapper,
    GoogleFormTransferStore transfers, Ek16MatcherService matcher, Ek16DocumentReader documentReader)
{
    public string? GetMappingError(string? url) => !mapper.IsConfigured
        ? "Google Form hedefi ve soru eşleştirmeleri henüz tanımlanmamış."
        : !mapper.IsRegisteredResponseUrl(url) ? "Başvurudaki Google Form bağlantısı etkin hedefe ait değil." : null;

    public bool QueueFromReport(User admin, int applicationId, long? transferId, DateTimeOffset now)
    {
        if (admin.Role != UserRole.Admin || !admin.HasPermission(Permission.ApproveInternship))
            throw new ForbiddenAccessException("Google Form aktarımını yalnızca yönetici başlatabilir.");
        using var connection = database.GetConnection();
        using var transaction = connection.BeginTransaction();
        UserGuard.EnsureUserInDatabase(connection, transaction, admin);
        var source = ReadApprovedDocument(connection, transaction, applicationId);
        if (transferId is null && transfers.HasTransfer(connection, transaction, applicationId, source.Document.Id))
            return false;

        var payload = MapApprovedDocument(connection, transaction, admin, source);
        if (transferId is long id)
        {
            if (!transfers.RetryFailed(connection, transaction, applicationId, id, payload, now))
                return false;
        }
        else
        {
            transfers.Enqueue(connection, transaction, applicationId, source.Document.Id, payload, now);
        }
        transaction.Commit();
        return true;
    }

    internal void CancelForReopen(SqliteConnection connection, SqliteTransaction transaction, int applicationId, DateTime utcNow) =>
        transfers.CancelForReopen(connection, transaction, applicationId, AsUtcOffset(utcNow));

    internal void Enqueue(SqliteConnection connection, SqliteTransaction transaction, User admin,
        int applicationId, int documentId, DateTime utcNow)
    {
        if (!mapper.IsConfigured)
            return;
        var source = ReadApprovedDocument(connection, transaction, applicationId);
        if (source.Document.Id != documentId)
            throw new InvalidOperationException("Google Form aktarımı için son onaylı Ek-16 bulunamadı.");
        if (string.IsNullOrWhiteSpace(source.Url))
            return;

        var payload = MapApprovedDocument(connection, transaction, admin, source);
        transfers.Enqueue(connection, transaction, applicationId, documentId, payload, AsUtcOffset(utcNow));
    }

    private static ApprovedDocument ReadApprovedDocument(SqliteConnection connection, SqliteTransaction transaction, int applicationId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT i.GoogleFormUrl, i.NetWorkDays, d.VerifiedFieldsJson, d.Id, d.FilePath,
                   d.StudentApprovalPresent, d.AdvisorApprovalPresent, d.EmployerFieldsComplete,
                   d.EmployerStampPresent, d.EmployerSignaturePresent
            FROM Internships i JOIN Documents d ON d.Id = (
                SELECT Id FROM Documents WHERE InternshipId = i.Id AND DocumentType = 'Ek16' ORDER BY Id DESC LIMIT 1
            )
            WHERE i.Id = $application AND i.Status = 'Completed' AND d.IsApproved = 1;
            """;
        command.Parameters.AddWithValue("$application", applicationId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("Google Form aktarımı için tamamlanmış başvurunun son onaylı Ek-16 belgesi gereklidir.");

        bool? Flag(int column) => reader.IsDBNull(column) ? null : reader.GetBoolean(column);
        var document = new Ek16Document(applicationId, reader.GetString(4))
        {
            Id = reader.GetInt32(3),
            ApprovalFields = new DocumentApprovalFields(Flag(5), Flag(6), Flag(7), Flag(8), Flag(9))
        };
        return new ApprovedDocument(document, reader.IsDBNull(0) ? null : reader.GetString(0),
            (decimal)reader.GetDouble(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private GoogleFormSubmissionPayload MapApprovedDocument(SqliteConnection connection, SqliteTransaction transaction,
        User admin, ApprovedDocument source)
    {
        if (string.IsNullOrWhiteSpace(source.Url))
            throw new InvalidOperationException("Başvuruda Google Form bağlantısı yok.");
        if (GetMappingError(source.Url) is { } error)
            throw new InvalidOperationException(error);

        // Eski onaylarda alan kopyası yoksa belgeyi mevcut kurallarla yeniden doğrula.
        if (source.FieldsJson is null)
        {
            var (scanned, readError) = documentReader.Read(source.Document);
            matcher.RefreshCompletedReview(connection, transaction, admin, source.Document, scanned, readError);
            source = ReadApprovedDocument(connection, transaction, source.Document.InternshipId);
        }
        var fields = source.FieldsJson is null ? null : JsonSerializer.Deserialize<ScannedDocumentFields>(source.FieldsJson);
        if (fields is null)
            throw new InvalidOperationException("Son onaylı Ek-16 mevcut bilgilerle doğrulanamadı. Form aktarımı başlatılmadı.");
        var result = mapper.Map(source.Url, fields, source.NetWorkDays);
        return result.Payload ?? throw new InvalidOperationException(string.Join(" ", result.Errors));
    }

    private sealed record ApprovedDocument(Ek16Document Document, string? Url, decimal NetWorkDays, string? FieldsJson);

    private static DateTimeOffset AsUtcOffset(DateTime value) =>
        new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
