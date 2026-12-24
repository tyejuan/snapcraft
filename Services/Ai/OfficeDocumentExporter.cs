using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using SnapCraft.Models;
using SnapCraft.Native;

namespace SnapCraft.Services.Ai;

/// <summary>
/// Zero-dependency native Office OpenXML (.xlsx / .pptx / .docx) generator and Win32 CF_HTML table clipboard exporter.
/// </summary>
public static class OfficeDocumentExporter
{
    private static readonly uint CfHtml = Win32.RegisterClipboardFormat("HTML Format");

    // ---- 1. One-Click Pasteable Excel Table (Win32 CF_HTML + TSV fallback) ----

    public static bool CopyTableAsHtmlToClipboard(AiTableDocument doc)
    {
        string htmlFragment = BuildHtmlTable(doc);
        byte[] cfHtmlBytes = BuildCfHtmlPayload(htmlFragment);
        string tsv = BuildTsvText(doc);
        byte[] utf16Bytes = Encoding.Unicode.GetBytes(tsv + "\0");

        for (int attempt = 0; attempt < 8; attempt++)
        {
            if (Win32.OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    if (!Win32.EmptyClipboard()) return false;
                    bool ok = true;
                    if (CfHtml != 0) ok &= SetClipboardBytes(CfHtml, cfHtmlBytes);
                    ok &= SetClipboardBytes(Win32.CF_UNICODETEXT, utf16Bytes);
                    return ok;
                }
                finally
                {
                    Win32.CloseClipboard();
                }
            }
            Thread.Sleep(30);
        }
        return false;
    }

    private static bool SetClipboardBytes(uint format, byte[] data)
    {
        IntPtr hGlobal = Win32.GlobalAlloc(Win32.GMEM_MOVEABLE, (UIntPtr)data.Length);
        if (hGlobal == IntPtr.Zero) return false;
        IntPtr ptr = Win32.GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero) { Win32.GlobalFree(hGlobal); return false; }
        try { Marshal.Copy(data, 0, ptr, data.Length); }
        finally { Win32.GlobalUnlock(hGlobal); }
        if (Win32.SetClipboardData(format, hGlobal) == IntPtr.Zero)
        {
            Win32.GlobalFree(hGlobal);
            return false;
        }
        return true;
    }

    private static byte[] BuildCfHtmlPayload(string fragment)
    {
        const string headerTemplate =
            "Version:0.9\r\nStartHTML:0000000000\r\nEndHTML:0000000000\r\nStartFragment:0000000000\r\nEndFragment:0000000000\r\n";
        const string prefix = "<html><body><!--StartFragment-->";
        const string suffix = "<!--EndFragment--></body></html>";

        byte[] prefixBytes = Encoding.UTF8.GetBytes(prefix);
        byte[] fragBytes = Encoding.UTF8.GetBytes(fragment);
        byte[] suffixBytes = Encoding.UTF8.GetBytes(suffix);

        int startHtml = Encoding.UTF8.GetByteCount(headerTemplate);
        int startFragment = startHtml + prefixBytes.Length;
        int endFragment = startFragment + fragBytes.Length;
        int endHtml = endFragment + suffixBytes.Length;

        string header =
            $"Version:0.9\r\nStartHTML:{startHtml:D10}\r\nEndHTML:{endHtml:D10}\r\nStartFragment:{startFragment:D10}\r\nEndFragment:{endFragment:D10}\r\n";

        using var ms = new MemoryStream();
        ms.Write(Encoding.UTF8.GetBytes(header));
        ms.Write(prefixBytes);
        ms.Write(fragBytes);
        ms.Write(suffixBytes);
        ms.WriteByte(0);
        return ms.ToArray();
    }

    private static string BuildHtmlTable(AiTableDocument doc)
    {
        var (spanMap, covered) = ParseMergeSpans(doc.Merges);
        var sb = new StringBuilder();
        sb.Append("<table border=\"1\" cellspacing=\"0\" cellpadding=\"4\" style=\"border-collapse:collapse;font-family:'Microsoft YaHei UI',Calibri,sans-serif;font-size:11pt;\">");

        for (int r = 0; r < doc.Rows.Count; r++)
        {
            var row = doc.Rows[r];
            sb.Append("<tr>");
            for (int c = 0; c < row.Cells.Count; c++)
            {
                if (covered.Contains((r, c))) continue;
                var cell = row.Cells[c];
                string tag = row.IsHeader ? "th" : "td";
                sb.Append('<').Append(tag);
                if (spanMap.TryGetValue((r, c), out var sp))
                {
                    if (sp.rowSpan > 1) sb.Append($" rowspan=\"{sp.rowSpan}\"");
                    if (sp.colSpan > 1) sb.Append($" colspan=\"{sp.colSpan}\"");
                }
                var style = new StringBuilder("border:1px solid #cbd5e1;");
                if (!string.IsNullOrWhiteSpace(cell.Align)) style.Append($"text-align:{cell.Align};");
                if (cell.Bold || row.IsHeader) style.Append("font-weight:bold;");
                if (IsValidHex(cell.BgColor)) style.Append($"background-color:{cell.BgColor};");
                else if (row.IsHeader) style.Append("background-color:#e2e8f0;");
                if (IsValidHex(cell.FgColor)) style.Append($"color:{cell.FgColor};");
                sb.Append($" style=\"{style}\">{EscXml(cell.Value)}</{tag}>");
            }
            sb.Append("</tr>");
        }
        sb.Append("</table>");
        return sb.ToString();
    }

    private static string BuildTsvText(AiTableDocument doc)
    {
        var sb = new StringBuilder();
        foreach (var row in doc.Rows)
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(string.Join("\t", row.Cells.Select(c => c.Value.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '))));
        }
        return sb.ToString();
    }

    // ---- 2. Native OpenXML Excel (.xlsx) Export ----

    public static void ExportToXlsx(AiTableDocument doc, string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        if (File.Exists(outputPath)) File.Delete(outputPath);

        string sheetName = SanitizeSheetName(doc.SheetName);
        int maxCols = doc.Rows.Count > 0 ? doc.Rows.Max(r => r.Cells.Count) : 1;

        using var zip = ZipFile.Open(outputPath, ZipArchiveMode.Create);

        WriteZipText(zip, "[Content_Types].xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
              <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
              <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
            </Types>
            """);

        WriteZipText(zip, "_rels/.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
            </Relationships>
            """);

        WriteZipText(zip, "xl/workbook.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
              <sheets><sheet name="{EscXml(sheetName)}" sheetId="1" r:id="rId1"/></sheets>
            </workbook>
            """);

        WriteZipText(zip, "xl/_rels/workbook.xml.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
              <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
            </Relationships>
            """);

        // Styles: 0=default, 1=header(bold+blue-gray fill+center), 2=bold body, 3=right-aligned number, 4=percent
        WriteZipText(zip, "xl/styles.xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <fonts count="2">
                <font><sz val="11"/><name val="Microsoft YaHei UI"/></font>
                <font><b/><sz val="11"/><color rgb="FF0F172A"/><name val="Microsoft YaHei UI"/></font>
              </fonts>
              <fills count="3">
                <fill><patternFill patternType="none"/></fill>
                <fill><patternFill patternType="gray125"/></fill>
                <fill><patternFill patternType="solid"><fgColor rgb="FFE2E8F0"/><bgColor indexed="64"/></patternFill></fill>
              </fills>
              <borders count="2">
                <border><left/><right/><top/><bottom/><diagonal/></border>
                <border>
                  <left style="thin"><color rgb="FFCBD5E1"/></left>
                  <right style="thin"><color rgb="FFCBD5E1"/></right>
                  <top style="thin"><color rgb="FFCBD5E1"/></top>
                  <bottom style="thin"><color rgb="FFCBD5E1"/></bottom>
                </border>
              </borders>
              <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
              <cellXfs count="5">
                <xf numFmtId="0" fontId="0" fillId="0" borderId="1" applyBorder="1"><alignment vertical="center" wrapText="1"/></xf>
                <xf numFmtId="0" fontId="1" fillId="2" borderId="1" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment horizontal="center" vertical="center" wrapText="1"/></xf>
                <xf numFmtId="0" fontId="1" fillId="0" borderId="1" applyFont="1" applyBorder="1"><alignment vertical="center" wrapText="1"/></xf>
                <xf numFmtId="0" fontId="0" fillId="0" borderId="1" applyBorder="1" applyAlignment="1"><alignment horizontal="right" vertical="center"/></xf>
                <xf numFmtId="10" fontId="0" fillId="0" borderId="1" applyNumberFormat="1" applyBorder="1" applyAlignment="1"><alignment horizontal="right" vertical="center"/></xf>
              </cellXfs>
            </styleSheet>
            """);

        // Compute auto column widths
        double[] colWidths = new double[Math.Max(1, maxCols)];
        Array.Fill(colWidths, 12.0);
        foreach (var row in doc.Rows)
        {
            for (int c = 0; c < row.Cells.Count; c++)
            {
                string val = row.Cells[c].Value ?? string.Empty;
                int visualLen = val.Sum(ch => ch > 127 ? 2 : 1);
                colWidths[c] = Math.Clamp(Math.Max(colWidths[c], visualLen + 4), 10, 44);
            }
        }

        var sheetXml = new StringBuilder();
        sheetXml.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""");
        sheetXml.Append("""<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><cols>""");
        for (int c = 0; c < colWidths.Length; c++)
        {
            sheetXml.Append($"""<col min="{c + 1}" max="{c + 1}" width="{colWidths[c].ToString("F1", CultureInfo.InvariantCulture)}" customWidth="1"/>""");
        }
        sheetXml.Append("</cols><sheetData>");

        for (int r = 0; r < doc.Rows.Count; r++)
        {
            var row = doc.Rows[r];
            sheetXml.Append($"""<row r="{r + 1}">""");
            for (int c = 0; c < row.Cells.Count; c++)
            {
                var cell = row.Cells[c];
                string cellRef = $"{ColIndexToName(c)}{r + 1}";
                string raw = cell.Value?.Trim() ?? string.Empty;

                if (cell.Type == "percent" && raw.EndsWith('%') &&
                    double.TryParse(raw.TrimEnd('%').Replace(",", ""), NumberStyles.Any, CultureInfo.InvariantCulture, out double pctVal))
                {
                    sheetXml.Append($"""<c r="{cellRef}" s="4"><v>{(pctVal / 100.0).ToString(CultureInfo.InvariantCulture)}</v></c>""");
                }
                else if (cell.Type == "number" &&
                    double.TryParse(raw.Replace(",", ""), NumberStyles.Any, CultureInfo.InvariantCulture, out double numVal))
                {
                    int s = row.IsHeader ? 1 : (cell.Bold ? 2 : 3);
                    sheetXml.Append($"""<c r="{cellRef}" s="{s}"><v>{numVal.ToString(CultureInfo.InvariantCulture)}</v></c>""");
                }
                else
                {
                    int s = row.IsHeader ? 1 : (cell.Bold ? 2 : 0);
                    sheetXml.Append($"""<c r="{cellRef}" t="inlineStr" s="{s}"><is><t>{EscXml(cell.Value ?? string.Empty)}</t></is></c>""");
                }
            }
            sheetXml.Append("</row>");
        }
        sheetXml.Append("</sheetData>");

        var validMerges = doc.Merges.Where(m => !string.IsNullOrWhiteSpace(m) && m.Contains(':')).Distinct().ToList();
        if (validMerges.Count > 0)
        {
            sheetXml.Append($"""<mergeCells count="{validMerges.Count}">""");
            foreach (string m in validMerges)
            {
                sheetXml.Append($"""<mergeCell ref="{EscXml(m.Trim().ToUpperInvariant())}"/>""");
            }
            sheetXml.Append("</mergeCells>");
        }
        sheetXml.Append("</worksheet>");

        WriteZipText(zip, "xl/worksheets/sheet1.xml", sheetXml.ToString());
    }

    // ---- 3. Native OpenXML PowerPoint (.pptx) Export (with cropped image regions) ----

    public static void ExportToPptx(AiSlideDocument doc, Bitmap sourceImage, string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        if (File.Exists(outputPath)) File.Delete(outputPath);

        const long SlideW = 12192000L; // 13.333 in (16:9 widescreen)
        const long SlideH = 6858000L;  // 7.5 in

        using var zip = ZipFile.Open(outputPath, ZipArchiveMode.Create);

        WriteZipText(zip, "[Content_Types].xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Default Extension="png" ContentType="image/png"/>
              <Override PartName="/ppt/presentation.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml"/>
              <Override PartName="/ppt/slides/slide1.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slide+xml"/>
            </Types>
            """);

        WriteZipText(zip, "_rels/.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="ppt/presentation.xml"/>
            </Relationships>
            """);

        WriteZipText(zip, "ppt/presentation.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <p:presentation xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"
                            xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"
                            xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main">
              <p:sldIdLst><p:sldId id="256" r:id="rId1"/></p:sldIdLst>
              <p:sldSz cx="{SlideW}" cy="{SlideH}"/>
              <p:notesSz cx="6858000" cy="9144000"/>
            </p:presentation>
            """);

        WriteZipText(zip, "ppt/_rels/presentation.xml.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide" Target="slides/slide1.xml"/>
            </Relationships>
            """);

        string bgHex = StripHash(doc.BackgroundColor, "FFFFFF");
        var spTree = new StringBuilder();
        var slideRels = new StringBuilder();
        slideRels.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");

        int shapeId = 2;
        int imgIdx = 1;

        foreach (var el in doc.Elements)
        {
            long x = (long)Math.Round(Math.Clamp(el.X, 0, 0.98) * SlideW);
            long y = (long)Math.Round(Math.Clamp(el.Y, 0, 0.98) * SlideH);
            long w = Math.Max(300000L, (long)Math.Round(Math.Clamp(el.W, 0.03, 1.0) * SlideW));
            long h = Math.Max(200000L, (long)Math.Round(Math.Clamp(el.H, 0.03, 1.0) * SlideH));

            if (el.Kind == "image_region")
            {
                byte[]? pngBytes = TryCropNormalizedRegionPng(sourceImage, el.X, el.Y, el.W, el.H);
                if (pngBytes is null) continue;
                string relId = $"rIdImg{imgIdx}";
                string mediaPath = $"ppt/media/image{imgIdx}.png";
                WriteZipBytes(zip, mediaPath, pngBytes);
                slideRels.Append($"""<Relationship Id="{relId}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/image" Target="../media/image{imgIdx}.png"/>""");
                imgIdx++;

                spTree.Append($"""
                    <p:pic>
                      <p:nvPicPr><p:cNvPr id="{shapeId++}" name="Image {imgIdx}"/><p:cNvPicPr/><p:nvPr/></p:nvPicPr>
                      <p:blipFill><a:blip r:embed="{relId}"/><a:stretch><a:fillRect/></a:stretch></p:blipFill>
                      <p:spPr><a:xfrm><a:off x="{x}" y="{y}"/><a:ext cx="{w}" cy="{h}"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom></p:spPr>
                    </p:pic>
                    """);
            }
            else if (el.Kind == "table" && el.Table is { Rows.Count: > 0 })
            {
                spTree.Append(BuildPptTableXml(shapeId++, el.Table, x, y, w, h));
            }
            else if (el.Kind == "shape")
            {
                string fillHex = StripHash(el.FillColor, "F1F5F9");
                string borderHex = StripHash(el.BorderColor, "CBD5E1");
                spTree.Append($"""
                    <p:sp>
                      <p:nvSpPr><p:cNvPr id="{shapeId++}" name="Shape {shapeId}"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>
                      <p:spPr>
                        <a:xfrm><a:off x="{x}" y="{y}"/><a:ext cx="{w}" cy="{h}"/></a:xfrm>
                        <a:prstGeom prst="roundRect"><a:avLst/></a:prstGeom>
                        <a:solidFill><a:srgbClr val="{fillHex}"/></a:solidFill>
                        <a:ln w="12700"><a:solidFill><a:srgbClr val="{borderHex}"/></a:solidFill></a:ln>
                      </p:spPr>
                    </p:sp>
                    """);
            }
            else
            {
                string txtColor = StripHash(el.TextColor, "0F172A");
                int sz = (int)Math.Round(Math.Clamp(el.FontSize, 10, 60) * 100);
                string boldAttr = el.Bold ? " b=\"1\"" : "";
                string algn = el.Align switch { "center" => "ctr", "right" => "r", _ => "l" };

                var paras = new StringBuilder();
                foreach (string line in (el.Text ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
                {
                    paras.Append($"""<a:p><a:pPr algn="{algn}"/><a:r><a:rPr lang="zh-CN" sz="{sz}"{boldAttr}><a:solidFill><a:srgbClr val="{txtColor}"/></a:solidFill><a:latin typeface="Microsoft YaHei UI"/><a:ea typeface="Microsoft YaHei UI"/></a:rPr><a:t>{EscXml(line)}</a:t></a:r></a:p>""");
                }

                spTree.Append($"""
                    <p:sp>
                      <p:nvSpPr><p:cNvPr id="{shapeId++}" name="TextBox {shapeId}"/><p:cNvSpPr txBox="1"/><p:nvPr/></p:nvSpPr>
                      <p:spPr><a:xfrm><a:off x="{x}" y="{y}"/><a:ext cx="{w}" cy="{h}"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom><a:noFill/></p:spPr>
                      <p:txBody><a:bodyPr wrap="square"/><a:lstStyle/>{paras}</p:txBody>
                    </p:sp>
                    """);
            }
        }

        slideRels.Append("</Relationships>");
        WriteZipText(zip, "ppt/slides/_rels/slide1.xml.rels", slideRels.ToString());

        WriteZipText(zip, "ppt/slides/slide1.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <p:sld xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"
                   xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"
                   xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main">
              <p:cSld>
                <p:bg><p:bgPr><a:solidFill><a:srgbClr val="{bgHex}"/></a:solidFill><a:effectLst/></p:bgPr></p:bg>
                <p:spTree>
                  <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
                  <p:grpSpPr/>
                  {spTree}
                </p:spTree>
              </p:cSld>
            </p:sld>
            """);
    }

    private static string BuildPptTableXml(int id, AiTableDocument table, long x, long y, long w, long h)
    {
        int cols = Math.Max(1, table.Rows.Max(r => r.Cells.Count));
        long colW = w / cols;
        long rowH = Math.Max(280000L, h / Math.Max(1, table.Rows.Count));

        var sb = new StringBuilder();
        sb.Append($"""
            <p:graphicFrame>
              <p:nvGraphicFramePr><p:cNvPr id="{id}" name="Table {id}"/><p:cNvGraphicFramePr/><p:nvPr/></p:nvGraphicFramePr>
              <p:xfrm><a:off x="{x}" y="{y}"/><a:ext cx="{w}" cy="{h}"/></p:xfrm>
              <a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/table">
                <a:tbl><a:tblPr firstRow="1" bandRow="1"/><a:tblGrid>
            """);
        for (int c = 0; c < cols; c++) sb.Append($"""<a:gridCol w="{colW}"/>""");
        sb.Append("</a:tblGrid>");

        foreach (var row in table.Rows)
        {
            sb.Append($"""<a:tr h="{rowH}">""");
            for (int c = 0; c < cols; c++)
            {
                string val = c < row.Cells.Count ? row.Cells[c].Value : string.Empty;
                string boldAttr = row.IsHeader ? " b=\"1\"" : "";
                string fill = row.IsHeader ? "<a:solidFill><a:srgbClr val=\"E2E8F0\"/></a:solidFill>" : "";
                sb.Append($"""<a:tc><a:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:rPr lang="zh-CN" sz="1200"{boldAttr}/><a:t>{EscXml(val)}</a:t></a:r></a:p></a:txBody><a:tcPr>{fill}</a:tcPr></a:tc>""");
            }
            sb.Append("</a:tr>");
        }
        sb.Append("</a:tbl></a:graphicData></a:graphic></p:graphicFrame>");
        return sb.ToString();
    }

    // ---- 4. Native OpenXML Word (.docx) Export ----

    public static void ExportToDocx(AiWordDocument doc, Bitmap sourceImage, string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        if (File.Exists(outputPath)) File.Delete(outputPath);

        using var zip = ZipFile.Open(outputPath, ZipArchiveMode.Create);

        WriteZipText(zip, "[Content_Types].xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Default Extension="png" ContentType="image/png"/>
              <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
            </Types>
            """);

        WriteZipText(zip, "_rels/.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
            </Relationships>
            """);

        var body = new StringBuilder();
        foreach (var blk in doc.Blocks)
        {
            if (blk.Kind == "table" && blk.Table is { Rows.Count: > 0 })
            {
                body.Append("<w:tbl><w:tblPr><w:tblBorders><w:top w:val=\"single\" w:sz=\"4\" w:color=\"CBD5E1\"/><w:bottom w:val=\"single\" w:sz=\"4\" w:color=\"CBD5E1\"/><w:left w:val=\"single\" w:sz=\"4\" w:color=\"CBD5E1\"/><w:right w:val=\"single\" w:sz=\"4\" w:color=\"CBD5E1\"/><w:insideH w:val=\"single\" w:sz=\"4\" w:color=\"CBD5E1\"/><w:insideV w:val=\"single\" w:sz=\"4\" w:color=\"CBD5E1\"/></w:tblBorders></w:tblPr>");
                foreach (var row in blk.Table.Rows)
                {
                    body.Append("<w:tr>");
                    foreach (var cell in row.Cells)
                    {
                        string b = row.IsHeader || cell.Bold ? "<w:b/>" : "";
                        body.Append($"<w:tc><w:p><w:r><w:rPr>{b}</w:rPr><w:t>{EscXml(cell.Value)}</w:t></w:r></w:p></w:tc>");
                    }
                    body.Append("</w:tr>");
                }
                body.Append("</w:tbl>");
            }
            else if (blk.Kind == "heading1")
            {
                body.Append($"<w:p><w:r><w:rPr><w:b/><w:sz w:val=\"32\"/></w:rPr><w:t>{EscXml(blk.Text)}</w:t></w:r></w:p>");
            }
            else if (blk.Kind == "heading2")
            {
                body.Append($"<w:p><w:r><w:rPr><w:b/><w:sz w:val=\"26\"/></w:rPr><w:t>{EscXml(blk.Text)}</w:t></w:r></w:p>");
            }
            else if (blk.Kind == "bullet")
            {
                body.Append($"<w:p><w:r><w:t>• {EscXml(blk.Text)}</w:t></w:r></w:p>");
            }
            else if (!string.IsNullOrWhiteSpace(blk.Text))
            {
                body.Append($"<w:p><w:r><w:t>{EscXml(blk.Text)}</w:t></w:r></w:p>");
            }
        }

        WriteZipText(zip, "word/document.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
              <w:body>{body}</w:body>
            </w:document>
            """);
    }

    // ---- Helpers ----

    private static byte[]? TryCropNormalizedRegionPng(Bitmap src, double nx, double ny, double nw, double nh)
    {
        int x = Math.Clamp((int)Math.Round(nx * src.Width), 0, Math.Max(0, src.Width - 2));
        int y = Math.Clamp((int)Math.Round(ny * src.Height), 0, Math.Max(0, src.Height - 2));
        int w = Math.Clamp((int)Math.Round(nw * src.Width), 2, src.Width - x);
        int h = Math.Clamp((int)Math.Round(nh * src.Height), 2, src.Height - y);
        if (w < 2 || h < 2) return null;

        using var cropped = ScreenCaptureService.CropBitmap(src, new RectI(x, y, w, h));
        using var ms = new MemoryStream();
        cropped.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static (Dictionary<(int r, int c), (int rowSpan, int colSpan)> spans, HashSet<(int r, int c)> covered) ParseMergeSpans(List<string> merges)
    {
        var spans = new Dictionary<(int, int), (int, int)>();
        var covered = new HashSet<(int, int)>();
        foreach (string m in merges)
        {
            var parts = m.Split(':');
            if (parts.Length != 2) continue;
            if (!TryParseCellRef(parts[0], out int r0, out int c0)) continue;
            if (!TryParseCellRef(parts[1], out int r1, out int c1)) continue;
            int minR = Math.Min(r0, r1), maxR = Math.Max(r0, r1);
            int minC = Math.Min(c0, c1), maxC = Math.Max(c0, c1);
            spans[(minR, minC)] = (maxR - minR + 1, maxC - minC + 1);
            for (int r = minR; r <= maxR; r++)
                for (int c = minC; c <= maxC; c++)
                    if (r != minR || c != minC) covered.Add((r, c));
        }
        return (spans, covered);
    }

    private static bool TryParseCellRef(string s, out int row, out int col)
    {
        row = col = 0;
        s = s.Trim().ToUpperInvariant();
        int i = 0;
        while (i < s.Length && char.IsLetter(s[i]))
        {
            col = col * 26 + (s[i] - 'A' + 1);
            i++;
        }
        if (i == 0 || i >= s.Length || !int.TryParse(s[i..], out int r) || r < 1) return false;
        row = r - 1;
        col -= 1;
        return true;
    }

    private static string ColIndexToName(int index)
    {
        var sb = new StringBuilder();
        int n = index + 1;
        while (n > 0)
        {
            n--;
            sb.Insert(0, (char)('A' + (n % 26)));
            n /= 26;
        }
        return sb.ToString();
    }

    private static string SanitizeSheetName(string? name)
    {
        string s = string.IsNullOrWhiteSpace(name) ? "Sheet1" : name.Trim();
        foreach (char bad in new[] { ':', '\\', '/', '?', '*', '[', ']' }) s = s.Replace(bad, '_');
        return s.Length > 31 ? s[..31] : s;
    }

    private static bool IsValidHex(string? hex) =>
        !string.IsNullOrWhiteSpace(hex) && hex.StartsWith('#') && hex.Length == 7;

    private static string StripHash(string? hex, string fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        string s = hex.Trim().TrimStart('#').ToUpperInvariant();
        return s.Length == 6 ? s : fallback;
    }

    private static string EscXml(string s) => SecurityElement.Escape(s) ?? string.Empty;

    private static void WriteZipText(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static void WriteZipBytes(ZipArchive zip, string entryName, byte[] data)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
        using var s = entry.Open();
        s.Write(data, 0, data.Length);
    }
}
