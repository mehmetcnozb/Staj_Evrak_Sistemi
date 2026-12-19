using System.Globalization;
using StajEvrakSistemi.Models;
using StajEvrakSistemi.Services;

namespace StajEvrakSistemi.Web;

public sealed record Ek16ReadingReport(IReadOnlyList<Ek16ReadingField> Fields, IReadOnlyList<string> GeneralIssues)
{
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    internal static Ek16ReadingReport Create(InternshipApplication application, Student? student,
        Ek16DocumentReading documentReading, Ek16ComparisonResult comparison)
    {
        var scanned = documentReading.Fields;
        var record = comparison.MatchedRecord;
        var issues = comparison.Discrepancies.ToLookup(issue => issue.Field, issue => issue.Message);
        var readings = documentReading.Ocr?.Fields.ToLookup(reading => reading.Field);

        Ek16ReadingField Field(Ek16Field field, string label, string? read, string? form = null, string? dataset = null)
        {
            string property = field == Ek16Field.NetWorkDays ? nameof(ScannedDocumentFields.DeclaredWorkDays) : field.ToString();
            var recognized = readings?[property].FirstOrDefault();
            string? status = recognized?.Status switch
            {
                OcrFieldStatus.Read => "Okundu",
                OcrFieldStatus.Empty => "Boş",
                OcrFieldStatus.Unreadable => "Okunamadı",
                OcrFieldStatus.LowConfidence => "Düşük güvenle okundu",
                OcrFieldStatus.NotFound => "Etiket bulunamadı",
                _ => null
            };
            var hint = field is Ek16Field.FullName or Ek16Field.Department or Ek16Field.CompanyName
                ? ManualOcrReview.SimilarityHint(read ?? recognized?.Value, dataset ?? form) : null;
            return new(label, read ?? recognized?.Value, form, dataset, issues[field].Distinct().ToArray(), status, hint);
        }

        Ek16ReadingField[] fields =
        [
            Field(Ek16Field.FullName, "Ad soyad", scanned.FullName, student?.FullName, record?.FullName),
            Field(Ek16Field.StudentNumber, "Öğrenci numarası", scanned.StudentNumber,
                student?.StudentNumber, record?.StudentNumber),
            Field(Ek16Field.IdentityNumber, "Kimlik numarası", scanned.IdentityNumber,
                student?.IdentityNumber, record?.IdentityNumber),
            Field(Ek16Field.Nationality, "Uyruk", null, student is null ? null : student.IsForeign ? "Yabancı" : "T.C.",
                record?.Nationality),
            Field(Ek16Field.Department, "Bölüm", scanned.Department, application.Department, record?.Department),
            Field(Ek16Field.AcademicYear, "Öğretim yılı", scanned.AcademicYear, application.AcademicYear, record?.AcademicYear),
            Field(Ek16Field.Semester, "Yarıyıl", scanned.Semester, application.Semester),
            Field(Ek16Field.StartDate, "Staj başlangıcı", Date(scanned.StartDate), Date(application.StartDate)),
            Field(Ek16Field.EndDate, "Staj bitişi", Date(scanned.EndDate), Date(application.EndDate)),
            Field(Ek16Field.NetWorkDays, "Staj günü", Number(scanned.DeclaredWorkDays), Number(comparison.CalculatedWorkDays)),
            Field(Ek16Field.WorkDays, "Çalışma günleri", Days(scanned.WorkDays), Days(application.WorkDays)),
            Field(Ek16Field.CompanyName, "İşyeri adı", scanned.CompanyName, application.CompanyName),
            Field(Ek16Field.EngineerCount, "Mühendis sayısı", Number(scanned.EngineerCount), Number(application.EngineerCount)),
            Field(Ek16Field.Address, "İkametgâh adresi", scanned.Address, application.Address, record?.Address),
            Field(Ek16Field.Phone, "Telefon", scanned.Phone, application.Phone, record?.Phone),
            Field(Ek16Field.Email, "E-posta", scanned.Email, application.Email, record?.Email),
            Field(Ek16Field.Fax, "Faks", scanned.Fax, application.Fax),
            Field(Ek16Field.BirthDate, "Doğum tarihi", Date(scanned.BirthDate), dataset: Date(record?.BirthDate)),
            Field(Ek16Field.PreviousInternshipDays, "Önceki staj günü", Number(scanned.PreviousInternshipDays),
                dataset: Number(record?.PreviousInternshipDays)),
            Field(Ek16Field.HealthAidStatus, "Sağlık yardımı statüsü", scanned.HealthAidStatus, dataset: record?.HealthAidStatus)
        ];

        return new(fields, issues[Ek16Field.Record].Where(message => message != documentReading.Error).Distinct().ToArray());
    }

    private static string? Date(DateTime? date) =>
        date is { } value && value != default ? value.ToString("dd.MM.yyyy", Turkish) : null;

    private static string? Number(decimal? number) => number?.ToString("0.##", Turkish);

    private static string? Days(IEnumerable<DayOfWeek>? days) => days is null ? null : string.Join(", ",
        days.Select(day => Enum.IsDefined(day) ? Turkish.DateTimeFormat.GetDayName(day) : "Geçersiz gün"));
}

public sealed record Ek16ReadingField(string Label, string? ReadValue, string? ApplicationValue,
    string? DatasetValue, IReadOnlyList<string> Issues, string? OcrStatus, string? SimilarityHint = null);
