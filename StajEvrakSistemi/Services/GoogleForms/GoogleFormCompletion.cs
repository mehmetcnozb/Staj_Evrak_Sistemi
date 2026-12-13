using System.Text.Json;
using Microsoft.Data.Sqlite;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services.GoogleForms;

public sealed class GoogleFormCompletion(GoogleFormMapper mapper, GoogleFormTransferStore transfers)
{
    internal void CancelForReopen(SqliteConnection connection, SqliteTransaction transaction, int applicationId, DateTime utcNow) =>
        transfers.CancelForReopen(connection, transaction, applicationId, AsUtcOffset(utcNow));

    internal void Enqueue(SqliteConnection connection, SqliteTransaction transaction, int applicationId, int documentId, DateTime utcNow)
    {
        if (!mapper.IsConfigured)
            return;

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT i.GoogleFormUrl, i.NetWorkDays, d.VerifiedFieldsJson
            FROM Internships i JOIN Documents d ON d.InternshipId = i.Id
            WHERE i.Id = $application AND d.Id = $document AND d.IsApproved = 1;
            """;
        command.Parameters.AddWithValue("$application", applicationId);
        command.Parameters.AddWithValue("$document", documentId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("Google Form aktarımı için onaylı Ek-16 bulunamadı.");
        string? url = reader.IsDBNull(0) ? null : reader.GetString(0);
        if (string.IsNullOrWhiteSpace(url))
            return;
        decimal netWorkDays = (decimal)reader.GetDouble(1);
        string? fieldsJson = reader.IsDBNull(2) ? null : reader.GetString(2);
        reader.Close();

        var fields = fieldsJson is null ? null : JsonSerializer.Deserialize<ScannedDocumentFields>(fieldsJson);
        if (fields is null)
            throw new InvalidOperationException("Google Form aktarımı için son Ek-16 incelemesinin doğrulanmış alanları kaydedilmeli.");
        var result = mapper.Map(url, fields, netWorkDays);
        if (result.Payload is null)
            throw new InvalidOperationException(string.Join(" ", result.Errors));

        transfers.Enqueue(connection, transaction, applicationId, documentId, result.Payload, AsUtcOffset(utcNow));
    }

    private static DateTimeOffset AsUtcOffset(DateTime value) =>
        new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
