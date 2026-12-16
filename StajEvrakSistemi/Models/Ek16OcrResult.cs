namespace StajEvrakSistemi.Models;

/// <summary>Bir alanın OCR ile okunabilirlik durumu.</summary>
public enum OcrFieldStatus
{
    /// <summary>Değer okundu ve güven eşiğinin üstünde.</summary>
    Read,
    /// <summary>Değer okundu ama güven düşük; elle kontrol edilmeli.</summary>
    LowConfidence,
    /// <summary>Alanda mürekkep var ama metin çıkarılamadı.</summary>
    Unreadable,
    /// <summary>Etiket bulundu, değer bölgesi boş.</summary>
    Empty,
    /// <summary>Etiket belgede bulunamadı.</summary>
    NotFound
}

/// <summary>Onay bölgesinin sahibi (şartname 6.4).</summary>
public enum Ek16MarkOwner
{
    Student,
    Advisor,
    Employer,
    Unknown
}

/// <summary>Bölgede beklenen işaret türü.</summary>
public enum Ek16MarkKind
{
    Signature,
    Stamp,
    SignatureOrStamp
}

/// <summary>Sayfa üzerindeki dikdörtgen bölge (piksel, eğimi düzeltilmiş sayfaya göre).</summary>
public readonly record struct OcrBox(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public int CenterY => Y + Height / 2;

    public static OcrBox FromEdges(int left, int top, int right, int bottom) =>
        new(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));

    public OcrBox Union(OcrBox other) => FromEdges(Math.Min(X, other.X), Math.Min(Y, other.Y),
        Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));

    public bool Intersects(OcrBox other) => X < other.Right && other.X < Right && Y < other.Bottom && other.Y < Bottom;
}

/// <summary>Belgeden okunan tek bir alan.</summary>
/// <param name="Field">ScannedDocumentFields içindeki özellik adı (ör. IdentityNumber).</param>
/// <param name="Label">Belgede bulunan basılı etiket (ör. "T.C. Kimlik No").</param>
/// <param name="Value">Okunan ham değer; okunamadıysa null.</param>
/// <param name="Confidence">0-1 arası ortalama tanıma güveni.</param>
/// <param name="Page">0'dan başlayan sayfa numarası.</param>
/// <param name="Region">Değerin okunduğu bölge.</param>
public sealed record Ek16FieldReading(
    string Field, string Label, string? Value, double Confidence, OcrFieldStatus Status, int Page, OcrBox? Region)
{
    /// <summary>Alan elle kontrol gerektiriyor mu?</summary>
    public bool NeedsAttention => Status is OcrFieldStatus.LowConfidence or OcrFieldStatus.Unreadable;
}

/// <summary>İmza / kaşe bölgesi ve içindeki mürekkep ölçümü.</summary>
/// <param name="InkRatio">Bölgedeki basılı yazı ve çizgiler çıkarıldıktan sonra kalan mürekkep oranı (0-1).</param>
/// <param name="StampColorRatio">Kaşe rengine (kırmızı/mor) benzeyen piksel oranı (0-1). Renksiz taramada 0.</param>
/// <param name="IsFilled">Bölgede imza veya kaşe izi var mı?</param>
public sealed record Ek16MarkRegion(
    Ek16MarkOwner Owner, Ek16MarkKind Kind, string Label, int Page, OcrBox Region,
    double InkRatio, double StampColorRatio, bool IsFilled)
{
    /// <summary>Kaşe izi muhtemel mi? Renkli mürekkep veya yoğun mürekkep alanına göre tahmin edilir.</summary>
    public bool StampLikely => IsFilled && StampColorRatio >= 0.001;
}

/// <summary>
/// Ek-16 görüntüsünün (taranmış PDF, JPEG, PNG) OCR sonucu. Belge kimliğiyle birlikte boş alan tespiti ve
/// doğrulama akışına aktarılır.
/// </summary>
public sealed record Ek16OcrResult(
    int DocumentId,
    string Engine,
    int PageCount,
    IReadOnlyList<double> SkewAngles,
    IReadOnlyList<Ek16FieldReading> Fields,
    IReadOnlyList<Ek16MarkRegion> Marks,
    ScannedDocumentFields ScannedFields,
    DateTime ReadAtUtc)
{
    /// <summary>Görüntü kalitesiyle ilgili uyarı (ör. çözünürlük çok düşük); yoksa null.</summary>
    public string? QualityWarning { get; init; }

    /// <summary>Elle kontrol gerektiren (düşük güvenli veya okunamayan) alanlar.</summary>
    public IReadOnlyList<Ek16FieldReading> UnreadableFields =>
        Fields.Where(field => field.NeedsAttention).ToArray();

    /// <summary>Etiketi bulunup değeri boş olan alanlar.</summary>
    public IReadOnlyList<Ek16FieldReading> EmptyFields =>
        Fields.Where(field => field.Status == OcrFieldStatus.Empty).ToArray();

    /// <summary>
    /// İmza/kaşe ölçümlerinden onay alanları için öneri üretir. Bulunamayan bölge null kalır;
    /// son karar yöneticinin incelemesindedir.
    /// </summary>
    public DocumentApprovalFields SuggestApprovalFields()
    {
        bool? Filled(Ek16MarkOwner owner, Ek16MarkKind? kind = null)
        {
            var marks = Marks.Where(mark => mark.Owner == owner && (kind is null || mark.Kind == kind)).ToArray();
            return marks.Length == 0 ? null : marks.Any(mark => mark.IsFilled);
        }

        // Ayrı imza ve kaşe kutuları varsa birindeki iz diğerini doğrulamaz.
        var combined = Marks.Where(mark => mark.Owner == Ek16MarkOwner.Employer
            && mark.Kind == Ek16MarkKind.SignatureOrStamp).ToArray();
        bool? stamp = Filled(Ek16MarkOwner.Employer, Ek16MarkKind.Stamp);
        bool? signature = Filled(Ek16MarkOwner.Employer, Ek16MarkKind.Signature);
        if (combined.Length > 0)
        {
            bool filled = combined.Any(mark => mark.IsFilled);
            signature ??= filled;
            if (!stamp.HasValue && (!filled || combined.Any(mark => mark.StampLikely)))
                stamp = filled;
        }

        // Yetkilinin adı, unvanı ve iletişim bilgileri ayrıca yönetici tarafından incelenir.
        bool? employerComplete = Fields.Any(field => field.Status == OcrFieldStatus.Empty
            && field.Field is nameof(ScannedDocumentFields.CompanyName) or nameof(ScannedDocumentFields.EngineerCount))
            ? false : null;

        return new DocumentApprovalFields(Filled(Ek16MarkOwner.Student), Filled(Ek16MarkOwner.Advisor),
            employerComplete, stamp, signature);
    }
}
