using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using StajEvrakSistemi.Models;
using StajEvrakSistemi.Services.Ocr;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using DotnetPoi.HWPF.UserModel;

namespace StajEvrakSistemi.Services;

/// <summary>
/// Ek-16 belgesindeki alanları okur. Metinli PDF ve Word dosyalarında metin doğrudan çıkarılır;
/// JPEG, PNG ve seçilebilir metni olmayan (taranmış) PDF dosyaları OCR okuyucusuna gönderilir.
/// </summary>
public sealed class Ek16DocumentReader(ILogger<Ek16DocumentReader> logger, Ek16OcrReader? ocr = null)
{
    public (ScannedDocumentFields Fields, string? Error) Read(Ek16Document document)
    {
        var reading = ReadDetailed(document);
        return (reading.Fields, reading.Error);
    }

    internal (ScannedDocumentFields Fields, string? Error, Ek16OcrResult? Ocr) ReadDetailed(Ek16Document document)
    {
        var empty = Ek16TextParser.Empty;
        if (Ek16OcrReader.IsImageFormat(document.FileFormat))
            return ReadWithOcr(document);

        string contents;
        try
        {
            contents = document.FileFormat switch
            {
                "pdf" => ReadPdf(document.FilePath),
                "docx" => ReadDocx(document.FilePath),
                "doc" => ReadDoc(document.FilePath),
                _ => string.Empty
            };
        }
        catch (Exception error)
        {
            logger.LogWarning("Ek-16 {DocumentId} okunamadı ({ErrorType}).", document.Id, error.GetType().Name);
            return (empty, "Ek-16 dosyası okunamadı. Dosyayı açıp metin içeren bir PDF veya Word belgesi olarak kaydedin.", null);
        }

        // Taranmış PDF'de seçilebilir metin yoktur; sayfa görüntüsü OCR ile okunur.
        if (string.IsNullOrWhiteSpace(contents))
            return document.FileFormat == "pdf"
                ? ReadWithOcr(document)
                : (empty, "Dosyada seçilebilir metin yok.", null);

        var fields = Ek16TextParser.Parse(contents);
        return fields == empty ? (empty, "Dosyada tanınan bir Ek-16 alanı bulunamadı.", null) : (fields, null, null);
    }

    /// <summary>
    /// Görüntüyü OCR ile okur. Okunamayan veya düşük güvenli alanlar hata metninde listelenir; bu metin
    /// incelemede rapora eklenir ve onayı engeller.
    /// </summary>
    private (ScannedDocumentFields Fields, string? Error, Ek16OcrResult? Ocr) ReadWithOcr(Ek16Document document)
    {
        var empty = Ek16TextParser.Empty;
        if (ocr is null)
            return (empty, "Görüntüdeki alanları okumak için OCR motoru yapılandırılmamış.", null);

        Ek16OcrResult result;
        try
        {
            result = ocr.ReadAsync(document).GetAwaiter().GetResult();
        }
        catch (Exception failure)
        {
            logger.LogWarning(failure, "Ek-16 {DocumentId} OCR ile okunamadı.", document.Id);
            return (empty, "Ek-16 görüntüsü okunamadı. Daha net bir tarama veya fotoğraf yükleyin.", null);
        }

        if (result.QualityWarning is { } warning && result.ScannedFields == empty)
            return (empty, warning, result);

        if (result.ScannedFields == empty)
        {
            var messages = new List<string>();
            var blank = result.EmptyFields;
            var unreadable = result.UnreadableFields;
            if (blank.Count > 0)
                messages.Add("Ek-16 belgesinde boş alanlar: " + string.Join(", ", blank.Select(field => field.Label)) + ".");
            if (unreadable.Count > 0)
                messages.Add("OCR ile güvenle okunamayan alanlar: " + string.Join(", ", unreadable.Select(field => field.Label)) + ".");

            return messages.Count == 0
                ? (empty, "Görüntüde tanınan bir Ek-16 alanı bulunamadı. Belgenin tamamının net göründüğünden emin olun.", result)
                : (empty, string.Join("\n", messages), result);
        }

        var attention = result.UnreadableFields;
        string? error = attention.Count == 0 ? null
            : "OCR ile güvenle okunamayan alanlar: " + string.Join(", ", attention.Select(field => field.Label))
              + ". Bu alanları belge üzerinden kontrol edin veya daha net bir tarama yükleyin.";
        return (result.ScannedFields, error, result);
    }

    private static string ReadPdf(string path)
    {
        using var pdf = PdfDocument.Open(path);
        return string.Join('\n', pdf.GetPages().Select(page => ContentOrderTextExtractor.GetText(page)));
    }

    private static string ReadDocx(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        using var document = archive.GetEntry("word/document.xml")?.Open()
            ?? throw new InvalidDataException("Word document body is missing.");
        var body = XDocument.Load(document).Root!;
        XNamespace w = body.Name.Namespace;
        var lines = new StringBuilder();
        foreach (var element in body.Descendants())
        {
            if (element.Name == w + "t" && !element.Ancestors(w + "del").Any())
                lines.Append(element.Value);
            else if (element.Name == w + "tab" || element.Name == w + "br")
                lines.Append('\t');
            else if (element.Name == w + "p" || element.Name == w + "tc")
                lines.Append('\n');
        }
        return lines.ToString();
    }

    private static string ReadDoc(string path)
    {
        using var file = File.OpenRead(path);
        using var document = new HWPFDocument(file);
        return document.getRange().text().Replace('\a', '\n');
    }
}
