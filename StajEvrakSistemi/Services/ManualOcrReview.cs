using System.Text.Json;
using StajEvrakSistemi.Core;
using StajEvrakSistemi.Models;
using StajEvrakSistemi.Services.Ocr;

namespace StajEvrakSistemi.Services;

// Ham OCR sonucu değişmez. Yöneticinin belgeden bizzat okuduğu değerler ayrı saklanır.
public sealed record OcrFieldCorrection(string Field, string Value, int ReviewedBy, DateTime ReviewedAt);

internal static class ManualOcrReview
{
    private static readonly HashSet<string> Supported = new(StringComparer.Ordinal)
    {
        nameof(ScannedDocumentFields.FullName), nameof(ScannedDocumentFields.Department),
        nameof(ScannedDocumentFields.CompanyName), nameof(ScannedDocumentFields.Address),
        nameof(ScannedDocumentFields.AcademicYear), nameof(ScannedDocumentFields.BirthDate),
        nameof(ScannedDocumentFields.IdentityNumber), nameof(ScannedDocumentFields.StudentNumber),
        nameof(ScannedDocumentFields.Email), nameof(ScannedDocumentFields.Phone), "EmailAndPhone"
    };

    internal static bool CanCorrect(Ek16FieldReading field) => Supported.Contains(field.Field)
        && field.Page >= 0 && field.Region is { Width: > 0, Height: > 0 }
        && (field.Status == OcrFieldStatus.Unreadable
            || field.Status is OcrFieldStatus.Read or OcrFieldStatus.LowConfidence && !string.IsNullOrWhiteSpace(field.Value));

    internal static IReadOnlyList<OcrFieldCorrection> Parse(string? json) =>
        json is null ? [] : JsonSerializer.Deserialize<OcrFieldCorrection[]>(json) ?? [];

    internal static IReadOnlyList<OcrFieldCorrection> Create(
        Ek16DocumentReading reading, IReadOnlyDictionary<string, string?> submitted,
        IReadOnlyList<OcrFieldCorrection> previous, int adminId, DateTime now)
    {
        if (submitted.Count > Supported.Count)
            throw new InvalidOperationException("Geçersiz OCR inceleme alanı.");
        var corrections = new List<OcrFieldCorrection>();
        foreach (var (field, input) in submitted)
        {
            if (string.IsNullOrWhiteSpace(input))
                continue;
            var candidate = reading.Ocr?.Fields.SingleOrDefault(f => f.Field == field);
            if (candidate is null || !CanCorrect(candidate))
                throw new InvalidOperationException("Boş, bulunamayan veya desteklenmeyen alan elle doğrulanamaz.");
            string value = input.Trim();
            if (value.Length > 500 || value.Any(char.IsControl))
                throw new InvalidOperationException("Belgeden okunan değer geçersiz.");
            corrections.Add(previous.FirstOrDefault(item => item.Field == field && item.Value == value)
                ?? new(field, value, adminId, now));
        }
        // Biçim ve alan uygunluğunu kaydetmeden önce doğrula.
        Apply(reading, corrections);
        return corrections;
    }

    internal static Ek16DocumentReading Apply(Ek16DocumentReading reading, IReadOnlyList<OcrFieldCorrection> corrections)
    {
        if (corrections.Count == 0)
            return reading;
        var ocr = reading.Ocr ?? throw new InvalidOperationException("OCR analizi bulunamadı.");
        var fields = reading.Fields;
        var raw = ocr.Fields.ToArray();
        foreach (var correction in corrections)
        {
            int index = Array.FindIndex(raw, field => field.Field == correction.Field);
            if (index < 0 || !CanCorrect(raw[index]))
                throw new InvalidOperationException("OCR düzeltmesi bu belgeye uygulanamaz.");
            var field = raw[index];
            string value = correction.Value;
            var parsed = Ek16TextParser.Parse($"{Ek16TextParser.CanonicalLabel(field.Field)}: {value}");
            // Gerçekte okunmuş değer yeniden tüm başvuru/veri seti kurallarından geçer.
            fields = field.Field switch
            {
                nameof(ScannedDocumentFields.FullName) when parsed.FullName is not null => fields with { FullName = parsed.FullName },
                nameof(ScannedDocumentFields.Department) when parsed.Department is not null => fields with { Department = parsed.Department },
                nameof(ScannedDocumentFields.CompanyName) when parsed.CompanyName is not null => fields with { CompanyName = parsed.CompanyName },
                nameof(ScannedDocumentFields.Address) when parsed.Address is not null => fields with { Address = parsed.Address },
                nameof(ScannedDocumentFields.AcademicYear) when InternshipDateValidator.IsAcademicYearValid(parsed.AcademicYear)
                    => fields with { AcademicYear = parsed.AcademicYear, Semester = fields.Semester ?? parsed.Semester },
                nameof(ScannedDocumentFields.BirthDate) when parsed.BirthDate.HasValue => fields with { BirthDate = parsed.BirthDate },
                nameof(ScannedDocumentFields.IdentityNumber) when parsed.IdentityNumber is not null => fields with { IdentityNumber = parsed.IdentityNumber },
                nameof(ScannedDocumentFields.StudentNumber) when parsed.StudentNumber is not null => fields with { StudentNumber = parsed.StudentNumber },
                nameof(ScannedDocumentFields.Email) when FormatValidator.IsValidEmail(parsed.Email) => fields with { Email = parsed.Email },
                nameof(ScannedDocumentFields.Phone) when FormatValidator.IsValidTurkishPhone(parsed.Phone) => fields with { Phone = parsed.Phone },
                // Ortak kutuda yalnızca e-posta yazılmışsa eksik telefonu ekleyerek geçilemez.
                "EmailAndPhone" when FormatValidator.IsValidEmail(parsed.Email) => CorrectContact(fields, field, parsed),
                _ => throw new InvalidOperationException($"{field.Label} için geçerli bir belge değeri girin.")
            };
            raw[index] = field with { Value = value, Status = OcrFieldStatus.Read };
        }
        return new Ek16DocumentReading(ocr with { Fields = raw, ScannedFields = fields }, reading.Error);
    }

    private static ScannedDocumentFields CorrectContact(ScannedDocumentFields fields, Ek16FieldReading field, ScannedDocumentFields parsed)
    {
        var original = Ek16TextParser.Parse($"{Ek16TextParser.CanonicalLabel(field.Field)}: {field.Value}");
        if (parsed.Phone is not null && original.Phone is null)
            throw new InvalidOperationException("Ortak kutuda okunmuş telefon yok. Telefon eksikliği elle geçilemez; belge tekrar yüklenmeli.");
        if (parsed.Phone is not null && !FormatValidator.IsValidTurkishPhone(parsed.Phone))
            throw new InvalidOperationException("Telefon biçimi geçersiz.");
        return fields with { Email = parsed.Email, Phone = parsed.Phone };
    }

    // Benzerlik sadece yöneticiye ipucu verir; doğrulama koşulları değişmez.
    internal static string? SimilarityHint(string? actual, string? expected)
    {
        if (string.IsNullOrWhiteSpace(actual) || string.IsNullOrWhiteSpace(expected))
            return null;
        string a = Ek16TextParser.Key(actual), b = Ek16TextParser.Key(expected);
        int length = Math.Max(a.Length, b.Length);
        int tolerance = length / 4;
        return length >= 5 && a != b && Ek16OcrReader.Levenshtein(a, b, tolerance) <= tolerance
            ? "Yakın metin: OCR hatası olabilir; belgeyi gözle kontrol edin." : null;
    }
}
