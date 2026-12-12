namespace StajEvrakSistemi.Models;

public enum GoogleFormTransferStatus
{
    Pending,
    Processing,
    Succeeded,
    Failed
}

public sealed record GoogleFormTransfer(
    long Id,
    int ApplicationId,
    int DocumentId,
    string OperationKey,
    GoogleFormSubmissionPayload Payload,
    GoogleFormTransferStatus Status,
    int AttemptCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset? NextAttemptAt,
    string? LastError,
    string? GoogleResponseId);
