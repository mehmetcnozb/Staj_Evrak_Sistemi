using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using StajEvrakSistemi.Data;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services.GoogleForms;

public sealed class GoogleFormTransferStore(DatabaseManager database)
{
    private const string Columns = """
        Id, ApplicationId, DocumentId, OperationKey, FormKey, AnswersJson, Status,
        AttemptCount, CreatedAt, NextAttemptAt, LastError, GoogleResponseId
        """;

    private const string CurrentApprovedDocument = """
        EXISTS (
            SELECT 1 FROM Internships i JOIN Documents d ON d.InternshipId = i.Id
            WHERE i.Id = GoogleFormTransfers.ApplicationId AND i.Status = 'Completed'
                AND d.Id = GoogleFormTransfers.DocumentId AND d.IsApproved = 1 AND d.DocumentType = 'Ek16'
                AND d.Id = (SELECT MAX(latest.Id) FROM Documents latest
                    WHERE latest.InternshipId = i.Id AND latest.DocumentType = 'Ek16')
        )
        """;

    public long Enqueue(int applicationId, int documentId, GoogleFormSubmissionPayload payload, DateTimeOffset now)
    {
        using var connection = database.GetConnection();
        using var transaction = connection.BeginTransaction();
        long id = Enqueue(connection, transaction, applicationId, documentId, payload, now);
        transaction.Commit();
        return id;
    }

    // Durum değişikliği ve aktarım kaydı gerektiğinde aynı SQLite işlemine yazılır.
    internal long Enqueue(SqliteConnection connection, SqliteTransaction transaction, int applicationId,
        int documentId, GoogleFormSubmissionPayload payload, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (string.IsNullOrWhiteSpace(payload.FormKey) || payload.Answers is not { Count: > 0 }
            || payload.Answers.Any(answer => answer is null || string.IsNullOrWhiteSpace(answer.QuestionId)
                || string.IsNullOrWhiteSpace(answer.Value))
            || payload.Answers.Select(answer => answer.QuestionId.Trim()).Distinct(StringComparer.Ordinal).Count() != payload.Answers.Count)
            throw new ArgumentException("Hedef form ve benzersiz, dolu yanıtlar gereklidir.", nameof(payload));

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO GoogleFormTransfers (ApplicationId, DocumentId, FormKey, OperationKey, AnswersJson, CreatedAt, NextAttemptAt)
            SELECT $applicationId, $documentId, $formKey, $operationKey, $answers, $now, $now
            FROM Documents
            WHERE Id = $documentId AND InternshipId = $applicationId AND DocumentType = 'Ek16'
            ON CONFLICT (ApplicationId, DocumentId, FormKey) DO NOTHING;

            SELECT Id FROM GoogleFormTransfers
            WHERE ApplicationId = $applicationId AND DocumentId = $documentId AND FormKey = $formKey;
            """;
        command.Parameters.AddWithValue("$applicationId", applicationId);
        command.Parameters.AddWithValue("$documentId", documentId);
        command.Parameters.AddWithValue("$formKey", payload.FormKey.Trim());
        command.Parameters.AddWithValue("$operationKey", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$answers", JsonSerializer.Serialize(payload.Answers));
        command.Parameters.AddWithValue("$now", Timestamp(now));

        return command.ExecuteScalar() is long id
            ? id : throw new InvalidOperationException("Aktarım için bu başvuruya ait bir Ek-16 belgesi gereklidir.");
    }

    public GoogleFormTransfer? Get(long id)
    {
        using var connection = database.GetConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM GoogleFormTransfers WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id);

        return ReadTransfer(command);
    }

    public GoogleFormTransferSummary? GetSummary(int applicationId, int documentId)
    {
        using var connection = database.GetConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Status, AttemptCount, NextAttemptAt, LastError FROM GoogleFormTransfers
            WHERE ApplicationId = $application AND DocumentId = $document ORDER BY Id DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$application", applicationId);
        command.Parameters.AddWithValue("$document", documentId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new GoogleFormTransferSummary(reader.GetInt64(0),
            Enum.Parse<GoogleFormTransferStatus>(reader.GetString(1)), reader.GetInt32(2),
            reader.IsDBNull(3) ? null : ReadTimestamp(reader, 3), reader.IsDBNull(4) ? null : reader.GetString(4)) : null;
    }

    internal bool HasTransfer(SqliteConnection connection, SqliteTransaction transaction, int applicationId, int documentId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT EXISTS (SELECT 1 FROM GoogleFormTransfers WHERE ApplicationId = $application AND DocumentId = $document);
            """;
        command.Parameters.AddWithValue("$application", applicationId);
        command.Parameters.AddWithValue("$document", documentId);
        return command.ExecuteScalar() is 1L;
    }

    internal bool RetryFailed(SqliteConnection connection, SqliteTransaction transaction, int applicationId,
        long transferId, GoogleFormSubmissionPayload payload, DateTimeOffset now)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            UPDATE GoogleFormTransfers SET Status = 'Pending', NextAttemptAt = $now, LastError = NULL, AnswersJson = $answers
            WHERE Id = $id AND ApplicationId = $application AND FormKey = $formKey
                AND Status = 'Failed' AND {CurrentApprovedDocument};
            """;
        command.Parameters.AddWithValue("$application", applicationId);
        command.Parameters.AddWithValue("$id", transferId);
        command.Parameters.AddWithValue("$now", Timestamp(now));
        command.Parameters.AddWithValue("$formKey", payload.FormKey);
        command.Parameters.AddWithValue("$answers", JsonSerializer.Serialize(payload.Answers));
        return command.ExecuteNonQuery() == 1;
    }

    internal void CancelForReopen(SqliteConnection connection, SqliteTransaction transaction, int applicationId, DateTimeOffset now)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT EXISTS (SELECT 1 FROM GoogleFormTransfers
                WHERE ApplicationId = $application AND Status = 'Processing' AND NextAttemptAt > $now);
            """;
        command.Parameters.AddWithValue("$application", applicationId);
        command.Parameters.AddWithValue("$now", Timestamp(now));
        if (command.ExecuteScalar() is 1L)
            throw new InvalidOperationException("Google Form aktarımı sürüyor. Belgeyi değiştirmeden önce gönderimin bitmesini bekleyin.");

        command.CommandText = """
            UPDATE GoogleFormTransfers SET Status = 'Failed', NextAttemptAt = NULL,
                LastError = 'Başvuru yeniden incelemeye açıldığı için aktarım iptal edildi.'
            WHERE ApplicationId = $application AND Status IN ('Pending', 'Processing');
            """;
        command.ExecuteNonQuery();
    }

    internal GoogleFormTransfer? ClaimNext(DateTimeOffset now, TimeSpan lease)
    {
        using var connection = database.GetConnection();
        using var command = connection.CreateCommand();
        // UPDATE tek bir işçiye hak verir. NextAttemptAt, Processing durumunda bu hakkın süresidir.
        command.CommandText = $"""
            UPDATE GoogleFormTransfers
            SET Status = 'Processing', AttemptCount = AttemptCount + 1, NextAttemptAt = $leaseUntil
            WHERE Id = (SELECT Id FROM GoogleFormTransfers
                WHERE Status IN ('Pending', 'Processing') AND NextAttemptAt <= $now AND {CurrentApprovedDocument}
                ORDER BY NextAttemptAt, Id LIMIT 1)
            RETURNING {Columns};
            """;
        command.Parameters.AddWithValue("$now", Timestamp(now));
        command.Parameters.AddWithValue("$leaseUntil", Timestamp(now.Add(lease)));
        return ReadTransfer(command);
    }

    internal void FinishAttempt(GoogleFormTransfer transfer, GoogleFormSendResult result, DateTimeOffset? retryAt)
    {
        using var connection = database.GetConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE GoogleFormTransfers SET Status = $status, NextAttemptAt = $retryAt,
                LastError = $error, GoogleResponseId = $response
            WHERE Id = $id AND Status = 'Processing' AND AttemptCount = $attempt;
            """;
        var status = result.ResponseId is not null ? GoogleFormTransferStatus.Succeeded
            : retryAt is not null ? GoogleFormTransferStatus.Pending : GoogleFormTransferStatus.Failed;
        command.Parameters.AddWithValue("$status", status.ToString());
        command.Parameters.AddWithValue("$retryAt", retryAt is { } at ? Timestamp(at) : DBNull.Value);
        command.Parameters.AddWithValue("$error", (object?)result.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("$response", (object?)result.ResponseId ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", transfer.Id);
        command.Parameters.AddWithValue("$attempt", transfer.AttemptCount);
        command.ExecuteNonQuery();
    }

    private static GoogleFormTransfer? ReadTransfer(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        var answers = JsonSerializer.Deserialize<GoogleFormAnswer[]>(reader.GetString(5))
            ?? throw new InvalidDataException("Google Form yanıt kaydı okunamadı.");

        return new GoogleFormTransfer(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetString(3),
            new GoogleFormSubmissionPayload(reader.GetString(4), Array.AsReadOnly(answers)),
            Enum.Parse<GoogleFormTransferStatus>(reader.GetString(6)), reader.GetInt32(7),
            ReadTimestamp(reader, 8), reader.IsDBNull(9) ? null : ReadTimestamp(reader, 9),
            reader.IsDBNull(10) ? null : reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetString(11));
    }

    private static string Timestamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ReadTimestamp(SqliteDataReader reader, int ordinal) =>
        DateTimeOffset.ParseExact(reader.GetString(ordinal), "O", CultureInfo.InvariantCulture);
}
