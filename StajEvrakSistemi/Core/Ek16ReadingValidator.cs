using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Core;

internal static class Ek16ReadingValidator
{
    public static IEnumerable<Ek16Discrepancy> GetIssues(Ek16DocumentReading reading)
    {
        if (reading.Error is { } error)
            yield return new(Ek16Field.Record, null, null, error);

        if (reading.Ocr is not { } ocr)
            yield break;

        foreach (var field in ocr.Fields)
        {
            // Bulunamayan bir etiket boş alan değildir. Zorunlu değerleri form karşılaştırması da denetler.
            if (field.Status == OcrFieldStatus.NotFound)
            {
                if (field.Field == nameof(ScannedDocumentFields.EngineerCount) && reading.Fields.EngineerCount is null)
                    yield return new(Ek16Field.EngineerCount, null, null, "Mühendis sayısı belgeden okunamadı.");
                continue;
            }
            if (field.Status == OcrFieldStatus.Read
                || field.Status == OcrFieldStatus.Empty && CanBeEmpty(field.Field, reading.Fields))
                continue;

            var key = field.Field switch
            {
                nameof(ScannedDocumentFields.DeclaredWorkDays) => Ek16Field.NetWorkDays,
                "FirstName" or "LastName" => Ek16Field.FullName,
                "InternshipDates" => Ek16Field.StartDate,
                _ => Enum.TryParse<Ek16Field>(field.Field, out var name) ? name : Ek16Field.Record
            };
            string label = string.IsNullOrWhiteSpace(field.Label) ? field.Field : field.Label;
            string message = field.Status switch
            {
                OcrFieldStatus.Empty => $"{label} alanı boş.",
                OcrFieldStatus.LowConfidence => $"{label} alanı güvenle okunamadı.",
                _ => $"{label} alanı okunamadı."
            };
            yield return new(key, null, field.Value, message);
        }

        // Belirsiz bölgeler yönetici incelemesine kalır. Kesin eksikler elle geçersiz kılınamaz.
        foreach (string issue in EngineerApprovalValidator.GetDocumentApprovalErrors(
            ocr.SuggestApprovalFields(), requireReview: false))
            yield return new(Ek16Field.Record, null, null, issue);
    }

    // Haftalık günler formdan alınabilir. Ad ve tarih bilgileri farklı şablonlarda tek veya ayrı kutulardadır.
    private static bool CanBeEmpty(string field, ScannedDocumentFields scanned) => field switch
    {
        nameof(ScannedDocumentFields.Fax) or nameof(ScannedDocumentFields.WorkDays)
            or nameof(ScannedDocumentFields.Semester) => true,
        "FirstName" or "LastName" => !string.IsNullOrWhiteSpace(scanned.FullName),
        "InternshipDates" => scanned.StartDate.HasValue && scanned.EndDate.HasValue,
        _ => false
    };
}
