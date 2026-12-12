namespace StajEvrakSistemi.Models;

public sealed record GoogleFormAnswer(string QuestionId, string Value);

public sealed record GoogleFormSubmissionPayload(string FormKey, IReadOnlyList<GoogleFormAnswer> Answers);
