using StajEvrakSistemi.Models;
using StajEvrakSistemi.Services;

namespace StajEvrakSistemi.Web;

public sealed record ApplicationReport(InternshipApplication Application, string StudentName, Ek16Document? Document,
    IReadOnlyList<StatusTransitionLog> History, ReviewInput Review,
    Ek16DocumentReading? DocumentReading, GoogleFormTransferSummary? GoogleFormTransfer = null,
    string? GoogleFormSetupError = null, Ek16ReadingReport? Reading = null,
    IReadOnlyList<OcrFieldCorrection>? OcrCorrections = null)
{
    public ScannedDocumentFields? ReadFields => DocumentReading?.Fields;
    public string? ReadError => DocumentReading?.Error;
}

public sealed class ReviewInput
{
    public int DocumentId { get; set; }

    public Dictionary<string, string?> Corrections { get; set; } = new(StringComparer.Ordinal);

    public bool? StudentApprovalPresent { get; set; }
    public bool? AdvisorApprovalPresent { get; set; }
    public bool? EmployerFieldsComplete { get; set; }
    public bool? EmployerStampPresent { get; set; }
    public bool? EmployerSignaturePresent { get; set; }

    internal DocumentApprovalFields ToApprovalFields() =>
        new(StudentApprovalPresent, AdvisorApprovalPresent, EmployerFieldsComplete, EmployerStampPresent, EmployerSignaturePresent);
}
