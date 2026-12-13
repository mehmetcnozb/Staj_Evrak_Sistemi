namespace StajEvrakSistemi.Services.GoogleForms;

public sealed class GoogleFormOptions
{
    public const string SectionName = "GoogleForm";

    public string FormKey { get; init; } = "";
    public string[] ResponseUrls { get; init; } = [];
    public GoogleFormFieldMapping[] Fields { get; init; } = [];
    public string? AppsScriptUrl { get; init; }
    public string? SharedSecret { get; init; }
}

public sealed class GoogleFormFieldMapping
{
    public GoogleFormSourceField Source { get; init; }
    public string QuestionId { get; init; } = "";
    public bool Required { get; init; }
}

public enum GoogleFormSourceField
{
    Unspecified,
    StudentNumber,
    IdentityNumber,
    FullName,
    Department,
    AcademicYear,
    Semester,
    StartDate,
    EndDate,
    DeclaredWorkDays,
    NetWorkDays,
    WorkDays,
    Address,
    Phone,
    Email,
    Fax,
    CompanyName,
    EngineerCount,
    BirthDate,
    PreviousInternshipDays,
    HealthAidStatus
}
