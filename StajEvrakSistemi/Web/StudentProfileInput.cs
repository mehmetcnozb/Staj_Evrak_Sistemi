using System.ComponentModel.DataAnnotations;
using StajEvrakSistemi.Core;
using StajEvrakSistemi.Data;
using StajEvrakSistemi.Services;

namespace StajEvrakSistemi.Web;

/// <summary>Öğrenci bilgileri formu. Öğrenci numarasını yalnızca yönetici değiştirebilir.</summary>
public sealed class StudentProfileInput
{
    public int Id { get; set; }

    [Display(Name = "Ad soyad")]
    [Required(ErrorMessage = "Adı ve soyadı girin.")]
    [StringLength(120)]
    public string FullName { get; set; } = "";

    [Display(Name = "Öğrenci numarası")]
    public string? StudentNumber { get; set; }

    [Display(Name = "E-posta")]
    [Required(ErrorMessage = "E-posta adresini girin.")]
    [StringLength(254)]
    public string Email { get; set; } = "";

    [Display(Name = "Telefon")]
    public string? Phone { get; set; }

    [Display(Name = "Bölüm")]
    [StringLength(120)]
    public string? Department { get; set; }

    [Display(Name = "İkametgâh adresi")]
    [StringLength(500)]
    public string? Address { get; set; }

    [Display(Name = "Doğum tarihi")]
    [DataType(DataType.Date)]
    public DateTime? BirthDate { get; set; }

    // Görüntüleme için; formdan değiştirilemez.
    public string IdentityNumber { get; set; } = "";
    public int FailedLoginAttempts { get; set; }
    public bool IsLocked => FailedLoginAttempts >= AuthService.MaxFailedAttempts;

    internal static StudentProfileInput From(UserAccountRow row) => new()
    {
        Id = row.Id, FullName = row.FullName, StudentNumber = row.StudentNumber, Email = row.Email,
        Phone = row.Phone, IdentityNumber = row.IdentityNumber, FailedLoginAttempts = row.FailedLoginAttempts,
        Department = row.Department, Address = row.Address, BirthDate = row.BirthDate
    };
}

public sealed class PasswordChangeInput
{
    [Display(Name = "Mevcut şifre")]
    [DataType(DataType.Password)]
    [Required(ErrorMessage = "Mevcut şifrenizi girin.")]
    public string CurrentPassword { get; set; } = "";

    [Display(Name = "Yeni şifre")]
    [DataType(DataType.Password)]
    [Required(ErrorMessage = "Yeni şifreyi girin.")]
    public string NewPassword { get; set; } = "";

    [Display(Name = "Yeni şifre (tekrar)")]
    [DataType(DataType.Password)]
    [Compare(nameof(NewPassword), ErrorMessage = "Yeni şifreler aynı değil.")]
    public string ConfirmPassword { get; set; } = "";
}

/// <summary>Başvuru formundaki seçim listeleri.</summary>
public static class ApplicationChoices
{
    public static readonly IReadOnlyList<string> Semesters = ["Güz", "Bahar", "Yaz", "Kış"];

    /// <summary>
    /// Resmi tatil takviminin kapsadığı yılların öğretim yılları (ör. 2025-2026, 2026-2027, 2027-2028).
    /// Kayıtlı başvurudaki farklı bir yıl listede yoksa korunması için eklenir.
    /// </summary>
    public static IReadOnlyList<string> AcademicYears(string? current = null)
    {
        var years = Enumerable.Range(TurkishPublicHolidays.FirstSupportedYear - 1,
                TurkishPublicHolidays.LastSupportedYear - TurkishPublicHolidays.FirstSupportedYear + 2)
            .Select(year => $"{year}-{year + 1}").ToList();
        if (!string.IsNullOrWhiteSpace(current) && !years.Contains(current.Trim()))
            years.Add(current.Trim());
        return years;
    }

    /// <summary>Kayıtlı "Guz" gibi eski yazımı listedeki seçeneğe eşler.</summary>
    public static string? SelectedSemester(string? value)
    {
        string? normalized = InternshipDateValidator.NormalizeSemester(value);
        return Semesters.FirstOrDefault(option =>
            string.Equals(InternshipDateValidator.NormalizeSemester(option), normalized, StringComparison.OrdinalIgnoreCase)) ?? value;
    }

    public static bool IsKnownSemester(string? value) =>
        Semesters.Any(option => string.Equals(InternshipDateValidator.NormalizeSemester(option),
            InternshipDateValidator.NormalizeSemester(value), StringComparison.OrdinalIgnoreCase));
}
