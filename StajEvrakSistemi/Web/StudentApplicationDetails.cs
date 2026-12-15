using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Web;

public sealed record StudentApplicationDetails(
    InternshipApplication Application,
    IReadOnlyList<Ek16Document> Documents,
    IReadOnlyList<StudentStatusChange> History,
    bool CanModify,
    DateTime? LatestSubmissionDate,
    bool IsSubmissionOnTime)
{
    public bool CanUpload => CanModify;

    public Ek16Document? LatestDocument => Documents.LastOrDefault();

    public IReadOnlyList<string> DocumentIssues => StudentCorrection.GetDocumentIssues(LatestDocument);

    public string? CorrectionNote => StudentCorrection.GetAdminNote(Application.Status,
        History.Select(entry => entry.Transition));
}

public sealed record StudentStatusChange(StatusTransitionLog Transition, string? ActorName);
