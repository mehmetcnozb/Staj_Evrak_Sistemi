using StajEvrakSistemi.Core;
using StajEvrakSistemi.Models;
using StajEvrakSistemi.Services;

namespace StajEvrakSistemi.Web;

public sealed record AdminDashboard(
    IReadOnlyList<AdminApplicationRow> Applications,
    IReadOnlyList<AdminApplicationRow> ReviewQueue,
    bool Completed,
    ApplicationStatus? Status,
    string? Search,
    Ek16ReadingStatus? ReadingStatus,
    DatasetImportResult? ImportResult,
    string? ImportError,
    AdminSummary? Summary = null);

/// <summary>Yönetici panelinin üstündeki özet sayılar (filtrelerden bağımsız, tüm başvurular).</summary>
public sealed record AdminSummary(int Total, int Students, int Uploaded, int UnderReview, int NeedsCorrection,
    int Approved, int Completed);

public sealed record AdminApplicationRow(InternshipApplication Application, ApplicationStudent? Student, Ek16ReadingStatus ReadingStatus)
{
    public string StudentName => Student?.FullName ?? $"Kullanıcı #{Application.StudentId}";
    public string? StudentNumber => Student?.StudentNumber;
}
