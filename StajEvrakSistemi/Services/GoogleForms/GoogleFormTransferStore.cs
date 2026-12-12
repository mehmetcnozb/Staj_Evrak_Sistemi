using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using StajEvrakSistemi.Data;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services.GoogleForms;

public sealed class GoogleFormTransferStore(DatabaseManager database)
{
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
        command.Parameters.AddWithValue("$now", now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));

        return command.ExecuteScalar() is long id
            ? id : throw new InvalidOperationException("Aktarım için bu başvuruya ait bir Ek-16 belgesi gereklidir.");
    }

    public GoogleFormTransfer? Get(long id)
    {
        using var connection = database.GetConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, ApplicationId, DocumentId, OperationKey, FormKey, AnswersJson, Status,
                   AttemptCount, CreatedAt, NextAttemptAt, LastError, GoogleResponseId
            FROM GoogleFormTransfers WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);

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

    private static DateTimeOffset ReadTimestamp(SqliteDataReader reader, int ordinal) =>
        DateTimeOffset.ParseExact(reader.GetString(ordinal), "O", CultureInfo.InvariantCulture);
}
