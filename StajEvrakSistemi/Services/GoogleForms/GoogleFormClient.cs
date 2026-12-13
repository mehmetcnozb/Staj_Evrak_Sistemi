using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services.GoogleForms;

public sealed record GoogleFormSendResult(string? ResponseId, string? Error, bool Retryable)
{
    public static GoogleFormSendResult Success(string responseId) => new(responseId, null, false);
    public static GoogleFormSendResult Failure(string error, bool retryable = false) => new(null, error, retryable);
}

public sealed class GoogleFormClient
{
    public const string ClientName = "GoogleForms";
    private static readonly Regex DeploymentPath = new(@"^/macros/s/[A-Za-z0-9_-]+/exec$", RegexOptions.CultureInvariant);
    private readonly IHttpClientFactory _httpClients;
    private readonly GoogleFormOptions _options;
    private readonly Uri? _endpoint;

    public GoogleFormClient(IHttpClientFactory httpClients, GoogleFormOptions options)
    {
        _httpClients = httpClients;
        _options = options;
        if (string.IsNullOrWhiteSpace(options.AppsScriptUrl) && string.IsNullOrWhiteSpace(options.SharedSecret))
            return;

        if (!Uri.TryCreate(options.AppsScriptUrl, UriKind.Absolute, out var uri)
            || !IsGoogleHttps(uri, "script.google.com") || uri.Query.Length > 0 || uri.Fragment.Length > 0
            || !DeploymentPath.IsMatch(uri.AbsolutePath) || options.SharedSecret is not { Length: >= 32 }
            || string.IsNullOrWhiteSpace(options.FormKey))
            throw new InvalidOperationException("GoogleForm için hedef form, geçerli Apps Script HTTPS /exec adresi ve en az 32 karakterlik gizli anahtar gerekir.");

        _endpoint = uri;
    }

    public bool IsConfigured => _endpoint is not null;

    public async Task<GoogleFormSendResult> SendAsync(GoogleFormTransfer transfer, CancellationToken cancellationToken)
    {
        if (_endpoint is null)
            return GoogleFormSendResult.Failure("Google Form gönderim bağlantısı yapılandırılmamış.");
        if (!string.Equals(transfer.Payload.FormKey, _options.FormKey.Trim(), StringComparison.Ordinal))
            return GoogleFormSendResult.Failure("Aktarım kaydının hedef formu etkin formla uyuşmuyor.");

        using var client = _httpClients.CreateClient(ClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var posted = await client.PostAsJsonAsync(_endpoint, new
            {
                secret = _options.SharedSecret,
                operationKey = transfer.OperationKey,
                formKey = transfer.Payload.FormKey,
                answers = transfer.Payload.Answers
            }, timeout.Token);

            // Content Service, sonucu tek kullanımlık bir Google URL'sinde GET ile sunar.
            if (posted.StatusCode is HttpStatusCode.Found or HttpStatusCode.SeeOther &&
                posted.Headers.Location is { IsAbsoluteUri: true } location &&
                IsGoogleHttps(location, "script.googleusercontent.com") && location.AbsolutePath == "/macros/echo")
            {
                using var redirected = await client.GetAsync(location, timeout.Token);
                return await ReadResultAsync(redirected, timeout.Token);
            }

            return await ReadResultAsync(posted, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return GoogleFormSendResult.Failure("Google Form gönderimi zaman aşımına uğradı.", retryable: true);
        }
        catch (HttpRequestException)
        {
            return GoogleFormSendResult.Failure("Google Form bağlantısı kurulamadı.", retryable: true);
        }
        catch (JsonException)
        {
            return GoogleFormSendResult.Failure("Apps Script geçerli bir JSON yanıtı döndürmedi.");
        }
        catch (NotSupportedException)
        {
            return GoogleFormSendResult.Failure("Apps Script yanıt biçimi desteklenmiyor.");
        }
    }

    private static async Task<GoogleFormSendResult> ReadResultAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (!response.IsSuccessStatusCode)
        {
            int status = (int)response.StatusCode;
            return GoogleFormSendResult.Failure($"Apps Script HTTP {status} yanıtı verdi.",
                retryable: status is 408 or 429 || status >= 500);
        }

        var result = await response.Content.ReadFromJsonAsync<ScriptResponse>(token);
        if (result?.Ok == true && !string.IsNullOrWhiteSpace(result.ResponseId))
            return GoogleFormSendResult.Success(result.ResponseId);

        return result?.Code switch
        {
            "busy" or "temporary" => GoogleFormSendResult.Failure("Google Form geçici olarak yanıt veremedi.", retryable: true),
            "closed" => GoogleFormSendResult.Failure("Google Form yanıt kabul etmiyor."),
            "unauthorized" => GoogleFormSendResult.Failure("Apps Script aktarım isteğini yetkilendirmedi."),
            "invalid_answers" or "invalid_request" => GoogleFormSendResult.Failure("Google Form soru eşleştirmesi veya yanıt türü geçersiz."),
            "configuration" => GoogleFormSendResult.Failure("Apps Script hedef form veya işlem anahtarı sorusu doğru yapılandırılmamış."),
            _ => GoogleFormSendResult.Failure("Apps Script geçerli bir gönderim sonucu döndürmedi.")
        };
    }

    private static bool IsGoogleHttps(Uri uri, string host) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.Host == host && uri.IsDefaultPort && uri.UserInfo.Length == 0;

    private sealed record ScriptResponse(bool Ok, string? ResponseId, string? Code);
}
