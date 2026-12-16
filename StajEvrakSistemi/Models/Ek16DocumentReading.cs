using System.Text.Json.Serialization;

namespace StajEvrakSistemi.Models;

/// <summary>
/// Tek bir Ek-16 yüklemesinin okuma sonucu. Metinli belgelerde OCR bulgusu yoktur.
/// </summary>
[method: JsonConstructor]
public sealed class Ek16DocumentReading(int documentId, ScannedDocumentFields fields, string? error = null)
{
    public int DocumentId { get; } = documentId;
    public ScannedDocumentFields Fields { get; } = fields;
    public string? Error { get; } = error;

    /// <summary>Alan durumları ve imza/kaşe bölgeleri, OCR motorunun okuduğu haliyle saklanır.</summary>
    [JsonInclude]
    public Ek16OcrResult? Ocr { get; private init; }

    public Ek16DocumentReading(Ek16OcrResult ocr, string? error)
        : this(ocr.DocumentId, ocr.ScannedFields, error) => Ocr = ocr;
}
