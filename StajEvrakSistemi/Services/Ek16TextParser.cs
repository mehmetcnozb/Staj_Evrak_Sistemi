using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using StajEvrakSistemi.Core;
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
        ["healthAid"] = nameof(ScannedDocumentFields.HealthAidStatus),
        ["contact"] = "EmailAndPhone",
        ["abroad"] = nameof(ScannedDocumentFields.Abroad),
        ["weekend"] = "WeekendWork"
    };

    /// <summary>
    /// Belgede boş bırakılabilen veya her şablonda bulunmayan alanlar (şartname 6.1: faks boş olabilir).
    /// Resmi Ek-16'da e-posta ve telefon tek kutudadır ("contact"); eski şablonlarda ayrı kutulardadır.
    /// </summary>
    internal static readonly IReadOnlySet<string> OptionalFields =
        new HashSet<string> { "fax", "first", "last", "dates", "contact", "abroad", "weekend" };

    /// <summary>Okunan ama doğrulamada kullanılmayan etiketler. Değer bölgelerinin sınırını belirlemek için tanınırlar.</summary>
    internal const string Ignored = "-";

    /// <summary>Resmi Ek-16'nın bölümleri. Aynı etiket ("Adı", "Telefon No") birden çok bölümde geçer.</summary>
    internal enum Section { Student, Company, Employer, Approval }

    /// <summary>Satır bir bölüm başlığıysa bölümü döndürür ("ÖĞRENCİNİN", "STAJ YAPILAN YERİN" ...).</summary>
    internal static Section? SectionOf(string line)
    {
        string key = Key(line);
        if (key == "ogrencinin")
            return Section.Student;
        if (key.StartsWith("stajyapilanyerin", StringComparison.Ordinal))
            return Section.Company;
        if (key.StartsWith("isverenveyayetkilinin", StringComparison.Ordinal))
            return Section.Employer;
        if (key.StartsWith("ogrencininonayi", StringComparison.Ordinal))
            return Section.Approval;
        return null;
    }

    /// <summary>
    /// Etiketin bulunduğu bölüme göre gerçek alanını verir; null ise değer kullanılmaz.
    /// Ör. firma bölümündeki "Adı" işyeri adıdır, yetkili bölümündeki "Adı Soyadı" öğrencinin adı değildir.
    /// </summary>
    internal static string? Resolve(Section section, string field) => field == Ignored ? null : section switch
    {
        Section.Student => field,
        Section.Company => field switch
        {
            "first" or "name" or "company" => "company",
            "phone" or "email" or "contact" or "address" or "last" => null,
            _ => field
        },
        _ => null
    };

    /// <summary>Alan adı (ör. CompanyName) -> şablondaki ilk yazılışı; OCR sonucu bu etiketle ayrıştırıcıya verilir.</summary>
    internal static string CanonicalLabel(string fieldName) => Canonical[fieldName];

    private static readonly Dictionary<string, string> Canonical = new(StringComparer.Ordinal);

    /// <summary>Normalleştirilmiş etiket -> alan kodu. FieldNames ve Canonical'dan sonra kurulmalı.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Labels = CreateLabels();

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
            if (FieldNames.TryGetValue(field, out string? name))
                Canonical.TryAdd(name, aliases[0]);
        }

        Add("student", "Öğrenci Numarası", "Öğrenci No", "Öğrenci Nu.", "Okul No", "Numarası", "Student Number");
        Add("id", "T.C. Kimlik Numarası", "TC Kimlik No", "Kimlik No", "Kimlik Numarası", "Yabancı Kimlik No",
            "T.C. Kimlik No / Yabancı Kimlik No", "T.C. Kimlik No / Yabancı Kimlik Numarası", "T.C. Kimlik No / Uyruğu",
            "Identity Number");
        Add("name", "Adı Soyadı", "Ad Soyad", "Öğrencinin Adı Soyadı", "Öğrenci Adı Soyadı", "Full Name");
        Add("first", "Adı", "Öğrencinin Adı");
        Add("last", "Soyadı", "Öğrencinin Soyadı");
        Add("department", "Bölümü", "Bölüm", "Öğrencinin Bölümü", "Department");
        Add("year", "Öğretim Yılı", "Akademik Yıl", "Öğretim Yılı ve Yarıyıl", "Öğretim Yılı (Dönem)", "Academic Year");
        Add("term", "Yarıyıl", "Dönem", "Semester", "Staj Yarıyılı");
        Add("start", "Staj Başlangıç Tarihi", "Staj Başlama Tarihi", "Başlangıç Tarihi", "Başlama Tarihi", "Start Date");
        Add("end", "Staj Bitiş Tarihi", "Bitiş Tarihi", "End Date");
        Add("dates", "Stajın Başlangıç ve Bitiş Tarihleri", "Staj Tarihleri");
        Add("duration", "Staj Günü Sayısı", "Staj Gün Sayısı", "Staj Süresi", "Staj Süresi (İş Günü)", "İş Günü Sayısı", "Toplam İş Günü", "Declared Work Days");
        Add("work", "Haftalık Çalışma Günleri", "Çalışma Günleri", "Staj Günleri", "Work Days");
        Add("address", "İkametgâh Adresi", "Öğrencinin Adresi", "İkamet Adresi", "Öğrenci Adresi", "Address");
        Add("phone", "Telefon", "Telefon No", "Telefon Numarası", "Cep Telefonu", "Öğrenci Telefonu", "Phone");
        Add("email", "E-posta", "E Posta Adresi", "Öğrenci E-posta", "Email");
        Add("fax", "Faks", "Fax", "Faks No", "Fax No");
        Add("company", "İşyeri Adı", "İşyerinin Adı", "Kurum Adı", "Firma Adı", "İşyeri Unvanı", "Company Name");
        Add("engineers", "Mühendis Sayısı", "İşyerindeki Mühendis Sayısı", "Engineer Count");

        Add("birth", "Doğum Tarihi", "Birth Date");
        Add("previousDays", "Önceki Staj Gün Sayısı", "Daha Önce Yapılan Staj Gün Sayısı", "Daha Önce Yaptığı Staj Gün Sayısı",
            "Previous Internship Days");
        Add("healthAid", "Sağlık Yardımı Statüsü", "Sağlık Yardım Statüsü", "Sağlık Yardımı Durumu", "Health Aid Status");

        // Resmi Ek-16 (MF web sayfasındaki şablon) etiketleri.
        Add("contact", "E-Posta Adresi / Telefon No");
        Add("abroad", "Yurtdışı Stajı mı? (E/H)", "Yurtdışı Stajı mı");
        Add("weekend", "Hafta Sonu Çalışılıyor mu? (E / H)", "Hafta Sonu Çalışılıyor mu");
        Add(Ignored, "Hizmet Alanı", "Web Adresi", "Çalışan Sayısı", "Görev / Unvanı", "Adres Bilgisi",
            "Ücret Alıyor mu? (E / H)", "Ücret Alıyor mu");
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
        bool labelSeen = false; // etiketsiz bekleyen satır: değer gelmeden yeni etiket gelirse alan boştur
        var section = Section.Student;
        foreach (var part in text.Split(['\r', '\n', '\t', '\a'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (SectionOf(part) is { } next)
            {
                section = next;
                pending = null;
                labelSeen = false;
                continue;
            }

            int separator = part.IndexOf(':');
            string candidate = (separator < 0 ? part : part[..separator]).Trim();
            if (Labels.TryGetValue(Key(candidate), out string? code))
            {
                string? label = Resolve(section, code);
                pending = label;
                labelSeen = true;
                if (separator < 0)
                    continue;
                string remainder = part[(separator + 1)..].Trim();
                if (remainder.Length == 0)
                    continue;
                if (label is not null)
                    Store(label, remainder);
            }
            else if (labelSeen && part.StartsWith('(') && part.EndsWith(')'))
            {
                continue; // etiketin altındaki açıklama: "(E İse Öğrenci Kendi İmkanlarıyla SGK Yaptırır)"
            }
            else if (pending is null && separator < 0 && LabelPrefix(part) is { } prefix)
            {
                // PDF hücresinde etiket ve değer iki nokta olmadan yan yana: "T.C. KİMLİK NO / UYRUĞU 13655406448/T.C"
                if (Resolve(section, prefix.Code) is { } prefixLabel)
                    Store(prefixLabel, prefix.Value);
            }
            else if (pending is not null)
            {
                Store(pending, part);
            }

            pending = null;
            labelSeen = false;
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

        // Resmi Ek-16: "E-POSTA ADRESİ /TELEFON NO" tek kutu.
        string? email = Value("email"), phone = Value("phone");
        if (Value("contact") is { } contact)
        {
            var mail = Regex.Match(contact, @"[^\s/,;]+@[^\s/,;]+");
            email ??= mail.Success ? mail.Value : null;
            string rest = Regex.Replace(mail.Success ? contact.Remove(mail.Index, mail.Length) : contact, @"^[\s/,;-]+|[\s/,;-]+$", "");
            phone ??= rest.Count(char.IsDigit) >= 7 ? rest : null;
        }

        // Elle yazılan "0532 111 22 33" / "(532) 1112233" başvurudaki "+90 532 111 22 33" biçimine çevrilir.
        // Çevrilemeyen değer olduğu gibi kalır; karşılaştırma onu hatalı olarak raporlar.
        phone = FormatValidator.NormalizeTurkishPhone(phone) ?? phone;

        // "Hafta Sonu Çalışılıyor mu? H" hafta içi beş gün demektir; "E" hangi günler olduğunu söylemez.
        var workDays = ReadDays(Value("work"));
        if (workDays is null && YesNo(Value("weekend")) == false)
            workDays = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];

        // Resmi Ek-16'da kimlik no ile uyruk aynı kutudadır: "13655406448/T.C" -> "13655406448".
        string? identity = Value("id");
        if (identity is not null && Regex.Match(identity, @"(?<![0-9])[0-9]{11}(?![0-9])") is { Success: true } digits
            && identity.Count(char.IsDigit) == 11)
            identity = digits.Value;

        return new ScannedDocumentFields(Value("student"), identity, name, Value("department"),
            year.Success ? string.Join('-', Regex.Matches(year.Value, @"[0-9]{4}").Select(match => match.Value)) : null,
            start, end,
            decimal.TryParse(amount.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var days) ? days : null,
            workDays, Value("address"), phone, email, Value("fax"),
            string.IsNullOrWhiteSpace(term) ? null : term, Value("company"),
            ReadInteger(Value("engineers")), ParseDate(Value("birth")),
            ReadInteger(Value("previousDays")), CheckedHealthAid(text) ?? SingleHealthAid(Value("healthAid")),
            YesNo(Value("abroad")));
    }

    /// <summary>
    /// Satır en az iki sözcüklü bir etiketle başlayıp devamında değer taşıyorsa (en uzun etiket) alan kodu ve değeri.
    /// Tek sözcüklü etiketler ("Adı", "Bölüm") değerin ilk sözcüğüyle karışabileceği için kullanılmaz.
    /// </summary>
    private static (string Code, string Value)? LabelPrefix(string line)
    {
        var words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (int count = Math.Min(words.Length - 1, 10); count >= 2; count--)
        {
            if (!Labels.TryGetValue(Key(string.Join(' ', words[..count])), out string? code))
                continue;
            string value = string.Join(' ', words[count..]);
            return value.Any(char.IsLetterOrDigit) ? (code, value) : null;
        }
        return null;
    }

    /// <summary>"E/H", "Evet/Hayır" yanıtı.</summary>
    private static bool? YesNo(string? value) => Key(value ?? "") switch
    {
        "e" or "evet" or "yes" or "y" => true,
        "h" or "hayir" or "no" or "n" => false,
        _ => null
    };

    /// <summary>
    /// Resmi Ek-16'daki "1-☐2-☐ 3-☒..." sağlık statüsü kutucukları. Tam olarak bir kutu işaretliyse onun numarası.
    /// </summary>
    private static string? CheckedHealthAid(string text)
    {
        var boxes = Regex.Matches(text, @"(?<![0-9])([1-6])\s*-\s*([☐□☒☑■✓✔✗✘]|[xX](?![\p{L}]))");
        if (boxes.Count < 2)
            return null;
        var marked = boxes.Where(box => box.Groups[2].Value is not ("☐" or "□"))
            .Select(box => box.Groups[1].Value).Distinct().ToArray();
        return marked.Length == 1 ? marked[0] : null;
    }

    /// <summary>
    /// Etiketten sonra gelen metin seçeneklerin tamamıysa ("1- ... 2- ... 6- ...") işaretli kutu metinden bilinemez;
    /// kutular çizim olarak basılmıştır. Bu durumda değer okunmamış sayılır.
    /// </summary>
    private static string? SingleHealthAid(string? value) =>
        value is null || Regex.Matches(value, @"(?<![0-9])[1-6]\s*[-­‐-―−]").Count > 1 ? null : value;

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
