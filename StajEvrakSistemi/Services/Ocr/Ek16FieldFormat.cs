using System.Globalization;
using System.Text.RegularExpressions;
using StajEvrakSistemi.Core;

namespace StajEvrakSistemi.Services.Ocr;

/// <summary>OCR ile okunan değerin alan biçimine uygunluğu.</summary>
public enum FormatCheck
{
    /// <summary>Alan için biçim kuralı yok (ad, adres gibi serbest metin).</summary>
    NotApplicable,
    /// <summary>Biçime uyuyor.</summary>
    Valid,
    /// <summary>Biçime uyuyor ve ek doğrulamadan (kontrol hanesi) geçti.</summary>
    Verified,
    /// <summary>Biçime uymuyor; büyük olasılıkla yanlış okundu.</summary>
    Invalid
}

/// <summary>
/// OCR değerleri için alan türüne göre küçük düzeltmeler ve biçim kontrolü. El yazısında motorun güven
/// değeri tek başına yeterli değildir: "+40 522" gibi biçimi bozuk bir telefon yüksek güvenle okunabilir.
/// </summary>
public static class Ek16FieldFormat
{
    private static readonly string[] DateFormats = ["d.M.yyyy", "d/M/yyyy", "yyyy-MM-dd"];

    /// <summary>Rakam alanlarında boşlukları siler, tarihlerde virgül ve boşlukları noktaya çevirir.</summary>
    public static string Normalize(string field, string value) => field switch
    {
        "id" or "student" or "engineers" or "previousDays" => Regex.Replace(value, @"\s+", ""),
        "start" or "end" or "birth" => Regex.Replace(Regex.Replace(value, @"\s*[,.:]\s*", "."), @"\s+", ""),
        "year" => Regex.Replace(value, @"\s*[-­‐-―−]\s*", "-"),
        "email" or "contact" => Regex.Replace(value, @"\s*([@.])\s*", "$1"),
        "abroad" or "weekend" => value.Trim().TrimEnd('.', ',').ToUpperInvariant(),
        _ => value
    };

    public static FormatCheck Check(string field, string value) => field switch
    {
        "id" => !Regex.IsMatch(value, @"^[0-9]{11}$") ? FormatCheck.Invalid
            : IdentityNumberValidator.IsValidTurkishIdentityNumber(value)
              || IdentityNumberValidator.IsValidForeignIdentityNumber(value) ? FormatCheck.Verified : FormatCheck.Valid,
        // Proje kararı: öğrenci numarasında uzunluk kuralı yok, yalnızca harf ve rakam.
        "student" => Regex.IsMatch(value, "^[A-Za-z0-9]+$") ? FormatCheck.Valid : FormatCheck.Invalid,
        "start" or "end" or "birth" => DateTime.TryParseExact(value, DateFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _) ? FormatCheck.Valid : FormatCheck.Invalid,
        "year" => Regex.IsMatch(value, @"[0-9]{4}-[0-9]{4}") ? FormatCheck.Valid : FormatCheck.Invalid,
        // Proje kararı: yarıyıl kapalı bir listeyle sınırlanmaz. Yalnızca bilinen bir değere tek harf
        // uzaklıktaki okumalar ("Pahar") OCR hatası sayılır.
        "term" => CheckTerm(Ek16TextParser.Key(value)),
        "duration" => Regex.IsMatch(value, @"^[0-9]+([,.][0-9]+)?(\s+(iş\s+)?gün(ü)?)?$", RegexOptions.IgnoreCase)
            ? FormatCheck.Valid : FormatCheck.Invalid,
        "engineers" or "previousDays" => Regex.IsMatch(value, @"^[0-9]{1,4}$") ? FormatCheck.Valid : FormatCheck.Invalid,
        "phone" => Regex.IsMatch(Regex.Replace(value, @"[\s()-]", ""), @"^(\+90|0)?5[0-9]{9}$|^(\+90|0)?[2-4][0-9]{9}$")
            ? FormatCheck.Valid : FormatCheck.Invalid,
        "email" => Regex.IsMatch(value, @"^[^@\s]+@[^@\s]+\.[A-Za-z]{2,}$") ? FormatCheck.Valid : FormatCheck.Invalid,
        // Resmi Ek-16'da e-posta ve telefon tek kutuda; en az biri geçerli olmalı.
        "contact" => Regex.IsMatch(value, @"[^@\s/]+@[^@\s/]+\.[A-Za-z]{2,}") || Regex.Matches(value, "[0-9]").Count >= 10
            ? FormatCheck.Valid : FormatCheck.Invalid,
        // E/H yanıtı kapalı bir kümedir; tek harf düşük güvenle okunsa da kümede olması güçlü kanıttır.
        "abroad" or "weekend" => Ek16TextParser.Key(value) is "e" or "h" or "evet" or "hayir"
            ? FormatCheck.Verified : FormatCheck.Invalid,
        "healthAid" => Regex.IsMatch(value, "^[1-6]$") ? FormatCheck.Valid : FormatCheck.Invalid,
        // Faks için proje kararıyla biçim zorunluluğu yok.
        _ => FormatCheck.NotApplicable
    };

    private static readonly string[] KnownTerms = ["guz", "bahar", "yaz", "kis", "fall", "spring", "summer", "winter"];

    private static FormatCheck CheckTerm(string key) =>
        KnownTerms.Contains(key) ? FormatCheck.Valid
        : KnownTerms.Any(term => key.Length >= 3 && Ek16OcrReader.Levenshtein(key, term, 1) <= 1) ? FormatCheck.Invalid
        : FormatCheck.NotApplicable;
}
