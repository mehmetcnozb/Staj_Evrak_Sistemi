using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services.Ocr;

/// <summary>OCR motoruna verilen sayfa görüntüsü (PNG).</summary>
public sealed record OcrImage(byte[] Png, int Width, int Height);

/// <summary>
/// Motorun tanıdığı kelime. Confidence 0-1 arasıdır. <paramref name="LineStart"/>: motor kelimeyi yeni bir metin
/// satırının (bölgenin) ilk kelimesi olarak verdi; tablo hücresindeki etiket böyle başlar.
/// </summary>
public sealed record OcrWord(string Text, OcrBox Box, double Confidence, bool LineStart = false);

/// <summary>Bir sayfanın tanıma sonucu.</summary>
public sealed record OcrPage(int Width, int Height, IReadOnlyList<OcrWord> Words);

/// <summary>
/// Görüntüden metin tanıyan motorların ortak sözleşmesi. Ek-16 okuyucusu hangi motorun kullanıldığını bilmez:
/// yerel Tesseract veya el yazısında daha güçlü bulut motoru aynı şekilde çağrılır.
/// </summary>
public abstract class OcrEngine : IDisposable
{
    /// <summary>Rapor ve kayıtlarda görünen motor adı.</summary>
    public abstract string Name { get; }

    /// <summary>Motor el yazısı tanıma (HTR) için eğitilmiş mi?</summary>
    public abstract bool SupportsHandwriting { get; }

    /// <summary>
    /// Ön işlenmiş görüntü (medyan süzgeç, kontrast germe, tablo çizgisi silme) mi istenir? Tesseract buna
    /// ihtiyaç duyar. Derin öğrenme motorları özgün renkli görüntüde daha iyidir: süzgeç ve çizgi silme
    /// ince el yazısı rakamlarını bozar ("2026" -> "226"). Görüntü yine eğimi düzeltilmiş ve aynı ölçektedir.
    /// </summary>
    public virtual bool NeedsPreprocessedImage => true;

    /// <summary>Sayfadaki kelimeleri konumları ve güven değerleriyle döndürür.</summary>
    public abstract Task<OcrPage> RecognizeAsync(OcrImage image, CancellationToken cancellationToken = default);

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
    }

    public override string ToString() => Name;
}
