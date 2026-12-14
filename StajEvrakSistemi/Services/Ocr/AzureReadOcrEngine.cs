using System.Net.Http.Headers;
using System.Text.Json;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services.Ocr;

/// <summary>
/// Azure AI Vision "Read" (Image Analysis 4.0) motoru. Basılı ve el yazısı metni tanır.
/// Yalnızca appsettings içinde Ocr:Azure:Endpoint ve Ocr:Azure:Key verildiğinde kullanılır;
/// bu durumda belge görüntüsü Azure'a gönderilir.
/// </summary>
public sealed class AzureReadOcrEngine : OcrEngine
{
    private const string ApiVersion = "2024-02-01";
    private readonly HttpClient _http;
    private readonly Uri _analyzeUri;

    public AzureReadOcrEngine(string endpoint, string key, HttpClient? http = null)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Azure OCR için uç nokta ve anahtar gerekli.");

        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.Remove("Ocp-Apim-Subscription-Key");
        _http.DefaultRequestHeaders.Add("Ocp-Apim-Subscription-Key", key);
        _analyzeUri = new Uri(new Uri(endpoint.TrimEnd('/') + "/"),
            $"computervision/imageanalysis:analyze?features=read&language=tr&api-version={ApiVersion}");
    }

    public override string Name => "Azure AI Vision Read";

    public override bool SupportsHandwriting => true;

    public override async Task<OcrPage> RecognizeAsync(OcrImage image, CancellationToken cancellationToken = default)
    {
        using var content = new ByteArrayContent(image.Png);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await _http.PostAsync(_analyzeUri, content, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Azure OCR isteği başarısız: {(int)response.StatusCode}.");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return Parse(json.RootElement, image.Width, image.Height);
    }

    /// <summary>Image Analysis yanıtındaki readResult kelimelerini ortak modele çevirir.</summary>
    internal static OcrPage Parse(JsonElement root, int width, int height)
    {
        var words = new List<OcrWord>();
        if (root.TryGetProperty("readResult", out var read) && read.TryGetProperty("blocks", out var blocks))
            foreach (var block in blocks.EnumerateArray())
                foreach (var line in block.GetProperty("lines").EnumerateArray())
                    foreach (var word in line.GetProperty("words").EnumerateArray())
                    {
                        string text = word.GetProperty("text").GetString() ?? "";
                        double confidence = word.TryGetProperty("confidence", out var c) ? c.GetDouble() : 0;
                        words.Add(new OcrWord(text, ToBox(word.GetProperty("boundingPolygon")), confidence));
                    }

        if (root.TryGetProperty("metadata", out var metadata))
        {
            width = metadata.GetProperty("width").GetInt32();
            height = metadata.GetProperty("height").GetInt32();
        }
        return new OcrPage(width, height, words);
    }

    private static OcrBox ToBox(JsonElement polygon)
    {
        var points = polygon.EnumerateArray()
            .Select(point => (X: point.GetProperty("x").GetInt32(), Y: point.GetProperty("y").GetInt32())).ToArray();
        return OcrBox.FromEdges(points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X), points.Max(p => p.Y));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _http.Dispose();
    }
}
