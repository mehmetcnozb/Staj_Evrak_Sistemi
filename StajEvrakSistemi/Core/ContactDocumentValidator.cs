using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Core;

public static class ContactDocumentValidator
{
    public static IReadOnlyList<Ek16Discrepancy> GetApplicationErrors(InternshipApplication application)
    {
        ArgumentNullException.ThrowIfNull(application);
        var errors = new List<Ek16Discrepancy>();
        CheckFormat(errors, Ek16Field.Address, application.Address, "Basvurudaki", isApplication: true);
        CheckFormat(errors, Ek16Field.Phone, application.Phone, "Basvurudaki", isApplication: true);
        CheckFormat(errors, Ek16Field.Email, application.Email, "Basvurudaki", isApplication: true);
        return errors;
    }

    public static IReadOnlyList<Ek16Discrepancy> Compare(InternshipApplication application, ScannedDocumentFields scanned)
    {
        ArgumentNullException.ThrowIfNull(scanned);
        var errors = GetApplicationErrors(application).ToList();
        foreach (var (field, form, document) in new[]
        {
            (Ek16Field.Address, application.Address, scanned.Address),
            (Ek16Field.Phone, application.Phone, scanned.Phone),
            (Ek16Field.Email, application.Email, scanned.Email),
            (Ek16Field.Fax, application.Fax, scanned.Fax)
        })
        {
            if (field == Ek16Field.Fax && (string.IsNullOrWhiteSpace(form) || string.IsNullOrWhiteSpace(document)))
                continue;
            if (field == Ek16Field.Address)
            {
                // Kağıt formdaki adres serbest yazılabilir; gerçek adres farklılığı yine engellenir.
                if (string.IsNullOrWhiteSpace(document))
                    errors.Add(new(field, form, document, "Belgedeki adres eksik."));
                else if (!FormatValidator.AreDocumentAddressesEquivalent(form, document))
                    errors.Add(new(field, form, document, "Adres form ile belge arasında uyuşmuyor."));
                continue;
            }
            if (field != Ek16Field.Fax)
                CheckFormat(errors, field, document, "Belgedeki");
            CompareValue(errors, field, form, document, "belge");
        }
        return errors;
    }

    public static IReadOnlyList<Ek16Discrepancy> CompareWithReference(
        InternshipApplication application, OfficialStudentRecord reference)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(reference);
        var errors = new List<Ek16Discrepancy>();
        foreach (var (field, form, official) in new[]
        {
            (Ek16Field.Address, application.Address, reference.Address),
            (Ek16Field.Phone, application.Phone, reference.Phone),
            (Ek16Field.Email, application.Email, reference.Email)
        })
        {
            // Eski veri setlerinde bulunmayan alan icin bir deger uretmeyiz.
            if (string.IsNullOrWhiteSpace(official))
                continue;
            CheckFormat(errors, field, official, "Veri setindeki");
            // Adres yazımı ("Çekmeköy / İstanbul" - "Çekmeköy/İstanbul") belgeyle karşılaştırmadaki kuralla eşlenir.
            if (field == Ek16Field.Address)
            {
                if (!FormatValidator.AreDocumentAddressesEquivalent(form, official))
                    errors.Add(new(field, form, official, "Adres form ile veri seti arasında uyuşmuyor."));
                continue;
            }
            CompareValue(errors, field, form, official, "veri seti");
        }
        return errors;
    }

    private static void CheckFormat(List<Ek16Discrepancy> errors, Ek16Field field, string? value, string source,
        bool isApplication = false)
    {
        bool valid = field switch
        {
            Ek16Field.Address => FormatValidator.IsValidAddress(value),
            Ek16Field.Phone => FormatValidator.IsValidTurkishPhone(value),
            Ek16Field.Email => FormatValidator.IsValidEmail(value),
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        if (valid)
            return;
        string rule = field switch
        {
            Ek16Field.Address => "adres boş olamaz",
            Ek16Field.Phone => "telefon zorunlu ve +90 xxx xxx xx xx biçiminde olmalı",
            Ek16Field.Email => "e-posta zorunlu ve geçerli biçimde olmalı",
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        errors.Add(new(field, isApplication ? value : null, isApplication ? null : value, $"{source} {rule}."));
    }

    private static void CompareValue(List<Ek16Discrepancy> errors, Ek16Field field,
        string? application, string? other, string source)
    {
        if (Normalize(field, application) != Normalize(field, other))
            errors.Add(new(field, application, other, $"{Label(field)} form ile {source} arasında uyuşmuyor."));
    }

    private static string Normalize(Ek16Field field, string? value)
    {
        string text = value?.Trim() ?? string.Empty;
        if (field == Ek16Field.Email)
            return text.ToUpperInvariant();
        if (field == Ek16Field.Address)
            return FormatValidator.NormalizeAddress(text);
        return text;
    }

    private static string Label(Ek16Field field) => field switch
    {
        Ek16Field.Address => "Adres", Ek16Field.Phone => "Telefon", Ek16Field.Email => "E-posta", _ => "Faks"
    };
}
