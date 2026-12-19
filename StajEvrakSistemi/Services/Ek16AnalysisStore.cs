using System.Text.Json;
using StajEvrakSistemi.Data;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services;

// Yeni yüklemenin kendi Documents satırı, sonuç yazılana kadar analiz kuyruğundadır.
public sealed class Ek16AnalysisStore(DatabaseManager database)
{
    internal Ek16Document? ClaimNext(long now, long leaseUntil)
    {
        using var connection = database.GetConnection();
        using var command = connection.CreateCommand();
        // Yarım kalan analiz süre dolunca tekrar alınabilir. Okuma sırasında SQLite kilidi tutulmaz.
        command.CommandText = """
            UPDATE Documents SET AnalysisLeaseUntil = $until
            WHERE Id = (
                SELECT Id FROM Documents
                WHERE DocumentType = 'Ek16' AND AnalysisJson IS NULL
                    AND (AnalysisLeaseUntil IS NULL OR AnalysisLeaseUntil <= $now)
                ORDER BY Id LIMIT 1
            )
            RETURNING Id, InternshipId, FilePath;
            """;
        command.Parameters.AddWithValue("$now", now);
        command.Parameters.AddWithValue("$until", leaseUntil);
        using var row = command.ExecuteReader();
        return row.Read() ? new Ek16Document(row.GetInt32(1), row.GetString(2)) { Id = row.GetInt32(0) } : null;
    }

    internal void Save(Ek16DocumentReading reading, long leaseUntil)
    {
        using var connection = database.GetConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Documents SET AnalysisJson = $result, AnalysisLeaseUntil = NULL
            WHERE Id = $id AND AnalysisJson IS NULL AND AnalysisLeaseUntil = $until;
            """;
        command.Parameters.AddWithValue("$result", JsonSerializer.Serialize(reading));
        command.Parameters.AddWithValue("$id", reading.DocumentId);
        command.Parameters.AddWithValue("$until", leaseUntil);
        command.ExecuteNonQuery();
    }

    internal Ek16DocumentReading? GetResult(int documentId)
    {
        using var connection = database.GetConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT AnalysisJson FROM Documents WHERE Id = $id AND DocumentType = 'Ek16';";
        command.Parameters.AddWithValue("$id", documentId);
        return command.ExecuteScalar() is string json ? ParseResult(documentId, json) : null;
    }

    internal IReadOnlyList<OcrFieldCorrection> GetCorrections(int documentId)
    {
        using var connection = database.GetConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT OcrCorrectionsJson FROM Documents WHERE Id = $id AND DocumentType = 'Ek16';";
        command.Parameters.AddWithValue("$id", documentId);
        return ManualOcrReview.Parse(command.ExecuteScalar() as string);
    }

    internal static Ek16DocumentReading ParseResult(int documentId, string json)
    {
        var reading = JsonSerializer.Deserialize<Ek16DocumentReading>(json);
        if (reading?.DocumentId != documentId || reading.Ocr is { } ocr && ocr.DocumentId != documentId)
            return new(documentId, Ek16TextParser.Empty, "Analiz sonucu bu Ek-16 belgesine ait değil.");
        return reading;
    }
}
