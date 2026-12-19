using System.Globalization;
using System.Text.Json;
using StajEvrakSistemi.Core;
using StajEvrakSistemi.Data;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services;

public sealed class Ek17ExportService(DatabaseManager database)
{
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    public byte[]? CreateWorkbook(User admin, IReadOnlySet<int> applicationIds)
    {
        if (!admin.HasPermission(Permission.ViewAllInternships))
            throw new ForbiddenAccessException("Ek-17 dosyasını yalnızca yönetici oluşturabilir.");
        if (applicationIds.Count == 0)
            return null;

        using var connection = database.GetConnection();
        UserGuard.EnsureUserInDatabase(connection, null, admin);
        using var command = connection.CreateCommand();
        var parameters = new List<string>(applicationIds.Count);
        foreach (int id in applicationIds)
        {
            string parameter = $"$application{parameters.Count}";
            parameters.Add(parameter);
            command.Parameters.AddWithValue(parameter, id);
        }

        command.CommandText = $"""
            SELECT u.FullName, u.IdentityNumber, u.IsForeign, i.Department, i.AcademicYear, i.Semester,
                   i.StartDate, i.EndDate, i.NetWorkDays, i.CompanyName,
                   r.Nationality, r.BirthDate, r.HealthAidStatus, d.VerifiedFieldsJson, u.BirthDate
            FROM Internships i
            JOIN Users u ON u.Id = i.StudentId AND u.Role = 'Student'
            LEFT JOIN OfficialStudentRecords r ON r.StudentNumber = u.StudentNumber
                AND r.IdentityNumber = u.IdentityNumber AND r.AcademicYear = i.AcademicYear
            LEFT JOIN Documents d ON d.Id = (
                SELECT Id FROM Documents WHERE InternshipId = i.Id AND DocumentType = 'Ek16' ORDER BY Id DESC LIMIT 1
            ) AND d.IsApproved = 1
            WHERE i.Status = 'Completed' AND i.Id IN ({string.Join(", ", parameters)})
            ORDER BY i.Id DESC;
            """;

        var entries = new List<Ek17Entry>(applicationIds.Count);
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
                var verified = Text(13) is { } json ? JsonSerializer.Deserialize<ScannedDocumentFields>(json) : null;
                entries.Add(new Ek17Entry(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2) ? Text(10) : null,
                    verified?.BirthDate ?? ReadBirthDate(Text(11)) ?? ReadBirthDate(Text(14)),
                    HealthAidCode(verified?.HealthAidStatus) ?? HealthAidCode(Text(12)),
                    Text(3), reader.GetString(4), Text(5), ReadDate(reader.GetString(6)), ReadDate(reader.GetString(7)),
                    reader.GetDecimal(8), reader.GetString(9), verified?.Abroad));
            }
        }

        // Seçimde durumu değişen veya silinen bir başvuru varsa kısmi dosya üretme.
        return entries.Count == applicationIds.Count ? Ek17Workbook.Create(entries) : null;
    }

    private static DateTime ReadDate(string value) => DateTime.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateTime? ReadBirthDate(string? value) => DateTime.TryParseExact(value, "yyyy-MM-dd",
        CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static string? HealthAidCode(string? value)
    {
        string? status = value?.Trim().TrimEnd('.').Replace('’', '\'').ToLower(Turkish);
        return status switch
        {
            "1" or "genel sağlık sigortası" or "genel sağlık sigortası kapsamındayım" => "1",
            "2" or "aile üzerinden" or "anne-baba üzerinden sağlık yardımı almaktayım" => "2",
            "3" or "sosyal sigortalar kurumu" or "sosyal sigortalar kurumu'na tabi olarak çalıştığımdan kendi sağlık yardımım var" => "3",
            "4" or "bağ-kur" or "bağ-kur'a tabi olarak çalıştığımdan kendi sağlık yardımım var" => "4",
            "5" or "emekli sandığı" or "emekli sandığı'na tabi olarak çalıştığımdan kendi sağlık yardımım var" => "5",
            "6" or "sosyal güvencem yok" or "herhangi bir sosyal güvencem olmadığından sağlık yardımı alamıyorum" => "6",
            _ => null
        };
    }
}
