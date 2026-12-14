using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using StajEvrakSistemi.Models;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using DotnetPoi.HWPF.UserModel;

namespace StajEvrakSistemi.Services;

/// <summary>
/// Ek-16 belgesindeki alanları okur. Metinli PDF ve Word dosyalarında metin doğrudan çıkarılır;
/// etiketler ve ayrıştırma Ek16TextParser sınıfındadır.
/// </summary>
public sealed class Ek16DocumentReader(ILogger<Ek16DocumentReader> logger)
{
    public (ScannedDocumentFields Fields, string? Error) Read(Ek16Document document)
    {
        var empty = Ek16TextParser.Empty;
        if (document.FileFormat is "jpg" or "jpeg" or "png")
            return (empty, "Görüntüdeki alanları okumak için OCR gerekir. Metin içeren bir PDF veya Word belgesi yükleyin.");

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
            return (empty, "Ek-16 dosyası okunamadı. Dosyayı açıp metin içeren bir PDF veya Word belgesi olarak kaydedin.");
        }

        if (string.IsNullOrWhiteSpace(contents))
            return (empty, "Dosyada seçilebilir metin yok. Taranmış PDF ve el yazısı için OCR gerekir.");

        var fields = Ek16TextParser.Parse(contents);
        return fields == empty ? (empty, "Dosyada tanınan bir Ek-16 alanı bulunamadı.") : (fields, null);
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
