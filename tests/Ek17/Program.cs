using System.IO.Compression;
using System.Xml.Linq;
using StajEvrakSistemi.Models;
using StajEvrakSistemi.Services;

XNamespace s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
XNamespace rel = "http://schemas.openxmlformats.org/package/2006/relationships";
var start = new DateTime(2027, 2, 5);
var end = new DateTime(2027, 2, 25);
var example = new Ek17Entry("Deniz Can Örnek", "99000000001", "Kanada", new DateTime(2003, 4, 15), "2",
    "Yazılım Mühendisliği", "2026-2027", "Bahar", start, end, 15.5m, "=ÖRNEK() & Şirket");

var single = Ek17Workbook.Create([example]);
using (var archive = Open(single))
{
    var sheet = Read(archive, "xl/worksheets/sheet1.xml");
    Check(Value(sheet, "B2") == "KOCAELİ ÜNİVERSİTESİ YAZILIM MÜHENDİSLİĞİ BÖLÜMÜ"
        && Value(sheet, "B3").StartsWith("2026-2027 BAHAR", StringComparison.Ordinal), "başlıklar seçili dönemi gösterir");
    Check(Value(sheet, "C6") == "Deniz Can" && Value(sheet, "D6") == "Örnek", "birden fazla ad korunur");
    Check(Value(sheet, "E6") == "99000000001\nKanada" && Value(sheet, "G6") == "2", "kimlik, uyruk ve statü kodu metin olarak görünür");
    Check(Cell(sheet, "F6").Element(s + "v") is not null && Cell(sheet, "H6").Element(s + "v") is not null
        && Value(sheet, "J6") == "15.5", "tarihler ve yarım gün sayısı sayısal hücrede kalır");
    int dateStyle = (int)Cell(sheet, "H6").Attribute("s")!;
    var formats = Read(archive, "xl/styles.xml").Root!.Element(s + "cellXfs")!.Elements(s + "xf").ToArray();
    Check((string?)formats[dateStyle].Attribute("numFmtId") == "164"
        && (string?)formats[dateStyle].Element(s + "alignment")?.Attribute("shrinkToFit") == "1",
        "dar tarih sütunu resmî biçimini korur ve değer hücreye sığar");
    Check(Value(sheet, "M6") == example.CompanyName && Cell(sheet, "M6").Element(s + "f") is null,
        "formül karakteriyle başlayan işyeri adı metin kalır");
    Check(Value(sheet, "K6") == "" && Value(sheet, "L6") == "" && Value(sheet, "B7") == "",
        "kayıt dışı alan ve kullanılmayan satırlar boş kalır");
}

using (var archive = Open(Ek17Workbook.Create([example with { Abroad = false }, example with { Abroad = true }])))
{
    var sheet = Read(archive, "xl/worksheets/sheet1.xml");
    Check(Value(sheet, "L6") == "H" && Value(sheet, "L7") == "E", "Ek-16'daki yurtdışı stajı yanıtı E/H olarak yazılır");
}

using (var archive = Open(single))
{
    var sheet = Read(archive, "xl/worksheets/sheet1.xml");
    Check(sheet.Descendants(s + "mergeCell").Count() == 5 && Value(sheet, "B23") != "" && Value(sheet, "C31") != "",
        "başlık birleşimleri ile dipnot ve imza alanları korunur");
    Check((string?)sheet.Root!.Element(s + "pageSetup")?.Attribute("fitToWidth") == "1"
        && (string?)sheet.Root.Element(s + "pageSetup")?.Attribute("fitToHeight") == "1"
        && (string?)sheet.Root.Element(s + "sheetPr")?.Element(s + "pageSetUpPr")?.Attribute("fitToPage") == "1",
        "işletme sütunu ve imza bölümü aynı yazdırma sayfasında kalır");
}

var sameTerm = Enumerable.Range(1, 17).Select(number => example with
{
    FullName = $"Öğrenci {number}", Nationality = null, BirthDate = null, HealthAidCode = null, CompanyName = $"İşyeri {number}"
});
var otherTerm = example with { FullName = "İkinci Dönem", Department = "Bilgisayar Mühendisliği", AcademicYear = "2025-2026" };
var multiple = Ek17Workbook.Create([example, .. sameTerm, otherTerm]);
using (var archive = Open(multiple))
{
    var workbook = Read(archive, "xl/workbook.xml");
    var forms = workbook.Descendants(s + "sheet").ToArray();
    Check(forms.Select(form => (string?)form.Attribute("name")).SequenceEqual(
        new[] { "Ek17 Formu", "Ek17 Formu 2", "Ek17 Formu 3", "Sayfa2" }), "17 satırı aşan seçim ve diğer dönemler ayrı form sayfalarına ayrılır");
    var relationships = Read(archive, "xl/_rels/workbook.xml.rels");
    var extraPages = new List<XDocument>();
    foreach (var form in forms.Skip(1).Take(2))
    {
        var sheetTarget = relationships.Root!.Elements(rel + "Relationship").Single(relation =>
            (string?)relation.Attribute("Id") == (string?)form.Attribute(r + "id")).Attribute("Target")!.Value;
        extraPages.Add(Read(archive, "xl/" + sheetTarget));
        string filename = Path.GetFileName(sheetTarget);
        var pageRels = Read(archive, $"xl/worksheets/_rels/{filename}.rels");
        Check(pageRels.Root!.Elements(rel + "Relationship").All(relation =>
            archive.GetEntry("xl/" + relation.Attribute("Target")!.Value[3..]) is not null),
            "ek form sayfasının çizimi ve yazdırma ayarı paket içinde bulunur");
    }
    Check(Value(extraPages[0], "B6") == "18" && Value(extraPages[0], "M6") == "İşyeri 17"
        && Value(extraPages[0], "B7") == "", "sonraki sayfa sıra numarasını devam ettirir");
    Check(Value(extraPages[1], "B6") == "1" && Value(extraPages[1], "B2").Contains("BİLGİSAYAR MÜHENDİSLİĞİ")
        && Value(extraPages[1], "B3").StartsWith("2025-2026", StringComparison.Ordinal), "yeni dönem kendi başlık ve sırasıyla başlar");
}

if (args is [var previewPath])
    File.WriteAllBytes(previewPath, multiple);

Console.WriteLine("Ek-17 şablonu, hücre türleri, boş alanlar ve sayfalama kontrolleri geçti.");

ZipArchive Open(byte[] bytes) => new(new MemoryStream(bytes));

XDocument Read(ZipArchive archive, string path)
{
    using var stream = archive.GetEntry(path)!.Open();
    return XDocument.Load(stream);
}

XElement Cell(XDocument sheet, string address) => sheet.Descendants(s + "c")
    .Single(cell => (string?)cell.Attribute("r") == address);

string Value(XDocument sheet, string address)
{
    var cell = Cell(sheet, address);
    return cell.Element(s + "v")?.Value ?? cell.Element(s + "is")?.Value ?? "";
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
