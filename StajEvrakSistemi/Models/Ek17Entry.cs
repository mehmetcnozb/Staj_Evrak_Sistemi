namespace StajEvrakSistemi.Models;

public sealed record Ek17Entry(
    string FullName,
    string IdentityNumber,
    string? Nationality,
    DateTime? BirthDate,
    string? HealthAidCode,
    string? Department,
    string AcademicYear,
    string? Semester,
    DateTime StartDate,
    DateTime EndDate,
    decimal NetWorkDays,
    string CompanyName,
    bool? Abroad = null);
