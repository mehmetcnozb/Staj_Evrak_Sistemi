using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging.Abstractions;

namespace StajEvrakSistemi.Services.Ocr;

/// <summary>
/// OCR ayarları (appsettings veya ortam değişkeni):
/// Ocr:TessdataPath (varsayılan: proje klasöründeki tessdata), Ocr:Languages (tur+eng),
/// Ocr:MinConfidence (0.6), Ocr:Azure:Endpoint ve Ocr:Azure:Key (verilirse el yazısı için Azure kullanılır).
/// </summary>
public static class OcrSetup
{
    public static OcrEngine CreateEngine(IConfiguration configuration, string contentRoot)
    {
        string? endpoint = configuration["Ocr:Azure:Endpoint"], key = configuration["Ocr:Azure:Key"];
        if (!string.IsNullOrWhiteSpace(endpoint) && !string.IsNullOrWhiteSpace(key))
            return new AzureReadOcrEngine(endpoint, key);

        string path = configuration["Ocr:TessdataPath"] is { Length: > 0 } configured
            ? Path.GetFullPath(configured, contentRoot)
            : new[] { Path.Combine(contentRoot, "tessdata"), Path.Combine(AppContext.BaseDirectory, "tessdata") }
                .FirstOrDefault(Directory.Exists) ?? Path.Combine(contentRoot, "tessdata");
        return new TesseractOcrEngine(path, configuration["Ocr:Languages"] ?? "tur+eng");
    }

    public static double MinConfidence(IConfiguration configuration) =>
        double.TryParse(configuration["Ocr:MinConfidence"], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, 0, 1) : 0.6;
}

/// <summary>
/// Komut satırından tek bir Ek-16 görüntüsünü okur ve sonucu JSON olarak yazar:
/// dotnet run -- --ocr-oku ornek.jpg
/// </summary>
public static class OcrCommand
{
    public static async Task<int> RunAsync(IConfiguration configuration, string contentRoot, string file)
    {
        if (!File.Exists(file))
        {
            Console.Error.WriteLine($"Dosya bulunamadı: {file}");
            return 1;
        }

        using var engine = OcrSetup.CreateEngine(configuration, contentRoot);
        var reader = new Ek16OcrReader(engine, NullLogger<Ek16OcrReader>.Instance, OcrSetup.MinConfidence(configuration));
        string format = Path.GetExtension(file).TrimStart('.').ToLowerInvariant();
        bool scannedPdf = false;
        if (format == "pdf")
        {
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(file);
            string text = string.Join('\n', pdf.GetPages().Select(page =>
                UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor.ContentOrderTextExtractor.GetText(page)));
            scannedPdf = string.IsNullOrWhiteSpace(text);
            if (configuration["Ocr:Debug"] == "1")
                Console.WriteLine(text);
        }

        if (configuration["Ocr:Debug"] == "1" && (Ek16OcrReader.IsImageFormat(format) || scannedPdf))
        {
            // Tanılama: motorun tanıdığı ham kelimeler.
            foreach (var page in Ek16PageImage.Load(file, format))
                using (page)
                {
                    page.SaveDiagnostics(Path.Combine(Path.GetTempPath(), "ek16-ocr-" + Path.GetFileNameWithoutExtension(file)));
                    var ocr = await engine.RecognizeAsync(page.ToOcrImage());
                    foreach (var word in ocr.Words.OrderBy(w => w.Box.Y / 25).ThenBy(w => w.Box.X))
                        Console.WriteLine($"{word.Box.X,5} {word.Box.Y,5} {word.Box.Width,4}x{word.Box.Height,-3} {word.Confidence:0.00} {word.Text}");
                }
        }
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Converters = { new JsonStringEnumConverter() }
        };

        // Web uygulamasının kullandığı yol: metinli PDF/Word doğrudan, görüntü ve taranmış PDF OCR ile okunur.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var document = new Models.Ek16Document(1, Path.GetFullPath(file)); // komut satırı denemesi, kayıt yok
        var (fields, error) = new Ek16DocumentReader(NullLogger<Ek16DocumentReader>.Instance, reader).Read(document);
        Console.WriteLine(JsonSerializer.Serialize(new { SureMs = watch.ElapsedMilliseconds, Hata = error, Alanlar = fields }, options));

        if (Ek16OcrReader.IsImageFormat(format) || scannedPdf)
        {
            var result = await reader.ReadAsync(document);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                result.Engine,
                result.PageCount,
                result.SkewAngles,
                OcrAlanlari = result.Fields.Select(f => new { f.Field, f.Label, f.Value, f.Confidence, f.Status }),
                OnayBolgeleri = result.Marks.Select(m => new { m.Owner, m.Kind, m.Label, m.InkRatio, m.StampColorRatio, m.IsFilled, m.StampLikely }),
                OnayOnerisi = result.SuggestApprovalFields()
            }, options));
        }
        return 0;
    }
}
