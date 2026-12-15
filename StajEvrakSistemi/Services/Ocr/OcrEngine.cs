using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services.Ocr;

/// <summary>OCR motoruna verilen sayfa görüntüsü (PNG).</summary>
public sealed record OcrImage(byte[] Png, int Width, int Height);

/// <summary>Motorun tanıdığı kelime. Confidence 0-1 arasıdır.</summary>
public sealed record OcrWord(string Text, OcrBox Box, double Confidence);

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
