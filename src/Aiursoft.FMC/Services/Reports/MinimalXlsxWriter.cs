using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace Aiursoft.FMC.Services.Reports;

public sealed record XlsxCell(object? Value, bool IsNumeric = false);

public sealed record XlsxSheet(string Name, IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<XlsxCell>> Rows);

/// <summary>
/// Zero-dependency ECMA-376 OpenXML (.xlsx) workbook writer built purely on BCL ZipArchive + XDocument.
/// Sanitizes string cells starting with spreadsheet formula characters (=, +, -, @) to prevent CSV/Excel formula injection.
/// </summary>
public static class MinimalXlsxWriter
{
    private static readonly XNamespace MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace ContentTypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";

    public static byte[] BuildWorkbook(IReadOnlyList<XlsxSheet> sheets)
    {
        if (sheets.Count == 0)
        {
            throw new ArgumentException("At least one worksheet is required.", nameof(sheets));
        }

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteXmlEntry(zip, "[Content_Types].xml", BuildContentTypes(sheets.Count));
            WriteXmlEntry(zip, "_rels/.rels", BuildRootRels());
            WriteXmlEntry(zip, "xl/workbook.xml", BuildWorkbookXml(sheets));
            WriteXmlEntry(zip, "xl/_rels/workbook.xml.rels", BuildWorkbookRels(sheets.Count));
            WriteXmlEntry(zip, "xl/styles.xml", BuildStylesXml());

            for (var i = 0; i < sheets.Count; i++)
            {
                WriteXmlEntry(zip, $"xl/worksheets/sheet{i + 1}.xml", BuildSheetXml(sheets[i]));
            }
        }

        return ms.ToArray();
    }

    private static void WriteXmlEntry(ZipArchive zip, string path, XDocument document)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        document.Save(writer, SaveOptions.DisableFormatting);
    }

    private static XDocument BuildContentTypes(int sheetCount)
    {
        var types = new XElement(ContentTypesNs + "Types",
            new XElement(ContentTypesNs + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(ContentTypesNs + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            new XElement(ContentTypesNs + "Override", new XAttribute("PartName", "/xl/workbook.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml")),
            new XElement(ContentTypesNs + "Override", new XAttribute("PartName", "/xl/styles.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml")));

        for (var i = 1; i <= sheetCount; i++)
        {
            types.Add(new XElement(ContentTypesNs + "Override",
                new XAttribute("PartName", $"/xl/worksheets/sheet{i}.xml"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")));
        }

        return new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), types);
    }

    private static XDocument BuildRootRels() =>
        new(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(PkgRelNs + "Relationships",
                new XElement(PkgRelNs + "Relationship",
                    new XAttribute("Id", "rId1"),
                    new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"),
                    new XAttribute("Target", "xl/workbook.xml"))));

    private static XDocument BuildWorkbookXml(IReadOnlyList<XlsxSheet> sheets)
    {
        var sheetsEl = new XElement(MainNs + "sheets");
        for (var i = 0; i < sheets.Count; i++)
        {
            var safeName = SanitizeSheetName(sheets[i].Name, i + 1);
            sheetsEl.Add(new XElement(MainNs + "sheet",
                new XAttribute("name", safeName),
                new XAttribute("sheetId", (i + 1).ToString(CultureInfo.InvariantCulture)),
                new XAttribute(RelNs + "id", $"rId{i + 1}")));
        }

        return new XDocument(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(MainNs + "workbook",
                new XAttribute(XNamespace.Xmlns + "r", RelNs),
                sheetsEl));
    }

    private static XDocument BuildWorkbookRels(int sheetCount)
    {
        var rels = new XElement(PkgRelNs + "Relationships");
        for (var i = 1; i <= sheetCount; i++)
        {
            rels.Add(new XElement(PkgRelNs + "Relationship",
                new XAttribute("Id", $"rId{i}"),
                new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"),
                new XAttribute("Target", $"worksheets/sheet{i}.xml")));
        }

        rels.Add(new XElement(PkgRelNs + "Relationship",
            new XAttribute("Id", $"rId{sheetCount + 1}"),
            new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles"),
            new XAttribute("Target", "styles.xml")));

        return new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), rels);
    }

    private static XDocument BuildStylesXml() =>
        new(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(MainNs + "styleSheet",
                new XElement(MainNs + "fonts", new XAttribute("count", "2"),
                    new XElement(MainNs + "font",
                        new XElement(MainNs + "sz", new XAttribute("val", "11")),
                        new XElement(MainNs + "name", new XAttribute("val", "Calibri"))),
                    new XElement(MainNs + "font",
                        new XElement(MainNs + "b"),
                        new XElement(MainNs + "sz", new XAttribute("val", "11")),
                        new XElement(MainNs + "name", new XAttribute("val", "Calibri")))),
                new XElement(MainNs + "fills", new XAttribute("count", "2"),
                    new XElement(MainNs + "fill", new XElement(MainNs + "patternFill", new XAttribute("patternType", "none"))),
                    new XElement(MainNs + "fill", new XElement(MainNs + "patternFill", new XAttribute("patternType", "gray125")))),
                new XElement(MainNs + "borders", new XAttribute("count", "1"),
                    new XElement(MainNs + "border")),
                new XElement(MainNs + "cellXfs", new XAttribute("count", "3"),
                    new XElement(MainNs + "xf", new XAttribute("numFmtId", "0"), new XAttribute("fontId", "0"), new XAttribute("fillId", "0"), new XAttribute("borderId", "0")),
                    new XElement(MainNs + "xf", new XAttribute("numFmtId", "0"), new XAttribute("fontId", "1"), new XAttribute("fillId", "0"), new XAttribute("borderId", "0"), new XAttribute("applyFont", "1")),
                    new XElement(MainNs + "xf", new XAttribute("numFmtId", "4"), new XAttribute("fontId", "0"), new XAttribute("fillId", "0"), new XAttribute("borderId", "0"), new XAttribute("applyNumberFormat", "1")))));

    private static XDocument BuildSheetXml(XlsxSheet sheet)
    {
        var sheetData = new XElement(MainNs + "sheetData");

        // Header row (style 1 = bold)
        var headerRow = new XElement(MainNs + "row", new XAttribute("r", "1"));
        for (var col = 0; col < sheet.Headers.Count; col++)
        {
            headerRow.Add(BuildStringCell(col, 1, sheet.Headers[col], styleIndex: 1));
        }
        sheetData.Add(headerRow);

        for (var r = 0; r < sheet.Rows.Count; r++)
        {
            var rowNum = r + 2;
            var rowEl = new XElement(MainNs + "row", new XAttribute("r", rowNum.ToString(CultureInfo.InvariantCulture)));
            var cells = sheet.Rows[r];
            for (var col = 0; col < cells.Count; col++)
            {
                var cell = cells[col];
                if (cell.IsNumeric && cell.Value is decimal or int or long or double)
                {
                    var numericText = Convert.ToDecimal(cell.Value, CultureInfo.InvariantCulture)
                        .ToString("0.00", CultureInfo.InvariantCulture);
                    rowEl.Add(new XElement(MainNs + "c",
                        new XAttribute("r", GetCellRef(col, rowNum)),
                        new XAttribute("s", "2"),
                        new XElement(MainNs + "v", numericText)));
                }
                else
                {
                    var text = cell.Value switch
                    {
                        null => string.Empty,
                        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        decimal dec => dec.ToString("0.00", CultureInfo.InvariantCulture),
                        _ => cell.Value.ToString() ?? string.Empty
                    };
                    rowEl.Add(BuildStringCell(col, rowNum, SanitizeFormulaInjection(text), styleIndex: 0));
                }
            }
            sheetData.Add(rowEl);
        }

        return new XDocument(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(MainNs + "worksheet", sheetData));
    }

    private static XElement BuildStringCell(int colIndex, int rowNum, string text, int styleIndex) =>
        new(MainNs + "c",
            new XAttribute("r", GetCellRef(colIndex, rowNum)),
            new XAttribute("t", "inlineStr"),
            new XAttribute("s", styleIndex.ToString(CultureInfo.InvariantCulture)),
            new XElement(MainNs + "is", new XElement(MainNs + "t", StripInvalidXmlChars(text))));

    private static string GetCellRef(int colIndex, int rowNum)
    {
        var dividend = colIndex + 1;
        var colName = string.Empty;
        while (dividend > 0)
        {
            var modulo = (dividend - 1) % 26;
            colName = (char)('A' + modulo) + colName;
            dividend = (dividend - modulo) / 26;
        }
        return colName + rowNum.ToString(CultureInfo.InvariantCulture);
    }

    private static string SanitizeSheetName(string name, int fallbackIndex)
    {
        var cleaned = new string(name.Where(c => c is not ('\\' or '/' or '?' or '*' or '[' or ']' or ':')).ToArray()).Trim();
        if (string.IsNullOrEmpty(cleaned))
        {
            return $"Sheet{fallbackIndex}";
        }
        return cleaned.Length > 31 ? cleaned[..31] : cleaned;
    }

    private static string SanitizeFormulaInjection(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            return "'" + value;
        }
        return value;
    }

    private static string StripInvalidXmlChars(string value) =>
        new(value.Where(c => c is '\t' or '\n' or '\r' || (c >= 0x20 && c <= 0xD7FF) || (c >= 0xE000 && c <= 0xFFFD)).ToArray());
}
