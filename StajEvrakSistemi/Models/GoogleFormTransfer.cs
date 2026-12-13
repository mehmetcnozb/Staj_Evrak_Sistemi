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

public sealed record GoogleFormTransferSummary(
    long Id, GoogleFormTransferStatus Status, int AttemptCount, DateTimeOffset? NextAttemptAt, string? LastError)
{
    public string StatusLabel => Status switch
    {
        GoogleFormTransferStatus.Pending when AttemptCount > 0 => "Yeniden deneme bekliyor",
        GoogleFormTransferStatus.Pending => "Gönderim bekliyor",
        GoogleFormTransferStatus.Processing => "Gönderiliyor",
        GoogleFormTransferStatus.Succeeded => "Gönderildi",
        _ => "Gönderilemedi"
    };
}
