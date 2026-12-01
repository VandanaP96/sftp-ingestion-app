using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Meduit.ShareNormalizer
{
    /// <summary>
    /// Writes a real .xlsx workbook using only the in-box BCL - no NuGet, matching this half of the
    /// codebase's zero-downloadable-dependency rule (System.IO.Compression ships with .NET
    /// Framework 4.5+). Added 2026-09-02 for the client/enable coverage report, which is a
    /// client-facing document and wanted as a workbook rather than a CSV.
    ///
    /// Deliberately minimal: cell values are written as INLINE STRINGS, which removes the need for a
    /// sharedStrings part and its index bookkeeping entirely - the single most error-prone piece of
    /// hand-rolled OOXML. Numbers are written as numeric cells so Excel still sums/filters them.
    /// Row one of each sheet is styled bold via a single named style, and freeze panes plus an
    /// autofilter are applied so the sheet is usable the moment it opens.
    ///
    /// Not a general-purpose Excel library - it does exactly what this report needs.
    /// </summary>
    internal sealed class XlsxWriter
    {
        internal sealed class Sheet
        {
            public string Name;

            public List<string> Headers = new List<string>();

            public List<List<object>> Rows = new List<List<object>>();

            public Sheet(string name)
            {
                Name = name;
            }

            public void AddRow(params object[] values)
            {
                Rows.Add(new List<object>(values));
            }
        }

        private readonly List<Sheet> _sheets = new List<Sheet>();

        public Sheet AddSheet(string name)
        {
            Sheet sheet = new Sheet(SafeSheetName(name));
            _sheets.Add(sheet);
            return sheet;
        }

        /// <summary>Excel rejects these characters in a sheet name, and caps it at 31 characters.</summary>
        private static string SafeSheetName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "Sheet";

            foreach (char bad in new[] { ':', '\\', '/', '?', '*', '[', ']' })
            {
                name = name.Replace(bad, ' ');
            }

            name = name.Trim();

            return name.Length > 31 ? name.Substring(0, 31) : name;
        }

        public void Save(string path)
        {
            string folder = Path.GetDirectoryName(path);

            if (!string.IsNullOrWhiteSpace(folder))
            {
                Directory.CreateDirectory(folder);
            }

            // Write to a temp file and move into place, so a failure part-way through can never
            // leave a half-written workbook where a complete one is expected - the same atomic-write
            // discipline Scanner uses for normalized files.
            string temp = path + ".partial_" + Guid.NewGuid().ToString("N");

            try
            {
                using (FileStream fs = new FileStream(temp, FileMode.Create, FileAccess.Write))
                using (ZipArchive zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    Write(zip, "[Content_Types].xml", ContentTypes());
                    Write(zip, "_rels/.rels", RootRels());
                    Write(zip, "xl/workbook.xml", Workbook());
                    Write(zip, "xl/_rels/workbook.xml.rels", WorkbookRels());
                    Write(zip, "xl/styles.xml", Styles());

                    for (int i = 0; i < _sheets.Count; i++)
                    {
                        Write(zip, "xl/worksheets/sheet" + (i + 1) + ".xml", SheetXml(_sheets[i]));
                    }
                }

                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                File.Move(temp, path);
            }
            catch
            {
                try { if (File.Exists(temp)) File.Delete(temp); }
                catch { }

                throw;
            }
        }

        private static void Write(ZipArchive zip, string entryName, string content)
        {
            ZipArchiveEntry entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);

            using (Stream stream = entry.Open())
            using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(content);
            }
        }

        private string ContentTypes()
        {
            StringBuilder sb = new StringBuilder();

            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
            sb.Append("<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
            sb.Append("<Default Extension=\"xml\" ContentType=\"application/xml\"/>");
            sb.Append("<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>");
            sb.Append("<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");

            for (int i = 0; i < _sheets.Count; i++)
            {
                sb.Append("<Override PartName=\"/xl/worksheets/sheet");
                sb.Append(i + 1);
                sb.Append(".xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
            }

            sb.Append("</Types>");
            return sb.ToString();
        }

        private static string RootRels()
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>"
                 + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
                 + "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>"
                 + "</Relationships>";
        }

        private string Workbook()
        {
            StringBuilder sb = new StringBuilder();

            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" ");
            sb.Append("xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">");
            sb.Append("<sheets>");

            for (int i = 0; i < _sheets.Count; i++)
            {
                sb.Append("<sheet name=\"");
                sb.Append(Escape(_sheets[i].Name));
                sb.Append("\" sheetId=\"");
                sb.Append(i + 1);
                sb.Append("\" r:id=\"rId");
                sb.Append(i + 1);
                sb.Append("\"/>");
            }

            sb.Append("</sheets></workbook>");
            return sb.ToString();
        }

        private string WorkbookRels()
        {
            StringBuilder sb = new StringBuilder();

            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");

            for (int i = 0; i < _sheets.Count; i++)
            {
                sb.Append("<Relationship Id=\"rId");
                sb.Append(i + 1);
                sb.Append("\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet");
                sb.Append(i + 1);
                sb.Append(".xml\"/>");
            }

            // The styles part must come after the sheets so its relationship id does not collide.
            sb.Append("<Relationship Id=\"rId");
            sb.Append(_sheets.Count + 1);
            sb.Append("\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");

            sb.Append("</Relationships>");
            return sb.ToString();
        }

        /// <summary>Two cell formats: 0 = normal, 1 = bold (used for the header row).</summary>
        private static string Styles()
        {
            // Structure deliberately mirrors what openpyxl itself emits - a known-good, round-trips-
            // in-Excel baseline - with one addition: a second (bold) font and a second cellXf that
            // uses it, for the header row. Hand-rolled variants of this part are exactly where a
            // minimal OOXML writer goes wrong: omit the numFmts/cellStyles elements, or the
            // font's family/scheme children, and strict readers report "workbook contains no
            // default style" and substitute their own.
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>"
                 + "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">"
                 + "<numFmts count=\"0\"/>"
                 + "<fonts count=\"2\">"
                 + "<font><name val=\"Calibri\"/><family val=\"2\"/><color theme=\"1\"/><sz val=\"11\"/><scheme val=\"minor\"/></font>"
                 + "<font><name val=\"Calibri\"/><family val=\"2\"/><b/><color theme=\"1\"/><sz val=\"11\"/><scheme val=\"minor\"/></font>"
                 + "</fonts>"
                 + "<fills count=\"2\">"
                 + "<fill><patternFill/></fill>"
                 + "<fill><patternFill patternType=\"gray125\"/></fill>"
                 + "</fills>"
                 + "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>"
                 + "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>"
                 + "<cellXfs count=\"2\">"
                 + "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>"
                 + "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/>"
                 + "</cellXfs>"
                 + "<cellStyles count=\"1\">"
                 + "<cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\" hidden=\"0\"/>"
                 + "</cellStyles>"
                 + "<tableStyles count=\"0\" defaultTableStyle=\"TableStyleMedium9\" defaultPivotStyle=\"PivotStyleLight16\"/>"
                 + "</styleSheet>";
        }

        private static string ColumnName(int index)
        {
            string name = "";

            index++;

            while (index > 0)
            {
                int remainder = (index - 1) % 26;
                name = (char)('A' + remainder) + name;
                index = (index - 1) / 26;
            }

            return name;
        }

        private static string SheetXml(Sheet sheet)
        {
            StringBuilder sb = new StringBuilder();

            int columns = sheet.Headers.Count;
            int totalRows = sheet.Rows.Count + 1;

            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");

            sb.Append("<sheetViews><sheetView workbookViewId=\"0\">");
            sb.Append("<pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/>");
            sb.Append("</sheetView></sheetViews>");

            sb.Append("<sheetData>");

            sb.Append("<row r=\"1\">");
            for (int c = 0; c < columns; c++)
            {
                AppendCell(sb, ColumnName(c) + "1", sheet.Headers[c], true);
            }
            sb.Append("</row>");

            for (int r = 0; r < sheet.Rows.Count; r++)
            {
                List<object> row = sheet.Rows[r];

                sb.Append("<row r=\"");
                sb.Append(r + 2);
                sb.Append("\">");

                for (int c = 0; c < row.Count && c < columns; c++)
                {
                    AppendCell(sb, ColumnName(c) + (r + 2), row[c], false);
                }

                sb.Append("</row>");
            }

            sb.Append("</sheetData>");

            if (columns > 0)
            {
                sb.Append("<autoFilter ref=\"A1:");
                sb.Append(ColumnName(columns - 1));
                sb.Append(Math.Max(totalRows, 1));
                sb.Append("\"/>");
            }

            sb.Append("</worksheet>");
            return sb.ToString();
        }

        private static void AppendCell(StringBuilder sb, string reference, object value, bool bold)
        {
            if (value == null)
            {
                return;
            }

            string style = bold ? " s=\"1\"" : "";

            if (value is int || value is long || value is double || value is decimal)
            {
                sb.Append("<c r=\"");
                sb.Append(reference);
                sb.Append("\"");
                sb.Append(style);
                sb.Append("><v>");
                sb.Append(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture));
                sb.Append("</v></c>");
                return;
            }

            string text = value.ToString();

            if (text.Length == 0)
            {
                return;
            }

            sb.Append("<c r=\"");
            sb.Append(reference);
            sb.Append("\"");
            sb.Append(style);
            sb.Append(" t=\"inlineStr\"><is><t xml:space=\"preserve\">");
            sb.Append(Escape(text));
            sb.Append("</t></is></c>");
        }

        /// <summary>
        /// XML-escapes text and strips control characters, which are illegal in XML 1.0 and would
        /// otherwise make Excel refuse to open the file - real client/path strings do occasionally
        /// contain them.
        /// </summary>
        private static string Escape(string value)
        {
            StringBuilder sb = new StringBuilder(value.Length + 16);

            foreach (char ch in value)
            {
                switch (ch)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '"': sb.Append("&quot;"); break;
                    case '\'': sb.Append("&apos;"); break;
                    default:
                        if (ch == '\t' || ch == '\n' || ch == '\r' || ch >= ' ')
                        {
                            sb.Append(ch);
                        }
                        break;
                }
            }

            return sb.ToString();
        }
    }
}
