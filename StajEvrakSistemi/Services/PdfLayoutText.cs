using UglyToad.PdfPig.Content;

namespace StajEvrakSistemi.Services;

/// <summary>
/// PDF sayfasındaki metni tablo hücrelerine göre çıkarır. İçerik sırasıyla çıkarımda aynı satırdaki hücreler
/// tek satırda birleşir ("ADI SOYADI Süleyman KOLENOĞLU DAHA ÖNCE YAPTIĞI") ve alan etiketleri tanınmaz.
/// Burada sözcükler konumlarına göre hücrelere ayrılır; her hücre tek satır olarak, satır satır ve soldan sağa yazılır.
/// </summary>
internal static class PdfLayoutText
{
    private sealed record Segment(double Left, double Right, double Top, double Bottom, double Size, string Text);

    private sealed class Block
    {
        public readonly List<Segment> Lines = [];
        public double Left, Right, Top, Bottom;

        public Block(Segment first)
        {
            Lines.Add(first);
            (Left, Right, Top, Bottom) = (first.Left, first.Right, first.Top, first.Bottom);
        }

        public void Add(Segment segment)
        {
            Lines.Add(segment);
            Left = Math.Min(Left, segment.Left);
            Right = Math.Max(Right, segment.Right);
            Bottom = Math.Min(Bottom, segment.Bottom);
        }

        public double Center => (Top + Bottom) / 2;
        public string Text => string.Join(' ', Lines.Select(line => line.Text));
    }

    internal static string Extract(Page page)
    {
        var words = page.GetWords()
            .Where(word => !string.IsNullOrWhiteSpace(word.Text) && word.Letters.Count > 0)
            .Select(word => (Word: word, Baseline: word.Letters[0].StartBaseLine.Y, Size: Size(word)))
            .OrderByDescending(item => item.Baseline)
            .ToList();
        if (words.Count == 0)
            return string.Empty;

        // 1) Aynı taban çizgisindeki sözcükler bir satırdır.
        var lines = new List<List<(Word Word, double Baseline, double Size)>>();
        foreach (var item in words)
        {
            var line = lines.Count == 0 ? null : lines[^1];
            if (line is not null && Math.Abs(line[0].Baseline - item.Baseline) <= 0.4 * Math.Max(line[0].Size, item.Size))
                line.Add(item);
            else
                lines.Add([item]);
        }

        // 2) Satır, sözcükler arasındaki geniş boşluklardan (hücre sınırı) parçalara ayrılır.
        var segments = new List<Segment>();
        foreach (var line in lines)
        {
            var ordered = line.OrderBy(item => item.Word.BoundingBox.Left).ToList();
            var current = new List<(Word Word, double Baseline, double Size)> { ordered[0] };
            for (int i = 1; i < ordered.Count; i++)
            {
                double gap = ordered[i].Word.BoundingBox.Left - current[^1].Word.BoundingBox.Right;
                double size = Math.Max(current[^1].Size, ordered[i].Size);
                if (gap > Math.Max(3, 0.8 * size))
                {
                    segments.Add(ToSegment(current));
                    current = [];
                }
                current.Add(ordered[i]);
            }
            segments.Add(ToSegment(current));
        }

        // 3) Hemen altındaki, yatayda örtüşen satır parçası aynı hücrenin devamıdır.
        var blocks = new List<Block>();
        foreach (var segment in segments.OrderByDescending(segment => segment.Top))
        {
            Block? owner = null;
            double bestGap = double.MaxValue;
            foreach (var block in blocks)
            {
                var last = block.Lines[^1];
                double gap = last.Bottom - segment.Top;
                double overlap = Math.Min(last.Right, segment.Right) - Math.Max(last.Left, segment.Left);
                if (overlap > 0 && gap > -0.5 * segment.Size && gap < 0.5 * Math.Max(segment.Size, last.Size) && gap < bestGap)
                    (owner, bestGap) = (block, gap);
            }
            if (owner is null)
                blocks.Add(new Block(segment));
            else
                owner.Add(segment);
        }

        // 4) Dikeyde örtüşen hücreler aynı tablo satırıdır; satırlar yukarıdan aşağı, hücreler soldan sağa yazılır.
        var rows = new List<List<Block>>();
        foreach (var block in blocks.OrderByDescending(block => block.Top))
        {
            var row = rows.FirstOrDefault(row => row.Any(other => block.Center <= other.Top && block.Center >= other.Bottom
                                                                   || other.Center <= block.Top && other.Center >= block.Bottom));
            if (row is null)
                rows.Add([block]);
            else
                row.Add(block);
        }

        return string.Join('\n', rows
            .OrderByDescending(row => row.Max(block => block.Top))
            .SelectMany(row => row.OrderBy(block => block.Left))
            .Select(block => block.Text));
    }

    private static Segment ToSegment(List<(Word Word, double Baseline, double Size)> words)
    {
        double size = words.Max(item => item.Size);
        double baseline = words.Average(item => item.Baseline);
        return new Segment(words[0].Word.BoundingBox.Left, words[^1].Word.BoundingBox.Right,
            baseline + 0.8 * size, baseline - 0.25 * size, size,
            string.Join(' ', words.Select(item => item.Word.Text)));
    }

    private static double Size(Word word)
    {
        var sizes = word.Letters.Select(letter => letter.PointSize).Where(size => size > 0).OrderBy(size => size).ToArray();
        return sizes.Length == 0 ? Math.Max(1, word.BoundingBox.Height) : sizes[sizes.Length / 2];
    }
}
