using StajEvrakSistemi.Models;
using Tesseract;

namespace StajEvrakSistemi.Services.Ocr;

/// <summary>
/// Bilgisayarda çalışan Tesseract 5 (LSTM) motoru. İnternet ve hesap gerektirmez. Türkçe ve İngilizce
/// dil verisi tessdata klasöründen yüklenir. Basılı yazıda güçlüdür, el yazısında güveni düşük kalabilir;
/// düşük güvenli alanlar okuyucu tarafından işaretlenir.
/// </summary>
public sealed class TesseractOcrEngine : OcrEngine
{
    private readonly string _dataPath;
    private readonly string _languages;
    private readonly object _sync = new();
    private TesseractEngine? _engine;

    public TesseractOcrEngine(string dataPath, string languages = "tur+eng")
    {
        _dataPath = dataPath;
        _languages = languages;
    }

    public override string Name => $"Tesseract 5 ({_languages})";

    public override bool SupportsHandwriting => false;

    /// <summary>Dil verisi dosyaları klasörde mevcut mu?</summary>
    public bool IsInstalled => _languages.Split('+')
        .All(language => File.Exists(Path.Combine(_dataPath, language + ".traineddata")));

    public override Task<OcrPage> RecognizeAsync(OcrImage image, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsInstalled)
            throw new InvalidOperationException($"Tesseract dil verisi bulunamadı: {_dataPath}");

        // TesseractEngine iş parçacığı güvenli değildir; tek motor sırayla kullanılır.
        lock (_sync)
        {
            _engine ??= CreateEngine();
            using var pix = Pix.LoadFromMemory(image.Png);
            using var page = _engine.Process(pix, PageSegMode.SparseText);
            return Task.FromResult(new OcrPage(image.Width, image.Height, ReadWords(page)));
        }
    }

    private TesseractEngine CreateEngine()
    {
        var engine = new TesseractEngine(_dataPath, _languages, EngineMode.LstmOnly);
        // Form hücrelerinde sözlük dışı değerler (numara, e-posta) çok; sözlük düzeltmesi kapatılır.
        engine.SetVariable("load_system_dawg", "0");
        engine.SetVariable("load_freq_dawg", "0");
        engine.SetVariable("preserve_interword_spaces", "1");
        return engine;
    }

    private static List<OcrWord> ReadWords(Page page)
    {
        var words = new List<OcrWord>();
        using var iterator = page.GetIterator();
        iterator.Begin();
        do
        {
            string? text = iterator.GetText(PageIteratorLevel.Word)?.Trim();
            if (string.IsNullOrEmpty(text) || !iterator.TryGetBoundingBox(PageIteratorLevel.Word, out Rect box))
                continue;
            float confidence = iterator.GetConfidence(PageIteratorLevel.Word);
            words.Add(new OcrWord(text, new OcrBox(box.X1, box.Y1, box.Width, box.Height),
                Math.Clamp(confidence / 100.0, 0, 1)));
        }
        while (iterator.Next(PageIteratorLevel.Word));
        return words;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            lock (_sync)
            {
                _engine?.Dispose();
                _engine = null;
            }
    }
}
