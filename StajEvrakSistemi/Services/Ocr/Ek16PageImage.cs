using Docnet.Core;
using Docnet.Core.Models;
using StajEvrakSistemi.Models;
using Tesseract;

namespace StajEvrakSistemi.Services.Ocr;

/// <summary>
/// OCR öncesi hazırlanmış tek sayfa: ölçeklenmiş, eğimi düzeltilmiş gri görüntü, ikili (siyah-beyaz) görüntü
/// ve varsa renkli görüntü. Bölgelerdeki mürekkep oranı buradan ölçülür.
/// </summary>
public sealed class Ek16PageImage : IDisposable
{
    /// <summary>Okuma için hedeflenen sayfa genişliği (A4, yaklaşık 300 dpi).</summary>
    public const int TargetWidth = 2480;
    private const int MaxPages = 4;
    private static readonly object PdfLock = new();

    private readonly Pix? _color;
    private readonly Pix _gray;
    private readonly Pix _lined;
    private readonly Pix _binary;

    /// <summary>
    /// Kısa kenarı bundan küçük görüntülerde (A4 için yaklaşık 110 dpi altı) yazılar güvenilir okunamaz.
    /// Bu görüntüler OCR'a gönderilmez; okuma uzun sürer ve gürültüden yanlış sonuç üretir.
    /// </summary>
    public const int MinimumShortSide = 900;

    private Ek16PageImage(Pix? color, Pix gray, Pix lined, Pix binary, double skewDegrees, double scale, int sourceShortSide)
    {
        _color = color;
        _gray = gray;
        _lined = lined;
        _binary = binary;
        SkewDegrees = skewDegrees;
        Scale = scale;
        SourceShortSide = sourceShortSide;
    }

    public int Width => _gray.Width;
    public int Height => _gray.Height;

    /// <summary>Özgün görüntünün kısa kenarı (piksel).</summary>
    public int SourceShortSide { get; }

    /// <summary>Çözünürlük OCR için yeterli mi?</summary>
    public bool HasEnoughResolution => SourceShortSide >= MinimumShortSide;

    /// <summary>Düzeltilen eğim açısı (derece).</summary>
    public double SkewDegrees { get; }

    /// <summary>Özgün görüntüye göre uygulanan ölçek.</summary>
    public double Scale { get; }

    /// <summary>Taranmış PDF, JPEG veya PNG dosyasının sayfalarını hazırlar.</summary>
    public static IReadOnlyList<Ek16PageImage> Load(string path, string format)
    {
        var pages = new List<Ek16PageImage>();
        try
        {
            if (format == "pdf")
                foreach (byte[] bitmap in RenderPdf(path))
                    pages.Add(Prepare(Pix.LoadFromMemory(bitmap)));
            else
                pages.Add(Prepare(Pix.LoadFromFile(path)));
        }
        catch
        {
            foreach (var page in pages)
                page.Dispose();
            throw;
        }
        return pages;
    }

    /// <summary>
    /// Motorlara gönderilecek PNG. Varsayılan gri görüntüdür; <paramref name="binary"/> ise yerel eşikle
    /// siyah-beyaza çevrilmiş görüntü gönderilir (koyu zemin, gölge veya parlama olan telefon fotoğrafları).
    /// </summary>
    /// <param name="original">Süzgeçsiz, çizgileri silinmemiş görüntü (renkliyse renkli); derin öğrenme motorları için.</param>
    public OcrImage ToOcrImage(bool binary = false, bool original = false)
    {
        string file = Path.Combine(Path.GetTempPath(), $"ek16-ocr-{Guid.NewGuid():N}.png");
        try
        {
            (binary ? _binary : original ? _color ?? _lined : _gray).Save(file, ImageFormat.Png);
            return new OcrImage(File.ReadAllBytes(file), Width, Height);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>Tanılama: hazırlanmış gri ve ikili görüntüyü PNG olarak kaydeder.</summary>
    public void SaveDiagnostics(string pathWithoutExtension)
    {
        _gray.Save(pathWithoutExtension + "-gri.png", ImageFormat.Png);
        _binary.Save(pathWithoutExtension + "-ikili.png", ImageFormat.Png);
    }

    /// <summary>
    /// Bölgedeki mürekkep oranını ölçer. Basılı yazı kutuları, uzun yatay/dikey çizgiler (tablo kenarları)
    /// ve tek başına kalan lekeler sayılmaz.
    /// </summary>
    /// <param name="dropLines">
    /// Bölgenin yüksekliğinin/genişliğinin %40'ından fazlasını kaplayan sütun ve satırlar da silinir: telefon
    /// fotoğrafında kesikli kalan tablo çizgisi boş hücreyi "dolu" gösterir.
    /// </param>
    public unsafe InkMeasurement MeasureInk(OcrBox region, IEnumerable<OcrBox> excluded, bool dropLines = false)
    {
        var box = Clip(region);
        int w = box.Width, h = box.Height;
        if (w < 4 || h < 4)
            return new InkMeasurement(0, 0);

        var ink = new bool[w * h];
        var data = _binary.GetData();
        for (int y = 0; y < h; y++)
        {
            uint* line = (uint*)data.Data + (box.Y + y) * data.WordsPerLine;
            for (int x = 0; x < w; x++)
                ink[y * w + x] = PixData.GetDataBit(line, box.X + x) == 1;
        }

        foreach (var cut in excluded)
        {
            if (!cut.Intersects(box))
                continue;
            for (int y = Math.Max(cut.Y - 2, box.Y); y < Math.Min(cut.Bottom + 2, box.Bottom); y++)
                for (int x = Math.Max(cut.X - 2, box.X); x < Math.Min(cut.Right + 2, box.Right); x++)
                    ink[(y - box.Y) * w + (x - box.X)] = false;
        }

        RemoveLongRuns(ink, w, h, Math.Max(60, (int)(w * 0.35)), horizontal: true);
        RemoveLongRuns(ink, w, h, Math.Max(60, (int)(h * 0.35)), horizontal: false);
        if (dropLines)
        {
            // Fotoğrafta tablo kenarı dalgalı ve kesik kalır: ±1 piksel toleransla 60 pikselden uzun düz
            // parçalar da çizgidir (el yazısında bu uzunlukta düz yatay çizgi nadirdir).
            var mask = new bool[w * h];
            MarkRuns(ink, mask, w, h, 60, horizontal: true);
            MarkRuns(ink, mask, w, h, Math.Max(40, (int)(h * 0.6)), horizontal: false);
            for (int i = 0; i < ink.Length; i++)
                ink[i] &= !mask[i];
            for (int x = 0; x < w; x++)
            {
                int filled = 0;
                for (int y = 0; y < h; y++)
                    filled += ink[y * w + x] ? 1 : 0;
                if (filled > h * 0.4)
                    for (int y = 0; y < h; y++)
                        ink[y * w + x] = false;
            }
            for (int y = 0; y < h; y++)
            {
                int filled = 0;
                for (int x = 0; x < w; x++)
                    filled += ink[y * w + x] ? 1 : 0;
                if (filled > w * 0.4)
                    for (int x = 0; x < w; x++)
                        ink[y * w + x] = false;
            }
        }

        int count = 0, stampColored = 0;
        var colorData = _color?.GetData();
        for (int y = 1; y < h - 1; y++)
        {
            uint* colorLine = colorData is null ? null : (uint*)colorData.Data + (box.Y + y) * colorData.WordsPerLine;
            for (int x = 1; x < w - 1; x++)
            {
                if (!ink[y * w + x])
                    continue;
                int neighbours = 0;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                        if ((dx != 0 || dy != 0) && ink[(y + dy) * w + x + dx])
                            neighbours++;
                if (neighbours < 3)
                    continue; // tek başına leke
                count++;
                if (colorLine is not null && IsStampColor(PixData.GetDataFourByte(colorLine, box.X + x)))
                    stampColored++;
            }
        }

        double area = (double)w * h;
        return new InkMeasurement(count / area, stampColored / area);
    }

    /// <summary>Kaşe mürekkebi genelde kırmızı, mor veya pembedir; mavi/siyah imzadan ayrılır.</summary>
    private static bool IsStampColor(uint rgba)
    {
        int r = (int)(rgba >> 24) & 0xFF, g = (int)(rgba >> 16) & 0xFF, b = (int)(rgba >> 8) & 0xFF;
        int max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        return max - min > 50 && r > g + 35 && r + 20 >= b;
    }

    private static void RemoveLongRuns(bool[] ink, int w, int h, int minRun, bool horizontal)
    {
        int outer = horizontal ? h : w, inner = horizontal ? w : h;
        for (int o = 0; o < outer; o++)
        {
            int start = -1;
            for (int i = 0; i <= inner; i++)
            {
                bool on = i < inner && ink[horizontal ? o * w + i : i * w + o];
                if (on && start < 0)
                    start = i;
                else if (!on && start >= 0)
                {
                    if (i - start >= minRun)
                        for (int k = start; k < i; k++)
                            ink[horizontal ? o * w + k : k * w + o] = false;
                    start = -1;
                }
            }
        }
    }

    /// <summary>Bölgeyi sayfa sınırlarına kırpar.</summary>
    public OcrBox Clip(OcrBox box) => OcrBox.FromEdges(Math.Clamp(box.X, 0, Width), Math.Clamp(box.Y, 0, Height),
        Math.Clamp(box.Right, 0, Width), Math.Clamp(box.Bottom, 0, Height));

    private static Ek16PageImage Prepare(Pix source)
    {
        Pix? color = null, gray = null, lined = null, deskewed = null, binary = null;
        double skew = 0;
        int shortSide = Math.Min(source.Width, source.Height);
        try
        {
            double scale = source.Width < 1800 ? Math.Min(3.0, (double)TargetWidth / source.Width)
                : source.Width > 3600 ? (double)TargetWidth / source.Width : 1.0;

            // Gürültü (tuz-biber, JPEG lekeleri) büyütmeden önce, özgün çözünürlükte medyan süzgeçle temizlenir;
            // büyütme sonrası lekeler de büyüyeceği için süzgeç etkisiz kalırdı.
            using (var sourceGray = source.Depth == 32 ? source.ConvertRGBToGray()
                       : source.Depth == 8 ? source.Clone() : source.ConvertTo8(0))
            using (var filtered = Median3(sourceGray))
                gray = scale == 1.0 ? filtered.Clone() : filtered.Scale((float)scale, (float)scale);
            if (source.Depth == 32)
                color = scale == 1.0 ? source.Clone() : source.Scale((float)scale, (float)scale);

            StretchContrast(gray);

            // Eğim Leptonica ile bulunur; gri ve renkli görüntü aynı açıyla döndürülür.
            using (gray.Deskew(out Scew scew))
            {
                double angle = scew.Confidence >= 2.0 && Math.Abs(scew.Angle) >= 0.1 ? scew.Angle : 0;
                if (angle != 0)
                {
                    float radians = (float)(angle * Math.PI / 180);
                    deskewed = gray.Rotate(radians, RotationMethod.AreaMap, RotationFill.White, gray.Width, gray.Height);
                    gray.Dispose();
                    gray = deskewed;
                    deskewed = null;
                    if (color is not null)
                    {
                        var rotated = color.Rotate(radians, RotationMethod.AreaMap, RotationFill.White, color.Width, color.Height);
                        color.Dispose();
                        color = rotated;
                    }
                }
                skew = angle;
            }

            binary = gray.BinarizeOtsuAdaptiveThreshold(300, 300, 10, 10, 0.1f);
            lined = gray.Clone();
            RemoveTableLines(gray, binary);
            return new Ek16PageImage(color, gray, lined, binary, skew, scale, shortSide);
        }
        catch
        {
            color?.Dispose();
            gray?.Dispose();
            lined?.Dispose();
            deskewed?.Dispose();
            binary?.Dispose();
            throw;
        }
        finally
        {
            source.Dispose();
        }
    }

    /// <summary>
    /// Form tablosunun yatay ve dikey çizgilerini siler. Çizgiler Tesseract'ın sayfa düzeni analizini bozar
    /// ve hücre içindeki yazıların atlanmasına yol açar. Uzun düz mürekkep koşuları çizgi kabul edilir;
    /// gri görüntüde beyaza boyanır, ikili görüntüden çıkarılır.
    /// </summary>
    private static unsafe void RemoveTableLines(Pix gray, Pix binary)
    {
        int w = binary.Width, h = binary.Height;
        var ink = new bool[w * h];
        var bin = binary.GetData();
        for (int y = 0; y < h; y++)
        {
            uint* line = (uint*)bin.Data + y * bin.WordsPerLine;
            for (int x = 0; x < w; x++)
                ink[y * w + x] = PixData.GetDataBit(line, x) == 1;
        }

        var mask = new bool[w * h];
        MarkRuns(ink, mask, w, h, Math.Max(160, w / 8), horizontal: true);
        MarkRuns(ink, mask, w, h, Math.Max(100, h / 30), horizontal: false);

        var grayData = gray.GetData();
        for (int y = 0; y < h; y++)
        {
            uint* binLine = (uint*)bin.Data + y * bin.WordsPerLine;
            for (int x = 0; x < w; x++)
            {
                if (!mask[y * w + x])
                    continue;
                PixData.SetDataBit(binLine, x, 0);
                // Kenar yumuşatmasından kalan gri pikseller de silinsin diye çizginin çevresi boyanır.
                for (int dy = -2; dy <= 2; dy++)
                {
                    int yy = y + dy;
                    if (yy < 0 || yy >= h)
                        continue;
                    uint* grayLine = (uint*)grayData.Data + yy * grayData.WordsPerLine;
                    for (int dx = -1; dx <= 1; dx++)
                        if (x + dx >= 0 && x + dx < w)
                            PixData.SetDataByte(grayLine, x + dx, 255);
                }
            }
        }
    }

    /// <summary>8 bit gri görüntüye 3x3 medyan süzgeç uygular.</summary>
    private static unsafe Pix Median3(Pix gray)
    {
        int w = gray.Width, h = gray.Height;
        var source = new byte[w * h];
        var input = gray.GetData();
        for (int y = 0; y < h; y++)
        {
            uint* line = (uint*)input.Data + y * input.WordsPerLine;
            for (int x = 0; x < w; x++)
                source[y * w + x] = (byte)PixData.GetDataByte(line, x);
        }

        var result = Pix.Create(w, h, 8);
        var output = result.GetData();
        Span<byte> window = stackalloc byte[9];
        for (int y = 0; y < h; y++)
        {
            uint* line = (uint*)output.Data + y * output.WordsPerLine;
            for (int x = 0; x < w; x++)
            {
                int n = 0;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                        window[n++] = source[Math.Clamp(y + dy, 0, h - 1) * w + Math.Clamp(x + dx, 0, w - 1)];
                window.Sort();
                PixData.SetDataByte(line, x, window[4]);
            }
        }
        return result;
    }

    /// <summary>
    /// Uzun düz koşuları çizgi olarak işaretler. Eğim düzeltmesinden kalan küçük açı çizgiyi merdiven gibi
    /// kırar; bu yüzden koşu, komşu iki satır/sütun da hesaba katılarak (±1 piksel) aranır.
    /// </summary>
    private static void MarkRuns(bool[] ink, bool[] mask, int w, int h, int minRun, bool horizontal)
    {
        int outer = horizontal ? h : w, inner = horizontal ? w : h;
        bool At(int o, int i) => o >= 0 && o < outer && ink[horizontal ? o * w + i : i * w + o];
        for (int o = 0; o < outer; o++)
        {
            int start = -1;
            for (int i = 0; i <= inner; i++)
            {
                bool on = i < inner && (At(o - 1, i) || At(o, i) || At(o + 1, i));
                if (on && start < 0)
                    start = i;
                else if (!on && start >= 0)
                {
                    if (i - start >= minRun)
                        for (int k = start; k < i; k++)
                            if (At(o, k))
                                mask[horizontal ? o * w + k : k * w + o] = true;
                    start = -1;
                }
            }
        }
    }

    /// <summary>Soluk taramalarda gri tonları %1-%99 aralığından tam aralığa yayar.</summary>
    private static unsafe void StretchContrast(Pix gray)
    {
        var data = gray.GetData();
        var histogram = new long[256];
        for (int y = 0; y < gray.Height; y++)
        {
            uint* line = (uint*)data.Data + y * data.WordsPerLine;
            for (int x = 0; x < gray.Width; x++)
                histogram[PixData.GetDataByte(line, x)]++;
        }

        long total = (long)gray.Width * gray.Height, sum = 0;
        int low = 0, high = 255;
        for (int v = 0; v < 256; v++)
            if ((sum += histogram[v]) >= total / 100) { low = v; break; }
        sum = 0;
        for (int v = 255; v >= 0; v--)
            if ((sum += histogram[v]) >= total / 100) { high = v; break; }
        if (high - low < 40 || low < 10 && high > 245)
            return; // zaten yeterli kontrast var

        for (int y = 0; y < gray.Height; y++)
        {
            uint* line = (uint*)data.Data + y * data.WordsPerLine;
            for (int x = 0; x < gray.Width; x++)
            {
                int v = (int)PixData.GetDataByte(line, x);
                PixData.SetDataByte(line, x, (uint)Math.Clamp((v - low) * 255 / (high - low), 0, 255));
            }
        }
    }

    /// <summary>Taranmış PDF sayfalarını 300 dpi beyaz zeminli 24 bit BMP olarak çizer.</summary>
    private static List<byte[]> RenderPdf(string path)
    {
        var bitmaps = new List<byte[]>();
        lock (PdfLock)
        {
            using var reader = DocLib.Instance.GetDocReader(path, new PageDimensions(300.0 / 72.0));
            int count = Math.Min(reader.GetPageCount(), MaxPages);
            for (int index = 0; index < count; index++)
            {
                using var page = reader.GetPageReader(index);
                bitmaps.Add(ToBmp(page.GetImage(), page.GetPageWidth(), page.GetPageHeight()));
            }
        }
        return bitmaps;
    }

    private static byte[] ToBmp(byte[] bgra, int width, int height)
    {
        int stride = (width * 3 + 3) & ~3;
        int size = 54 + stride * height;
        var bmp = new byte[size];
        void Int(int offset, int value) => BitConverter.GetBytes(value).CopyTo(bmp, offset);
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        Int(2, size);
        Int(10, 54);
        Int(14, 40);
        Int(18, width);
        Int(22, height);
        bmp[26] = 1;
        bmp[28] = 24;
        Int(34, stride * height);
        for (int y = 0; y < height; y++)
        {
            int row = 54 + (height - 1 - y) * stride; // BMP satırları alttan üste
            for (int x = 0; x < width; x++)
            {
                int s = (y * width + x) * 4;
                int a = bgra[s + 3];
                for (int c = 0; c < 3; c++)
                    bmp[row + x * 3 + c] = (byte)((bgra[s + c] * a + 255 * (255 - a)) / 255); // beyaz zemine bindir
            }
        }
        return bmp;
    }

    public void Dispose()
    {
        _color?.Dispose();
        _gray.Dispose();
        _lined.Dispose();
        _binary.Dispose();
    }
}

/// <summary>Bölgedeki mürekkep oranı ve kaşe rengindeki piksel oranı (0-1).</summary>
public readonly record struct InkMeasurement(double InkRatio, double StampColorRatio);
