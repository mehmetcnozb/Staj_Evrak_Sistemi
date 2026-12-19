using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services.Ocr;

/// <summary>
/// Taranmış PDF, JPEG ve PNG Ek-16 belgelerini OCR ile okur.
/// 1) Sayfa ölçeklenir, eğimi düzeltilir. 2) OCR motoru kelimeleri konumlarıyla döndürür.
/// 3) Ek-16 şablonundaki basılı etiketler (ör. "T.C. Kimlik No") bulunur; her etiketin sağındaki hücre
/// değer bölgesidir. 4) Bölgedeki kelimeler birleştirilir, güven ve mürekkep oranına göre alan
/// okundu / düşük güven / okunamadı / boş olarak işaretlenir. 5) "İmza", "Kaşe" etiketlerinden
/// onay bölgeleri çıkarılır ve mürekkep oranıyla dolu/boş kararı verilir.
/// </summary>
public sealed class Ek16OcrReader
{
    private const int CacheLimit = 32;
    private static readonly string[] SignatureKeys = ["imza", "imzasi", "imzalar"];
    private static readonly string[] StampKeys = ["kase", "kasesi", "muhur", "muhuru"];
    private static readonly string[] JoinKeys = ["ve", "veya"];
    private static readonly (string Key, Ek16MarkOwner Owner)[] OwnerKeys =
    [
        ("ogrenci", Ek16MarkOwner.Student), ("student", Ek16MarkOwner.Student),
        ("danisman", Ek16MarkOwner.Advisor), ("komisyon", Ek16MarkOwner.Advisor), ("advisor", Ek16MarkOwner.Advisor),
        ("isveren", Ek16MarkOwner.Employer), ("isyeri", Ek16MarkOwner.Employer), ("yetkili", Ek16MarkOwner.Employer),
        ("firma", Ek16MarkOwner.Employer), ("employer", Ek16MarkOwner.Employer)
    ];

    private readonly OcrEngine _engine;
    private readonly double _minConfidence;
    private readonly ILogger<Ek16OcrReader> _logger;
    private readonly ConcurrentDictionary<string, Lazy<Task<Ek16OcrResult>>> _cache = new();

    public Ek16OcrReader(OcrEngine engine, ILogger<Ek16OcrReader> logger, double minConfidence = 0.6)
    {
        _engine = engine;
        _logger = logger;
        _minConfidence = minConfidence;
    }

    public string EngineName => _engine.Name;

    /// <summary>Belge görüntü biçiminde mi (OCR gerektirir)?</summary>
    public static bool IsImageFormat(string? format) => format is "jpg" or "jpeg" or "png";

    /// <summary>
    /// Belgeyi okur. Aynı dosya için sonuç bellekte tutulur; dosya değişirse yeniden okunur.
    /// </summary>
    public Task<Ek16OcrResult> ReadAsync(Ek16Document document, CancellationToken cancellationToken = default)
    {
        var info = new FileInfo(document.FilePath);
        string key = $"{document.Id}|{info.FullName}|{info.LastWriteTimeUtc.Ticks}|{info.Length}";
        if (_cache.Count >= CacheLimit)
            _cache.Clear();
        var entry = _cache.GetOrAdd(key, _ => new Lazy<Task<Ek16OcrResult>>(
            () => ReadUncachedAsync(document.Id, document.FilePath, document.FileFormat, CancellationToken.None)));
        var task = entry.Value;
        if (task.IsFaulted || task.IsCanceled)
            _cache.TryRemove(key, out _);
        return task.WaitAsync(cancellationToken);
    }

    /// <summary>Dosya yolundan okur (önbelleksiz). Testler ve komut satırı için.</summary>
    public async Task<Ek16OcrResult> ReadUncachedAsync(int documentId, string path, string format,
        CancellationToken cancellationToken = default)
    {
        var pages = Ek16PageImage.Load(path, format.ToLowerInvariant());
        try
        {
            var fields = new Dictionary<string, Ek16FieldReading>(StringComparer.Ordinal);
            var marks = new List<Ek16MarkRegion>();
            string? warning = null;
            for (int index = 0; index < pages.Count; index++)
            {
                var page = pages[index];
                if (!page.HasEnoughResolution)
                {
                    warning = $"Görüntü çözünürlüğü OCR için çok düşük ({page.SourceShortSide} piksel). "
                        + "Belgeyi en az 150 dpi ile tarayın veya daha yakından, net bir fotoğraf çekin.";
                    continue;
                }
                var ocr = await _engine.RecognizeAsync(page.ToOcrImage(original: !_engine.NeedsPreprocessedImage), cancellationToken);
                var layout = new PageLayout(ocr);
                // Telefon fotoğrafında koyu zemin, gölge ve poşet parlaması motorun kendi eşiklemesini bozar;
                // gri görüntüde form etiketleri bulunamazsa yerel eşikli siyah-beyaz görüntü denenir.
                if (layout.Labels.Count < MinLabelsForGray)
                {
                    var retry = new PageLayout(await _engine.RecognizeAsync(page.ToOcrImage(binary: true), cancellationToken));
                    if (retry.Labels.Count > layout.Labels.Count)
                        layout = retry;
                }
                foreach (var reading in ReadFields(page, layout, index))
                    if (!fields.TryGetValue(reading.Field, out var known) || Rank(reading) > Rank(known))
                        fields[reading.Field] = reading;
                marks.AddRange(ReadMarks(page, layout, index));
            }

            foreach (var (code, name) in Ek16TextParser.FieldNames)
                if (!Ek16TextParser.OptionalFields.Contains(code) && !fields.ContainsKey(name))
                    fields[name] = new Ek16FieldReading(name, "", null, 0, OcrFieldStatus.NotFound, -1, null);

            var ordered = Ek16TextParser.FieldNames.Values.Distinct()
                .Where(fields.ContainsKey).Select(name => fields[name]).ToArray();
            var result = new Ek16OcrResult(documentId, _engine.Name, pages.Count,
                pages.Select(page => Math.Round(page.SkewDegrees, 2)).ToArray(), ordered, marks,
                ToScannedFields(ordered), DateTime.UtcNow) { QualityWarning = warning };
            _logger.LogInformation("Ek-16 {DocumentId} OCR: {Read} alan okundu, {Attention} alan kontrol bekliyor, {Marks} onay bölgesi.",
                documentId, ordered.Count(f => f.Status == OcrFieldStatus.Read), result.UnreadableFields.Count, marks.Count);
            return result;
        }
        finally
        {
            foreach (var page in pages)
                page.Dispose();
        }
    }

    private const int MinLabelsForGray = 6;

    private static int Rank(Ek16FieldReading reading) => reading.Status switch
    {
        OcrFieldStatus.Read => 4,
        OcrFieldStatus.LowConfidence => 3,
        OcrFieldStatus.Unreadable => 2,
        OcrFieldStatus.Empty => 1,
        _ => 0
    };

    /// <summary>Yalnızca güvenle okunan alanlar doğrulama modeline aktarılır.</summary>
    private static ScannedDocumentFields ToScannedFields(IEnumerable<Ek16FieldReading> fields)
    {
        var text = new StringBuilder();
        foreach (var field in fields.Where(field => field.Status == OcrFieldStatus.Read && field.Value is not null))
            // Bölüme göre çözülmüş alan şablondaki adıyla verilir (firma bölümündeki "Adı" -> "İşyeri Adı").
            text.Append(Ek16TextParser.CanonicalLabel(field.Field)).Append(": ").Append(field.Value).Append('\n');
        return Ek16TextParser.Parse(text.ToString());
    }

    private IEnumerable<Ek16FieldReading> ReadFields(Ek16PageImage page, PageLayout layout, int pageIndex)
    {
        var labels = layout.Labels;
        var labelWords = labels.SelectMany(label => label.Words).ToHashSet();
        var printed = layout.Words.Where(word => labelWords.Contains(word)).Select(word => word.Box).ToArray();

        // Resmi Ek-16'da aynı etiket öğrenci, firma ve yetkili bölümlerinde tekrar eder; bölüm başlıklarına göre ayrılır.
        var headings = layout.Rows
            .Select(row => (Y: row.Average(word => word.Box.CenterY), Section: HeadingOf(row)))
            .Where(row => row.Section is not null).ToArray();

        foreach (var label in labels)
        {
            // "ÖĞRENCİNİN ONAYI" gibi başlık satırındaki sözcükler etiket sayılmaz ("Öğrenci No" ile karışır).
            if (headings.Any(heading => Math.Abs(heading.Y - label.Box.CenterY) < layout.LineHeight * 0.6))
                continue;
            var section = headings.LastOrDefault(heading => heading.Y < label.Box.CenterY).Section
                          ?? Ek16TextParser.Section.Student;
            string? field = Ek16TextParser.Resolve(section, label.Field);
            if (field is null)
                continue; // yalnızca komşu değer bölgesinin sınırı olarak kullanılır
            if (field == "healthAid")
            {
                // Resmi formda statü yazılmaz, 1-6 kutucuklarından biri işaretlenir; açıklama metni değer değildir.
                if (ReadCheckbox(page, layout, label) is { } box)
                    yield return new Ek16FieldReading(Ek16TextParser.FieldNames[field], label.Text, box.Value,
                        box.Confidence, OcrFieldStatus.Read, pageIndex, box.Region);
                continue;
            }

            // Değer bölgesi: etiketin sağından, aynı satırdaki bir sonraki etikete (veya sayfa kenarına) kadar.
            double band = Math.Max(label.Box.Height, layout.LineHeight) * 0.75;
            int top = (int)(label.Box.CenterY - band), bottom = (int)(label.Box.CenterY + band);
            int left = label.Box.Right + 4;
            int right = labels.Where(other => other != label && other.Box.X > label.Box.Right
                        && Math.Abs(other.Box.CenterY - label.Box.CenterY) < band)
                    .Select(other => other.Box.X - 4).DefaultIfEmpty(page.Width - page.Width / 40).Min();
            // İki sütunlu tabloda sağdaki etiket bozuk okunup tanınamasa da yakın satırlardaki etiketler aynı
            // sütunda başlar; değer bölgesi o sütunu aşmaz ("Telefon No" değeri "Staj Bitiş Tarihi"ni almaz).
            right = labels.Where(other => other.Box.X > label.Box.Right + layout.LineHeight * 3
                        && Math.Abs(other.Box.CenterY - label.Box.CenterY) < layout.LineHeight * 5)
                    .Select(other => other.Box.X - 4).DefaultIfEmpty(right).Min();
            var region = page.Clip(OcrBox.FromEdges(left, top, right, bottom));

            var words = layout.Words
                .Where(word => !labelWords.Contains(word) && word.Box.X >= left - 2 && word.Box.X < right
                    && word.Box.CenterY > top && word.Box.CenterY < bottom && !IsNoise(word.Text)
                    // El yazısı satırın biraz üstüne/altına taşar; kelime aynı sütunda dikeyde daha yakın
                    // başka bir etiket varsa o etiketin değeridir (bir alttaki doğum tarihi ada karışmaz).
                    && !labels.Any(other => other != label
                        && (Math.Abs(other.Box.X - label.Box.X) < layout.LineHeight * 3
                            || other.Box.X < label.Box.Right && other.Box.Right > label.Box.X)
                        && Math.Abs(other.Box.CenterY - word.Box.CenterY) < Math.Abs(label.Box.CenterY - word.Box.CenterY)))
                .OrderBy(word => word.Box.X).ToArray();

            string? value = Clean(string.Join(' ', words.Select(word => word.Text)));
            double confidence = words.Length == 0 ? 0
                : words.Sum(word => word.Confidence * word.Text.Length) / words.Sum(word => word.Text.Length);
            OcrFieldStatus status;
            if (value is null)
            {
                var ink = page.MeasureInk(region, printed, dropLines: true);
                status = ink.InkRatio > 0.004 ? OcrFieldStatus.Unreadable : OcrFieldStatus.Empty;
                confidence = 0;
            }
            else
            {
                value = Ek16FieldFormat.Normalize(field, value);
                status = Ek16FieldFormat.Check(field, value) switch
                {
                    // Biçimi tutmayan değer, motor emin görünse de elle kontrol edilmeli.
                    FormatCheck.Invalid => OcrFieldStatus.LowConfidence,
                    // Kontrol hanesi tutan kimlik numarası gibi güçlü kanıt, düşük güveni telafi eder.
                    FormatCheck.Verified when confidence >= _minConfidence / 2 => OcrFieldStatus.Read,
                    _ => confidence >= _minConfidence ? OcrFieldStatus.Read : OcrFieldStatus.LowConfidence
                };
            }

            yield return new Ek16FieldReading(Ek16TextParser.FieldNames[field], label.Text, value,
                Math.Round(confidence, 3), status, pageIndex, region);
        }
    }

    /// <summary>
    /// Sağlık yardım statüsü kutucukları ("1-☐" ... "6-☐"): etiketin sağında ve altında, numarasıyla okunan
    /// kutuların her birindeki mürekkep ölçülür. Belirgin biçimde en çok mürekkebi olan kutu işaretlidir.
    /// Karar verilemezse alan döndürülmez; değer veri setinden alınır ve onayı engellemez.
    /// </summary>
    private static (string Value, double Confidence, OcrBox Region)? ReadCheckbox(Ek16PageImage page, PageLayout layout,
        LabelMatch label)
    {
        int lh = layout.LineHeight;
        var boxes = layout.Words
            .Where(word => word.Box.X > label.Box.Right && word.Box.Y > label.Box.Y - lh
                && word.Box.Y < label.Box.Bottom + lh * 12)
            .Select(word => (Word: word, Match: Regex.Match(word.Text, @"^([1-6])\s*[-.,_]?\s*.?$")))
            .Where(item => item.Match.Success)
            .GroupBy(item => item.Match.Groups[1].Value)
            .Select(group => group.OrderByDescending(item => item.Word.Box.X).First())
            .ToArray();
        if (boxes.Length < 4)
            return null;

        var inks = boxes.Select(item =>
        {
            var word = item.Word.Box;
            // Kutu numaranın sağındadır. Motorun satır kutusu yazının biraz üstünden başlar; ölçüm penceresi
            // bu yüzden aşağı kaydırılır ve komşu kutuya taşmaması için satır yüksekliğiyle sınırlanır.
            var region = page.Clip(OcrBox.FromEdges(word.X + word.Width / 3, word.CenterY - word.Height / 5,
                word.Right + word.Height / 2, word.Bottom + word.Height / 3));
            return (Digit: item.Match.Groups[1].Value, Region: region, Ink: page.MeasureInk(region, []).InkRatio);
        }).OrderByDescending(item => item.Ink).ToArray();

        // Basılı numara ve kutu her pencerede aynı mürekkebi bırakır; karşılaştırma ortanca kutunun üstündeki
        // fazlalıkla yapılır. İşaretli kutunun fazlalığı belirgin olmalı ve ikinciden açıkça büyük olmalı.
        double median = inks[inks.Length / 2].Ink;
        double top = inks[0].Ink - median, second = inks[1].Ink - median;
        if (top < 0.02 || top < second * 1.6)
            return null;
        return (inks[0].Digit, Math.Round(Math.Clamp(1 - second / top, 0.6, 0.99), 3), inks[0].Region);
    }

    /// <summary>
    /// OCR satırının resmi Ek-16 bölüm başlığı olup olmadığı. Başlıklar bozuk okunabildiği ve aynı satıra
    /// başka sözcükler karışabildiği için sözcük sözcük, bir harf hatasına izin verilerek aranır.
    /// </summary>
    private static Ek16TextParser.Section? HeadingOf(IReadOnlyList<OcrWord> row)
    {
        var keys = row.Select(word => Ek16TextParser.Key(word.Text)).Where(key => key.Length > 0).ToArray();
        bool Has(string target) => keys.Any(key => key == target
            || target.Length >= 5 && Math.Abs(key.Length - target.Length) <= 1 && Levenshtein(key, target, 1) <= 1);

        if (Has("isveren") || Has("yetkilinin"))
            return Ek16TextParser.Section.Employer;
        if (Has("yapilan") && (Has("staj") || Has("yerin")))
            return Ek16TextParser.Section.Company;
        if (Has("ogrencinin") && (Has("onayi") || Has("danismani")))
            return Ek16TextParser.Section.Approval;
        if (Has("ogrencinin") && keys.Length <= 2)
            return Ek16TextParser.Section.Student;
        return null;
    }

    private IEnumerable<Ek16MarkRegion> ReadMarks(Ek16PageImage page, PageLayout layout, int pageIndex)
    {
        var anchors = FindMarkAnchors(layout);
        var printed = layout.Words.Where(word => word.Confidence >= 0.6 && word.Text.Length > 1).Select(word => word.Box).ToArray();
        foreach (var anchor in anchors)
        {
            var owner = FindOwner(layout, anchor.Box, page.Width);
            int left = anchor.Box.X - page.Width / 50;
            int right = anchors.Where(other => other != anchor && other.Box.X > anchor.Box.Right
                        && Math.Abs(other.Box.CenterY - anchor.Box.CenterY) < layout.LineHeight * 3)
                    .Select(other => other.Box.X - page.Width / 50)
                    .DefaultIfEmpty(anchor.Box.X + (int)(page.Width * 0.3)).Min();
            right = Math.Min(right, anchor.Box.X + (int)(page.Width * 0.3));
            int top = anchor.Box.Y;
            int bottom = anchor.Box.Bottom + (int)(page.Height * 0.12);
            var region = page.Clip(OcrBox.FromEdges(left, top, right, bottom));
            var ink = page.MeasureInk(region, printed);
            bool filled = ink.InkRatio >= 0.004;
            yield return new Ek16MarkRegion(owner, anchor.Kind, anchor.Text, pageIndex, region,
                Math.Round(ink.InkRatio, 4), Math.Round(ink.StampColorRatio, 4), filled);
        }
    }

    private static List<MarkAnchor> FindMarkAnchors(PageLayout layout)
    {
        var anchors = new List<MarkAnchor>();
        foreach (var row in layout.Rows)
        {
            MarkAnchor? current = null;
            foreach (var word in row)
            {
                string key = Ek16TextParser.Key(word.Text);
                bool signature = IsMarkWord(word, key, SignatureKeys), stamp = IsMarkWord(word, key, StampKeys);
                bool joiner = key.Length == 0 || JoinKeys.Contains(key);
                if ((signature || stamp) && current is not null && word.Box.X - current.Box.Right < layout.LineHeight * 3)
                {
                    current = current.Add(word, signature, stamp);
                    anchors[^1] = current;
                }
                else if (signature || stamp)
                {
                    current = new MarkAnchor(word.Box, word.Text, signature, stamp);
                    anchors.Add(current);
                }
                else if (!joiner)
                    current = null;
            }
        }
        return anchors;
    }

    /// <summary>"İmza", "Kaşe" gibi kelimeler; taramada bir harfi bozulmuş olabilir ("Kage").</summary>
    private static bool IsMarkWord(OcrWord word, string key, string[] keys) =>
        keys.Any(key.Contains)
        || word.Confidence >= 0.6 && key.Length >= 4 && keys.Any(item => Levenshtein(key, item, 1) <= 1);

    /// <summary>Onay bölgesinin sahibi: bölgenin üstündeki ve aynı sütundaki en yakın Öğrenci/Danışman/İşveren yazısı.</summary>
    private static Ek16MarkOwner FindOwner(PageLayout layout, OcrBox anchor, int pageWidth)
    {
        double windowLeft = anchor.X - pageWidth * 0.05, windowRight = anchor.X + pageWidth * 0.3;
        var best = (Distance: double.MaxValue, Owner: Ek16MarkOwner.Unknown);
        foreach (var word in layout.Words)
        {
            string key = Ek16TextParser.Key(word.Text);
            var match = OwnerKeys.FirstOrDefault(item => key.StartsWith(item.Key, StringComparison.Ordinal));
            if (match.Key is null)
                continue;
            double centerX = word.Box.X + word.Box.Width / 2.0;
            double distance = anchor.Y - word.Box.Bottom;
            if (centerX < windowLeft || centerX > windowRight || distance < -layout.LineHeight)
                continue;
            if (distance < best.Distance)
                best = (distance, match.Owner);
        }
        return best.Owner;
    }

    private static bool IsNoise(string text) => !text.Any(char.IsLetterOrDigit);

    /// <summary>Hücre kenarından gelen "|", "_" gibi karakterleri ve baştaki iki noktayı temizler.</summary>
    private static string? Clean(string text)
    {
        text = Regex.Replace(text, @"[|_\[\]{}]+", " ");
        text = Regex.Replace(text, @"\s+", " ").Trim().TrimStart(':', '.', '-', ' ').Trim();
        return text.Any(char.IsLetterOrDigit) ? text : null;
    }

    private sealed record MarkAnchor(OcrBox Box, string Text, bool Signature, bool Stamp)
    {
        public Ek16MarkKind Kind => Signature && Stamp ? Ek16MarkKind.SignatureOrStamp
            : Stamp ? Ek16MarkKind.Stamp : Ek16MarkKind.Signature;

        public MarkAnchor Add(OcrWord word, bool signature, bool stamp) =>
            new(Box.Union(word.Box), $"{Text} {word.Text}", Signature || signature, Stamp || stamp);
    }

    /// <summary>Basılı etiket: belgede bulunan alan adı ve kelimeleri.</summary>
    private sealed record LabelMatch(string Field, string Text, OcrBox Box, IReadOnlyList<OcrWord> Words);

    /// <summary>
    /// Sayfadaki kelimeleri satırlara ayırır ve basılı etiketleri bulur.
    /// Bir kelime dizisi etiket sayılır: satır başındaysa, iki nokta ile bitiyorsa veya önünde büyük boşluk varsa.
    /// Böylece değer içindeki "Bölümü" gibi kelimeler etiket sanılmaz.
    /// </summary>
    private sealed class PageLayout
    {
        private const int MaxLabelWords = 7;

        public PageLayout(OcrPage page)
        {
            Words = page.Words.Where(word => word.Box.Height > 4 && word.Box.Width > 1).ToArray();
            var heights = Words.Select(word => word.Box.Height).Order().ToArray();
            LineHeight = heights.Length == 0 ? 30 : heights[heights.Length / 2];
            Rows = GroupRows(Words, LineHeight);
            Labels = Rows.SelectMany(FindLabels).ToArray();
        }

        public IReadOnlyList<OcrWord> Words { get; }
        public int LineHeight { get; }
        public IReadOnlyList<IReadOnlyList<OcrWord>> Rows { get; }
        public IReadOnlyList<LabelMatch> Labels { get; }

        private static List<IReadOnlyList<OcrWord>> GroupRows(IEnumerable<OcrWord> words, int lineHeight)
        {
            var rows = new List<(double Center, double Height, List<OcrWord> Words)>();
            foreach (var word in words.OrderBy(word => word.Box.CenterY))
            {
                // Küçük yazı (etiket altındaki açıklama satırı) büyük yazının satırına katılmasın diye tolerans
                // kelime ve satır yüksekliğinin küçüğüne göre alınır; ikisi de sayfanın satır yüksekliğini aşmaz.
                double tolerance = Math.Min(Math.Min(word.Box.Height, rows.Count > 0 ? rows[^1].Height : lineHeight), lineHeight) * 0.5;
                if (rows.Count > 0 && Math.Abs(word.Box.CenterY - rows[^1].Center) <= tolerance)
                {
                    var row = rows[^1];
                    row.Words.Add(word);
                    rows[^1] = (row.Words.Average(item => item.Box.CenterY), row.Words.Average(item => (double)item.Box.Height), row.Words);
                }
                else
                    rows.Add((word.Box.CenterY, word.Box.Height, [word]));
            }
            return rows.Select(row => (IReadOnlyList<OcrWord>)row.Words.OrderBy(word => word.Box.X).ToArray()).ToList();
        }

        private IEnumerable<LabelMatch> FindLabels(IReadOnlyList<OcrWord> row)
        {
            for (int start = 0; start < row.Count; start++)
            {
                bool afterGap = start == 0 || row[start].LineStart || row[start].Box.X - row[start - 1].Box.Right > LineHeight * 2;
                (int Count, int Distance, string Field, string Label)? best = null;
                for (int count = Math.Min(MaxLabelWords, row.Count - start); count >= 1; count--)
                {
                    var words = row.Skip(start).Take(count).ToArray();
                    // Etiket harf/rakamla başlayıp bitmeli; hücre kenarından okunan "|" etikete katılmaz.
                    if (Ek16TextParser.Key(words[0].Text).Length == 0 || Ek16TextParser.Key(words[^1].Text).Length == 0)
                        continue;
                    if (words.Skip(1).Select((word, i) => word.Box.X - words[i].Box.Right).Any(gap => gap > LineHeight * 1.5))
                        continue; // etiket kelimeleri bitişik olmalı
                    bool colon = words[^1].Text.TrimEnd().EndsWith(':');
                    string key = string.Concat(words.Select(word => Ek16TextParser.Key(word.Text)));
                    // Satır ortasında başlayan etiket yalnızca uzunsa kabul edilir: el yazısı yakın yazıldığında
                    // motor onu yandaki "DAHA ÖNCE YAPTIĞI STAJ GÜN SAYISI" ile tek satır olarak okuyabilir.
                    if (!afterGap && !colon && key.Length < 14)
                        continue;
                    var match = MatchLabel(key);
                    // En uzun eşleşme kazanır ("ÖĞRENCİ NUMARASI" kısa "Öğrenci No" yerine bütün olarak alınır);
                    // sözcük sayısı en uzundan kısaya denendiği için ilk bulunan en uzundur.
                    if (match is { } found)
                    {
                        best = (count, found.Distance, found.Field, found.Label);
                        break;
                    }
                }

                if (best is not { } chosen)
                    continue;
                var labelWords = row.Skip(start).Take(chosen.Count).ToArray();
                var box = labelWords.Skip(1).Aggregate(labelWords[0].Box, (acc, word) => acc.Union(word.Box));
                string text = chosen.Distance == 0
                    ? string.Join(' ', labelWords.Select(word => word.Text)).TrimEnd(':', ' ')
                    : chosen.Label; // bozuk okunan etiket yerine şablondaki adı gösterilir
                yield return new LabelMatch(chosen.Field, text, box, labelWords);
                start += chosen.Count - 1;
            }
        }

        /// <summary>
        /// Basılı etiketi şablondaki adlarla karşılaştırır. Düşük kaliteli taramada etiket de bozuk okunabildiği
        /// için ("Yarıyıt", "Stay Bitiş Türühi") uzunluğa göre sınırlı harf hatasına izin verilir.
        /// </summary>
        private static (int Distance, string Field, string Label)? MatchLabel(string key)
        {
            if (Ek16TextParser.Labels.TryGetValue(key, out string? exact))
                return (0, exact, "");
            int tolerance = AllowedErrors(key.Length);
            if (tolerance == 0)
                return null;

            (int Distance, string Field, string Label)? best = null;
            foreach (var (labelKey, field) in Ek16TextParser.Labels)
            {
                if (Math.Abs(labelKey.Length - key.Length) > tolerance || AllowedErrors(labelKey.Length) == 0)
                    continue;
                int distance = Levenshtein(key, labelKey, tolerance);
                if (distance <= tolerance && (best is null || distance < best.Value.Distance))
                    best = (distance, field, Ek16TextParser.DisplayLabels[labelKey]);
            }
            return best;
        }

        private static int AllowedErrors(int length) => length < 6 ? 0 : length < 10 ? 1 : length / 5;
    }

    /// <summary>İki metin arasındaki düzenleme uzaklığı; sınır aşılınca erken durur.</summary>
    internal static int Levenshtein(string a, string b, int limit)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
            previous[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            int rowMin = current[0];
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
                rowMin = Math.Min(rowMin, current[j]);
            }
            if (rowMin > limit)
                return limit + 1;
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }
}
