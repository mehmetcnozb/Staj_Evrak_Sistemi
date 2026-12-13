using System.Globalization;
using StajEvrakSistemi.Models;
using StajEvrakSistemi.Web;

namespace StajEvrakSistemi.Services.GoogleForms;

public sealed record GoogleFormMappingResult(GoogleFormSubmissionPayload? Payload, IReadOnlyList<string> Errors);

public sealed class GoogleFormMapper
{
    private readonly string _formKey;
    private readonly HashSet<string> _responseKeys = new(StringComparer.Ordinal);
    private readonly (GoogleFormSourceField Source, string QuestionId, bool Required)[] _fields;

    public GoogleFormMapper(GoogleFormOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _formKey = options.FormKey.Trim();
        if (_formKey.Length == 0 && options.ResponseUrls.Length == 0 && options.Fields.Length == 0)
        {
            _fields = [];
            return;
        }

        if (_formKey.Length == 0 || options.ResponseUrls.Length == 0 || options.Fields.Length == 0)
            throw new InvalidOperationException("GoogleForm ayarında FormKey, ResponseUrls ve Fields birlikte tanımlanmalıdır.");

        foreach (string url in options.ResponseUrls)
        {
            string key = GoogleFormUrlValidator.GetResponseKey(url)
                ?? throw new InvalidOperationException("GoogleForm:ResponseUrls geçerli HTTPS yanıt bağlantıları içermelidir.");
            _responseKeys.Add(key);
        }

        var questionIds = new HashSet<string>(StringComparer.Ordinal);
        _fields = options.Fields.Select(field =>
        {
            string questionId = field.QuestionId.Trim();
            if (questionId.Length == 0 || !questionIds.Add(questionId))
                throw new InvalidOperationException("GoogleForm:Fields içinde soru kimlikleri dolu ve benzersiz olmalıdır.");
            if (field.Source == GoogleFormSourceField.Unspecified || !Enum.IsDefined(field.Source))
                throw new InvalidOperationException("Her Google Form sorusu için geçerli bir kaynak alan tanımlanmalıdır.");

            return (field.Source, questionId, field.Required);
        }).ToArray();
    }

    public bool IsConfigured => _responseKeys.Count > 0;

    public bool IsRegisteredResponseUrl(string? url) =>
        GoogleFormUrlValidator.GetResponseKey(url) is { } key && _responseKeys.Contains(key);

    /// <summary>
    /// Son onaylı Ek-16'dan doğrulanmış alanları ve hesaplanmış net staj gününü alır.
    /// </summary>
    public GoogleFormMappingResult Map(string? url, ScannedDocumentFields verifiedFields, decimal? netWorkDays = null)
    {
        ArgumentNullException.ThrowIfNull(verifiedFields);

        if (string.IsNullOrWhiteSpace(url))
            return new(null, ["Google Form bağlantısı girilmemiş."]);
        if (!GoogleFormUrlValidator.IsValid(url))
            return new(null, ["Google Form bağlantısı geçersiz."]);
        if (!IsRegisteredResponseUrl(url))
            return new(null, ["Bu Google Form otomatik aktarım için tanımlı değil."]);

        var answers = new List<GoogleFormAnswer>();
        var errors = new List<string>();
        foreach (var (source, questionId, required) in _fields)
        {
            string? value = GetValue(source, verifiedFields, netWorkDays)?.Trim();
            if (!string.IsNullOrWhiteSpace(value))
                answers.Add(new GoogleFormAnswer(questionId, value));
            else if (required)
                errors.Add($"Google Form için zorunlu kaynak alan eksik: {source}.");
        }

        if (errors.Count > 0)
            return new(null, errors);
        if (answers.Count == 0)
            return new(null, ["Google Form'a aktarılabilecek doğrulanmış alan bulunamadı."]);

        return new(new GoogleFormSubmissionPayload(_formKey, answers.AsReadOnly()), []);
    }

    private static string? GetValue(GoogleFormSourceField source, ScannedDocumentFields fields, decimal? netWorkDays) =>
        source switch
        {
            GoogleFormSourceField.StudentNumber => fields.StudentNumber,
            GoogleFormSourceField.IdentityNumber => fields.IdentityNumber,
            GoogleFormSourceField.FullName => fields.FullName,
            GoogleFormSourceField.Department => fields.Department,
            GoogleFormSourceField.AcademicYear => fields.AcademicYear,
            GoogleFormSourceField.Semester => fields.Semester,
            GoogleFormSourceField.StartDate => Date(fields.StartDate),
            GoogleFormSourceField.EndDate => Date(fields.EndDate),
            GoogleFormSourceField.DeclaredWorkDays => Number(fields.DeclaredWorkDays),
            GoogleFormSourceField.NetWorkDays => Number(netWorkDays),
            GoogleFormSourceField.WorkDays => fields.WorkDays is { Count: > 0 } days
                ? string.Join(", ", days.Distinct().OrderBy(day => ((int)day + 6) % 7)) : null,
            GoogleFormSourceField.Address => fields.Address,
            GoogleFormSourceField.Phone => fields.Phone,
            GoogleFormSourceField.Email => fields.Email,
            GoogleFormSourceField.Fax => fields.Fax,
            GoogleFormSourceField.CompanyName => fields.CompanyName,
            GoogleFormSourceField.EngineerCount => Number(fields.EngineerCount),
            GoogleFormSourceField.BirthDate => Date(fields.BirthDate),
            GoogleFormSourceField.PreviousInternshipDays => Number(fields.PreviousInternshipDays),
            GoogleFormSourceField.HealthAidStatus => fields.HealthAidStatus,
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };

    private static string? Date(DateTime? value) => value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string? Number<T>(T? value) where T : struct, IFormattable =>
        value?.ToString(null, CultureInfo.InvariantCulture);
}
