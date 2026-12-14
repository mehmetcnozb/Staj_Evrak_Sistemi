using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services;

/// <summary>
/// Ek-16 alan etiketleri ve "Etiket: değer" satırlarını ScannedDocumentFields modeline çeviren ayrıştırıcı.
/// Metinli PDF/Word okuyucusu ile OCR okuyucusu aynı etiket listesini ve aynı ayrıştırmayı kullanır.
/// </summary>
internal static class Ek16TextParser
{
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    private static readonly Dictionary<string, string> Display = new(StringComparer.Ordinal);

    /// <summary>Normalleştirilmiş etiket -> alan kodu.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Labels = CreateLabels();

    /// <summary>Normalleştirilmiş etiket -> şablondaki yazılışı (ör. "stajbitistarihi" -> "Staj Bitiş Tarihi").</summary>
    internal static IReadOnlyDictionary<string, string> DisplayLabels => Display;

    /// <summary>Alan kodu -> ScannedDocumentFields özellik adı (OCR sonucunda alan adı olarak paylaşılır).</summary>
    internal static readonly IReadOnlyDictionary<string, string> FieldNames = new Dictionary<string, string>
    {
        ["student"] = nameof(ScannedDocumentFields.StudentNumber),
        ["id"] = nameof(ScannedDocumentFields.IdentityNumber),
        ["name"] = nameof(ScannedDocumentFields.FullName),
        ["first"] = "FirstName",
        ["last"] = "LastName",
        ["department"] = nameof(ScannedDocumentFields.Department),
        ["year"] = nameof(ScannedDocumentFields.AcademicYear),
        ["term"] = nameof(ScannedDocumentFields.Semester),
        ["start"] = nameof(ScannedDocumentFields.StartDate),
        ["end"] = nameof(ScannedDocumentFields.EndDate),
        ["dates"] = "InternshipDates",
        ["duration"] = nameof(ScannedDocumentFields.DeclaredWorkDays),
        ["work"] = nameof(ScannedDocumentFields.WorkDays),
        ["address"] = nameof(ScannedDocumentFields.Address),
        ["phone"] = nameof(ScannedDocumentFields.Phone),
        ["email"] = nameof(ScannedDocumentFields.Email),
        ["fax"] = nameof(ScannedDocumentFields.Fax),
        ["company"] = nameof(ScannedDocumentFields.CompanyName),
        ["engineers"] = nameof(ScannedDocumentFields.EngineerCount),
        ["birth"] = nameof(ScannedDocumentFields.BirthDate),
        ["previousDays"] = nameof(ScannedDocumentFields.PreviousInternshipDays),
        ["healthAid"] = nameof(ScannedDocumentFields.HealthAidStatus)
    };

    /// <summary>Belgede boş bırakılabilen alanlar (şartname 6.1: faks boş olabilir).</summary>
    internal static readonly IReadOnlySet<string> OptionalFields = new HashSet<string> { "fax", "first", "last", "dates" };

    internal static readonly ScannedDocumentFields Empty = new(null, null, null, null, null);

    private static Dictionary<string, string> CreateLabels()
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string field, params string[] aliases)
        {
            foreach (var alias in aliases)
            {
                labels.Add(Key(alias), field);
                Display[Key(alias)] = alias;
            }
        }

        Add("student", "Öğrenci Numarası", "Öğrenci No", "Öğrenci Nu.", "Okul No", "Numarası", "Student Number");
        Add("id", "T.C. Kimlik Numarası", "TC Kimlik No", "Kimlik No", "Kimlik Numarası", "Yabancı Kimlik No",
            "T.C. Kimlik No / Yabancı Kimlik No", "T.C. Kimlik No / Yabancı Kimlik Numarası", "Identity Number");
        Add("name", "Adı Soyadı", "Ad Soyad", "Öğrencinin Adı Soyadı", "Öğrenci Adı Soyadı", "Full Name");
        Add("first", "Adı", "Öğrencinin Adı");
        Add("last", "Soyadı", "Öğrencinin Soyadı");
        Add("department", "Bölümü", "Bölüm", "Öğrencinin Bölümü", "Department");
        Add("year", "Öğretim Yılı", "Akademik Yıl", "Öğretim Yılı ve Yarıyıl", "Öğretim Yılı (Dönem)", "Academic Year");
        Add("term", "Yarıyıl", "Dönem", "Semester", "Staj Yarıyılı");
        Add("start", "Staj Başlangıç Tarihi", "Staj Başlama Tarihi", "Başlangıç Tarihi", "Başlama Tarihi", "Start Date");
        Add("end", "Staj Bitiş Tarihi", "Bitiş Tarihi", "End Date");
        Add("dates", "Stajın Başlangıç ve Bitiş Tarihleri", "Staj Tarihleri");
        Add("duration", "Staj Günü Sayısı", "Staj Süresi", "Staj Süresi (İş Günü)", "İş Günü Sayısı", "Toplam İş Günü", "Declared Work Days");
        Add("work", "Haftalık Çalışma Günleri", "Çalışma Günleri", "Staj Günleri", "Work Days");
        Add("address", "İkametgâh Adresi", "Öğrencinin Adresi", "İkamet Adresi", "Öğrenci Adresi", "Address");
        Add("phone", "Telefon", "Telefon No", "Telefon Numarası", "Cep Telefonu", "Öğrenci Telefonu", "Phone");
        Add("email", "E-posta", "E Posta Adresi", "Öğrenci E-posta", "Email");
        Add("fax", "Faks", "Fax", "Faks No");
        Add("company", "İşyeri Adı", "İşyerinin Adı", "Kurum Adı", "Firma Adı", "İşyeri Unvanı", "Company Name");
        Add("engineers", "Mühendis Sayısı", "İşyerindeki Mühendis Sayısı", "Engineer Count");

        Add("birth", "Doğum Tarihi", "Birth Date");
        Add("previousDays", "Önceki Staj Gün Sayısı", "Daha Önce Yapılan Staj Gün Sayısı", "Previous Internship Days");
        Add("healthAid", "Sağlık Yardımı Statüsü", "Sağlık Yardımı Durumu", "Health Aid Status");
        return labels;
    }

    /// <summary>
    /// "Etiket: değer" biçimindeki satırları okur. Etiket tek başına bir satırdaysa değer sonraki satırdan alınır.
    /// Aynı alan farklı değerlerle birden çok kez geçerse alan belirsiz sayılır ve boş bırakılır.
    /// </summary>
    internal static ScannedDocumentFields Parse(string text)
    {
        var values = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        string? pending = null;
        foreach (var part in text.Split(['\r', '\n', '\t', '\a'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = part.IndexOf(':');
            string candidate = (separator < 0 ? part : part[..separator]).Trim();
            if (Labels.TryGetValue(Key(candidate), out string? label))
            {
                pending = label;
                if (separator < 0)
                    continue;
                string remainder = part[(separator + 1)..].Trim();
                if (remainder.Length == 0)
                    continue;
                Store(label, remainder);
            }
            else if (pending is not null)
            {
                Store(pending, part);
            }

            pending = null;
        }

        void Store(string field, string value)
        {
            if (value.Length > 500 || !value.Any(char.IsLetterOrDigit))
                return;
            if (!values.TryGetValue(field, out var items))
                values[field] = items = [];
            items.Add(value);
        }

        string? Value(string field)
        {
            if (!values.TryGetValue(field, out var items))
                return null;
            var distinct = items.Distinct(StringComparer.Create(Turkish, true)).Take(2).ToArray();
            return distinct.Length == 1 ? distinct[0] : null;
        }

        string? yearAndTerm = Value("year");
        // PDF'lerde tire; yumuşak tire (U+00AD), bölünmez tire (U+2011) veya eksi (U+2212) olarak da gelebilir.
        var year = Regex.Match(yearAndTerm ?? "", @"(?<![0-9])[0-9]{4}\s*[-­‐-―−/]\s*[0-9]{4}(?![0-9])");
        string? term = Value("term");
        if (term is null && year.Success)
            term = yearAndTerm![(year.Index + year.Length)..].Trim();
        string? name = Value("name");
        if (name is null && Value("first") is { } first && Value("last") is { } last)
            name = $"{first} {last}";

        var combinedDates = Regex.Matches(Value("dates") ?? "", @"[0-9]{4}-[0-9]{2}-[0-9]{2}|[0-9]{1,2}[./][0-9]{1,2}[./][0-9]{4}");
        var start = ParseDate(Value("start"));
        var end = ParseDate(Value("end"));
        if (combinedDates.Count == 2)
        {
            start ??= ParseDate(combinedDates[0].Value);
            end ??= ParseDate(combinedDates[1].Value);
        }

        var amount = Regex.Match(Value("duration") ?? "", @"^([0-9]+(?:[,.][0-9]+)?)(?:\s+(?:iş\s+)?gün(?:ü)?)?$",
            RegexOptions.IgnoreCase).Groups[1].Value;
        return new ScannedDocumentFields(Value("student"), Value("id"), name, Value("department"),
            year.Success ? string.Join('-', Regex.Matches(year.Value, @"[0-9]{4}").Select(match => match.Value)) : null,
            start, end,
            decimal.TryParse(amount.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var days) ? days : null,
            ReadDays(Value("work")), Value("address"), Value("phone"), Value("email"), Value("fax"),
            string.IsNullOrWhiteSpace(term) ? null : term, Value("company"),
            ReadInteger(Value("engineers")), ParseDate(Value("birth")),
            ReadInteger(Value("previousDays")), Value("healthAid"));
    }

    private static int? ReadInteger(string? text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static DateTime? ParseDate(string? value) =>
        DateTime.TryParseExact(value, ["d.M.yyyy", "d/M/yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date : null;

    private static IReadOnlyList<DayOfWeek>? ReadDays(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var days = new List<DayOfWeek>();
        foreach (var item in text.Split([',', ';', '/', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            var day = Enum.GetValues<DayOfWeek>().Where(value =>
                Key(Turkish.DateTimeFormat.GetDayName(value)) == Key(item) || Key(value.ToString()) == Key(item)).ToArray();
            if (day.Length != 1)
                return null;
            days.Add(day[0]);
        }
        return days.Distinct().ToArray();
    }

    /// <summary>Etiketi karşılaştırma anahtarına çevirir: aksanlar, boşluk ve noktalama atılır, küçük harfe çevrilir.</summary>
    internal static string Key(string label) => new(label.Normalize(NormalizationForm.FormD).Where(char.IsLetterOrDigit)
        .Select(letter => letter == 'ı' ? 'i' : char.ToLowerInvariant(letter)).ToArray());
}
