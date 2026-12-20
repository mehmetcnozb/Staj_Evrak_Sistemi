using System.Globalization;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Core;

public static class ApplicationDocumentValidator
{
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    public static IReadOnlyList<Ek16Discrepancy> GetApplicationErrors(InternshipApplication application)
    {
        ArgumentNullException.ThrowIfNull(application);
        var errors = new List<Ek16Discrepancy>();
        if (InternshipDateValidator.NormalizeSemester(application.Semester) is null)
            errors.Add(new(Ek16Field.Semester, application.Semester, null, "Başvurunun yarıyıl bilgisi bulunmalı."));
        if (string.IsNullOrWhiteSpace(application.CompanyName))
            errors.Add(new(Ek16Field.CompanyName, application.CompanyName, null, "Başvuruda işyeri adı bulunmalı."));
        foreach (string error in EngineerApprovalValidator.GetEngineerErrors(application))
            errors.Add(new(Ek16Field.EngineerCount, Number(application.EngineerCount), null, error));
        return errors;
    }

    public static IReadOnlyList<Ek16Discrepancy> Compare(InternshipApplication application, ScannedDocumentFields scanned)
    {
        ArgumentNullException.ThrowIfNull(scanned);
        var errors = GetApplicationErrors(application).ToList();
        string? formSemester = InternshipDateValidator.NormalizeSemester(application.Semester);
        string? documentSemester = InternshipDateValidator.NormalizeSemester(scanned.Semester);
        // Resmi Ek-16 yalnızca öğretim yılı içerebilir; ayrı yarıyıl kutusu zorunlu değildir.
        if (documentSemester is not null && formSemester is not null && !string.Equals(formSemester, documentSemester, StringComparison.OrdinalIgnoreCase))
            errors.Add(new(Ek16Field.Semester, formSemester, documentSemester, "Form ve belgedeki yarıyıl uyuşmuyor."));

        if (string.IsNullOrWhiteSpace(scanned.CompanyName))
            errors.Add(new(Ek16Field.CompanyName, application.CompanyName, null, "İşyeri adı belgeden okunamadı."));
        else if (!string.IsNullOrWhiteSpace(application.CompanyName)
            && NormalizeName(application.CompanyName) != NormalizeName(scanned.CompanyName))
            errors.Add(new(Ek16Field.CompanyName, application.CompanyName, scanned.CompanyName,
                "Form ve belgedeki işyeri adı uyuşmuyor."));

        if (scanned.EngineerCount is not int count)
            errors.Add(new(Ek16Field.EngineerCount, Number(application.EngineerCount), null,
                "Mühendis sayısı Ek-16 belgesinde eksik."));
        else if (count < 1)
            errors.Add(new(Ek16Field.EngineerCount, Number(application.EngineerCount), Number(count),
                "Belgedeki mühendis sayısı en az bir olmalı."));
        else if (count != application.EngineerCount)
            errors.Add(new(Ek16Field.EngineerCount, Number(application.EngineerCount), Number(count),
                "Form ve belgedeki mühendis sayısı uyuşmuyor."));
        return errors;
    }

    // Word/PDF kısa çizgiyi uzun çizgiye (–, —) çevirebilir: "Kocaeli Üniversitesi – Aseda Lab".
    private static string NormalizeName(string value) =>
        string.Join(' ', System.Text.RegularExpressions.Regex.Replace(value, "[‐-―−]", "-")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpper(Turkish);

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
