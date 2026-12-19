using OpenCvSharp;
using Sdcb.PaddleInference;
using Sdcb.PaddleOCR;
using Sdcb.PaddleOCR.Models.Local;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services.Ocr;

/// <summary>
/// Bilgisayarda çalışan PaddleOCR PP-OCRv5 motoru (Latin alfabesi modeli, Türkçe harfler dahil).
/// İnternet ve hesap gerektirmez. Derin öğrenme tabanlı tanıyıcı el yazısı rakam, tarih ve kısa sözcüklerde
/// Tesseract'tan belirgin biçimde daha iyidir; telefon fotoğrafındaki gölge ve parlamaya da dayanıklıdır.
/// Bitişik el yazısıyla yazılmış adlarda güven yine düşük kalabilir; o alanlar okuyucu tarafından işaretlenir.
/// </summary>
public sealed class PaddleOcrEngine : OcrEngine
{
    private readonly object _sync = new();
    private readonly PaddleOcrAll _ocr;

    public PaddleOcrEngine()
    {
        _ocr = new PaddleOcrAll(LocalFullModels.LatinV5, PaddleDevice.Mkldnn())
        {
            AllowRotateDetection = true,
            Enable180Classification = false
        };
    }

    public override string Name => "PaddleOCR PP-OCRv5 (Latin)";

    public override bool SupportsHandwriting => true;

    public override bool NeedsPreprocessedImage => false;

    public override Task<OcrPage> RecognizeAsync(OcrImage image, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var mat = Cv2.ImDecode(image.Png, ImreadModes.Color);
        PaddleOcrResult result;
        // Paddle tahmin nesneleri iş parçacığı güvenli değildir; tek motor sırayla kullanılır.
        lock (_sync)
            result = _ocr.Run(mat);
        return Task.FromResult(new OcrPage(image.Width, image.Height,
            result.Regions.SelectMany(ToWords).ToArray()));
    }

    /// <summary>
    /// Paddle satır (bölge) döndürür; Ek-16 okuyucusu kelime bekler. Satır boşluklardan bölünür ve her kelimeye
    /// satır kutusunun harf sayısıyla orantılı bir parçası verilir. Güven satırın güvenidir.
    /// </summary>
    private static IEnumerable<OcrWord> ToWords(PaddleOcrResultRegion region)
    {
        string text = region.Text?.Trim() ?? "";
        if (text.Length == 0)
            yield break;
        var rect = region.Rect.BoundingRect();
        double confidence = double.IsNaN(region.Score) ? 0 : Math.Clamp(region.Score, 0, 1);
        double perChar = (double)rect.Width / text.Length;
        int index = 0;
        foreach (string word in text.Split(' '))
        {
            if (word.Length > 0)
            {
                int x = rect.X + (int)Math.Round(index * perChar);
                int width = Math.Max(1, (int)Math.Round(word.Length * perChar));
                yield return new OcrWord(word, new OcrBox(x, rect.Y, width, rect.Height), confidence, LineStart: index == 0);
            }
            index += word.Length + 1;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            lock (_sync)
                _ocr.Dispose();
    }
}
