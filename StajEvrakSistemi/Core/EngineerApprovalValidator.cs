using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Core;

public static class EngineerApprovalValidator
{
    public static bool ShouldAskGraduationDepartment(int engineerCount) => engineerCount is >= 1 and < 5;

    public static IReadOnlyList<string> GetEngineerErrors(InternshipApplication application)
    {
        ArgumentNullException.ThrowIfNull(application);
        var errors = new List<string>();

        if (application.EngineerCount < 1)
        {
            errors.Add("Isyerinde en az bir muhendis bulunmali.");
            return errors;
        }

        return errors;
    }

    // Bu uyari onayi engellemez. Arayuz bolum bilgisini sorarken kullanabilir.
    public static IReadOnlyList<string> GetEngineerWarnings(InternshipApplication application)
    {
        ArgumentNullException.ThrowIfNull(application);
        if (ShouldAskGraduationDepartment(application.EngineerCount)
            && string.IsNullOrWhiteSpace(application.EngineerGraduationDepartment))
            return new[] { "Muhendis sayisi 5'in altinda. Muhendisin mezun oldugu bolumu belirtiniz." };
        return Array.Empty<string>();
    }

    public static IReadOnlyList<string> GetDocumentApprovalErrors(DocumentApprovalFields fields, bool requireReview = true)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var errors = new List<string>();
        CheckField(fields.StudentApprovalPresent, false, "Öğrenci onay alanı");
        CheckField(fields.AdvisorApprovalPresent, false, "Staj danışmanı onay alanı");
        CheckField(fields.EmployerFieldsComplete, true, "İşveren bölümü");
        CheckField(fields.EmployerStampPresent, true, "İşveren kaşesi");
        CheckField(fields.EmployerSignaturePresent, true, "İşveren imzası");
        return errors;

        void CheckField(bool? present, bool expected, string label)
        {
            if (!present.HasValue)
            {
                if (requireReview)
                    errors.Add($"{label} henüz incelenmedi.");
            }
            else if (present.Value != expected)
                errors.Add(expected ? $"{label} eksik." : $"{label} boş olmalı.");
        }
    }
}
