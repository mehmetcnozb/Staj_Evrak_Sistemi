using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using StajEvrakSistemi.Models;

namespace StajEvrakSistemi.Services;

public static class Ek17Workbook
{
    // MF-OGR-EK-17 formunda 6–22. satırlar başvurular, 23. satırdan sonrası dipnotlar içindir.
    private const int FirstDataRow = 6;
    private const int RowsPerPage = 17;
    private const string FormPart = "xl/worksheets/sheet1.xml";
    private const string FormRelationshipsPart = "xl/worksheets/_rels/sheet1.xml.rels";
    private const string WorkbookPart = "xl/workbook.xml";
    private const string WorkbookRelationshipsPart = "xl/_rels/workbook.xml.rels";
    private const string StylesPart = "xl/styles.xml";
    private const string ContentTypesPart = "[Content_Types].xml";
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Types = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace Revision = "http://schemas.microsoft.com/office/spreadsheetml/2014/revision";

    public static byte[] Create(IReadOnlyList<Ek17Entry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
            throw new ArgumentException("Ek-17 için en az bir başvuru gerekli.", nameof(entries));

        var pages = entries.GroupBy(row => new Period(row.Department?.Trim().ToUpper(Turkish), row.AcademicYear,
                row.Semester?.Trim().ToUpper(Turkish)))
            .SelectMany(group => group.Chunk(RowsPerPage)
                .Select((rows, index) => new FormPage(group.Key, index * RowsPerPage, rows)))
            .ToArray();

        using var template = typeof(Ek17Workbook).Assembly.GetManifestResourceStream("StajEvrakSistemi.Ek17.xlsx")
            ?? throw new InvalidOperationException("Ek-17 şablonu bulunamadı.");
        using var buffer = new MemoryStream();
        template.CopyTo(buffer);
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Update, leaveOpen: true))
        {
            var originalPage = ReadXml(archive, FormPart);
            var styles = ReadXml(archive, StylesPart);
            var adjustedStyles = new Dictionary<(int Style, string Alignment), int>();
            for (int index = 0; index < pages.Length; index++)
            {
                var page = new XDocument(originalPage);
                FillPage(page, pages[index], styles, adjustedStyles);
                if (index == 0)
                    WriteXml(archive, FormPart, page);
                else
                    AddFormPage(archive, page, index + 1);
            }

            if (adjustedStyles.Count > 0)
                WriteXml(archive, StylesPart, styles);

            // Şablondaki ortak dizilerin bazı kullanımları artık hücre içi metin olarak yazılıyor.
            const string stringsPart = "xl/sharedStrings.xml";
            var strings = ReadXml(archive, stringsPart);
            strings.Root!.Attribute("count")?.Remove();
            WriteXml(archive, stringsPart, strings);
        }
        return buffer.ToArray();
    }

    private static void FillPage(XDocument sheet, FormPage page, XDocument styles,
        Dictionary<(int Style, string Alignment), int> adjustedStyles)
    {
        PreparePrintLayout(sheet.Root!);
        var cells = sheet.Descendants(S + "c").ToDictionary(cell => (string)cell.Attribute("r")!);
        if (!string.IsNullOrWhiteSpace(page.Period.Department))
            SetText(cells["B2"], $"KOCAELİ ÜNİVERSİTESİ {page.Period.Department} BÖLÜMÜ");

        string term = string.Join(' ', new[] { page.Period.AcademicYear, page.Period.Semester }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        SetText(cells["B3"], $"{term} EĞİTİM ÖĞRETİM DÖNEMİ STAJ BAŞVURU LİSTESİ");

        for (int i = 0; i < RowsPerPage; i++)
        {
            int rowNumber = FirstDataRow + i;
            XElement Cell(char column) => cells[$"{column}{rowNumber}"];
            SetNumber(Cell('B'), i < page.Entries.Length ? XmlConvert.ToString(page.FirstNumber + i + 1) : null);
            if (i >= page.Entries.Length)
                continue;

            var entry = page.Entries[i];
            var names = entry.FullName.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            SetText(Cell('C'), names.Length > 1 ? string.Join(' ', names[..^1]) : names.FirstOrDefault());
            SetText(Cell('D'), names.Length > 1 ? names[^1] : null);
            SetIdentity(Cell('E'), entry, styles, adjustedStyles);
            SetDate(Cell('F'), entry.BirthDate, styles, adjustedStyles);
            SetText(Cell('G'), entry.HealthAidCode);
            SetDate(Cell('H'), entry.StartDate, styles, adjustedStyles);
            SetDate(Cell('I'), entry.EndDate, styles, adjustedStyles);
            SetNumber(Cell('J'), XmlConvert.ToString(entry.NetWorkDays));
            SetText(Cell('L'), entry.Abroad switch { true => "E", false => "H", null => null });
            SetText(Cell('M'), entry.CompanyName);
        }
    }

    private static void PreparePrintLayout(XElement sheet)
    {
        // Kimlik numarası ile uyruk ayrı satırlarda okunabilsin ve form yazdırırken bölünmesin.
        var identityColumn = sheet.Element(S + "cols")!.Elements(S + "col").Single(element =>
            (int)element.Attribute("min")! == 5);
        identityColumn.SetAttributeValue("width", "14");
        sheet.AddFirst(new XElement(S + "sheetPr", new XElement(S + "pageSetUpPr", new XAttribute("fitToPage", "1"))));
        var pageSetup = sheet.Element(S + "pageSetup")!;
        pageSetup.SetAttributeValue("fitToWidth", "1");
        pageSetup.SetAttributeValue("fitToHeight", "1");
    }

    private static void SetIdentity(XElement cell, Ek17Entry entry, XDocument styles,
        Dictionary<(int Style, string Alignment), int> adjustedStyles)
    {
        if (string.IsNullOrWhiteSpace(entry.Nationality))
        {
            SetText(cell, entry.IdentityNumber);
            return;
        }

        string nationality = entry.Nationality.Trim();
        SetText(cell, $"{entry.IdentityNumber}\n{nationality}");
        ApplyAlignment(cell, styles, adjustedStyles, "wrapText");
        cell.Parent!.SetAttributeValue("ht", XmlConvert.ToString(12.6 * (1 + Math.Ceiling(nationality.Length / 10.0))));
    }

    private static void SetDate(XElement cell, DateTime? date, XDocument styles,
        Dictionary<(int Style, string Alignment), int> adjustedStyles)
    {
        SetNumber(cell, date is null ? null : XmlConvert.ToString(date.Value.Date.ToOADate()));
        if (date is not null)
            ApplyAlignment(cell, styles, adjustedStyles, "shrinkToFit");
    }

    private static void ApplyAlignment(XElement cell, XDocument styles,
        Dictionary<(int Style, string Alignment), int> adjustedStyles, string property)
    {
        int originalStyle = (int)cell.Attribute("s")!;
        var key = (originalStyle, property);
        if (!adjustedStyles.TryGetValue(key, out int adjustedStyle))
        {
            var formats = styles.Root!.Element(S + "cellXfs")!;
            var existing = formats.Elements(S + "xf").ToArray();
            var format = new XElement(existing[originalStyle]);
            format.Element(S + "alignment")!.SetAttributeValue(property, "1");
            adjustedStyle = existing.Length;
            formats.Add(format);
            formats.SetAttributeValue("count", existing.Length + 1);
            adjustedStyles.Add(key, adjustedStyle);
        }
        cell.SetAttributeValue("s", adjustedStyle);
    }

    private static void AddFormPage(ZipArchive archive, XDocument page, int pageNumber)
    {
        int partNumber = pageNumber + 1; // İkinci parça, şablondaki boş Sayfa2'ye aittir.
        string relationshipId = $"rIdEk17Page{pageNumber}";
        string sheetPath = $"worksheets/sheet{partNumber}.xml";
        string drawingPath = $"drawings/drawing{partNumber}.xml";
        string printerPath = $"printerSettings/printerSettings{partNumber}.bin";

        page.Root!.Attribute(Revision + "uid")?.Remove();
        page.Root.Element(S + "sheetViews")?.Element(S + "sheetView")?.Attribute("tabSelected")?.Remove();
        WriteXml(archive, $"xl/{sheetPath}", page);

        var formRels = ReadXml(archive, FormRelationshipsPart);
        foreach (var relation in formRels.Root!.Elements(Relationships + "Relationship"))
        {
            bool isDrawing = (string?)relation.Attribute("Id") == "rId2";
            relation.SetAttributeValue("Target", "../" + (isDrawing ? drawingPath : printerPath));
        }
        WriteXml(archive, $"xl/worksheets/_rels/sheet{partNumber}.xml.rels", formRels);
        CopyPart(archive, "xl/drawings/drawing1.xml", $"xl/{drawingPath}");
        CopyPart(archive, "xl/printerSettings/printerSettings1.bin", $"xl/{printerPath}");

        var workbook = ReadXml(archive, WorkbookPart);
        var spareSheet = workbook.Root!.Element(S + "sheets")!.Elements(S + "sheet").Last();
        spareSheet.AddBeforeSelf(new XElement(S + "sheet", new XAttribute("name", $"Ek17 Formu {pageNumber}"),
            new XAttribute("sheetId", partNumber + 1), new XAttribute(R + "id", relationshipId)));
        WriteXml(archive, WorkbookPart, workbook);

        var workbookRels = ReadXml(archive, WorkbookRelationshipsPart);
        workbookRels.Root!.Add(new XElement(Relationships + "Relationship", new XAttribute("Id", relationshipId),
            new XAttribute("Type", R.NamespaceName + "/worksheet"), new XAttribute("Target", sheetPath)));
        WriteXml(archive, WorkbookRelationshipsPart, workbookRels);

        var contentTypes = ReadXml(archive, ContentTypesPart);
        AddPartType(contentTypes, FormPart, $"xl/{sheetPath}");
        AddPartType(contentTypes, "xl/drawings/drawing1.xml", $"xl/{drawingPath}");
        WriteXml(archive, ContentTypesPart, contentTypes);
    }

    private static void AddPartType(XDocument document, string original, string added)
    {
        var type = document.Root!.Elements(Types + "Override").Single(element =>
            (string?)element.Attribute("PartName") == $"/{original}");
        document.Root.Add(new XElement(Types + "Override", new XAttribute("PartName", $"/{added}"),
            new XAttribute("ContentType", (string)type.Attribute("ContentType")!)));
    }

    private static void SetText(XElement cell, string? value)
    {
        bool hasValue = !string.IsNullOrWhiteSpace(value);
        cell.SetAttributeValue("t", hasValue ? "inlineStr" : null);
        cell.ReplaceNodes(hasValue ? new XElement(S + "is", new XElement(S + "t",
            new XAttribute(XNamespace.Xml + "space", "preserve"), value)) : null);
    }

    private static void SetNumber(XElement cell, string? value)
    {
        cell.SetAttributeValue("t", null);
        cell.ReplaceNodes(value is null ? null : new XElement(S + "v", value));
    }

    private static XDocument ReadXml(ZipArchive archive, string path)
    {
        using var stream = GetPart(archive, path).Open();
        return XDocument.Load(stream);
    }

    private static void WriteXml(ZipArchive archive, string path, XDocument document)
    {
        archive.GetEntry(path)?.Delete();
        using var stream = archive.CreateEntry(path, CompressionLevel.Optimal).Open();
        document.Save(stream, SaveOptions.DisableFormatting);
    }

    private static void CopyPart(ZipArchive archive, string from, string to)
    {
        using var source = GetPart(archive, from).Open();
        using var destination = archive.CreateEntry(to, CompressionLevel.Optimal).Open();
        source.CopyTo(destination);
    }

    private static ZipArchiveEntry GetPart(ZipArchive archive, string path) =>
        archive.GetEntry(path) ?? throw new InvalidDataException($"Ek-17 şablonu parçası eksik: {path}");

    private sealed record Period(string? Department, string AcademicYear, string? Semester);
    private sealed record FormPage(Period Period, int FirstNumber, Ek17Entry[] Entries);
}
