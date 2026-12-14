using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Web;

public enum Ek16ReadingStatus
{
    NotUploaded,
    Pending,
    Passed,
    NeedsCorrection
}

public static class Ek16ReadingStatusExtensions
{
    public static Ek16ReadingStatus GetReadingStatus(this Ek16Document? document)
    {
        if (document is null)
            return Ek16ReadingStatus.NotUploaded;
        if (!string.IsNullOrWhiteSpace(document.RejectionReason))
            return Ek16ReadingStatus.NeedsCorrection;
        if (document.StudentFieldsVerified && document.InternshipFieldsVerified
            && document.ContactFieldsVerified && document.ApplicationFieldsVerified)
            return Ek16ReadingStatus.Passed;

        return Ek16ReadingStatus.Pending;
    }

    public static string GetDisplayName(this Ek16ReadingStatus status) => status switch
    {
        Ek16ReadingStatus.NotUploaded => "Belge yüklenmedi",
        Ek16ReadingStatus.Pending => "İnceleme bekliyor",
        Ek16ReadingStatus.Passed => "Uygun",
        Ek16ReadingStatus.NeedsCorrection => "Hatalı veya eksik",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };
}
