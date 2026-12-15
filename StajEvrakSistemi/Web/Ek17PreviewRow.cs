using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Web;

public sealed record Ek17PreviewRow(InternshipApplication Application, ApplicationStudent? Student)
{
    public string StudentName => Student?.FullName ?? $"Kullanıcı #{Application.StudentId}";
}
