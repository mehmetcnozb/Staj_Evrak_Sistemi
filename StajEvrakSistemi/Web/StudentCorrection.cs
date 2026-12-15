using StajEvrakSistemi.Core;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Web;

internal static class StudentCorrection
{
    public static string? GetAdminNote(ApplicationStatus status, IEnumerable<StatusTransitionLog> history)
    {
        if (status != ApplicationStatus.FaultyOrMissing)
            return null;

        var transitionNote = history.LastOrDefault(entry => entry.NewStatus == ApplicationStatus.FaultyOrMissing)?.Note;
        return string.IsNullOrWhiteSpace(transitionNote) ? null : transitionNote;
    }

    public static IReadOnlyList<string> GetDocumentIssues(Ek16Document? document)
    {
        if (document?.RejectionReason is not { } reason)
            return Array.Empty<string>();

        return reason.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(WithoutReferenceValue).Distinct().ToArray();
    }

    private static string WithoutReferenceValue(string issue)
    {
        // The stored review text can contain values from the official dataset alongside the student's values.
        int referenceStart = issue.IndexOf("Ek-16 listesinde '", StringComparison.Ordinal);
        if (referenceStart < 0)
            referenceStart = issue.IndexOf("veri setinde '", StringComparison.Ordinal);
        if (referenceStart < 0)
            return issue;

        return issue[..referenceStart].TrimEnd(' ', ',', ';') + ".";
    }
}
