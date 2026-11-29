using System.Globalization;
using System.IO.Compression;
using System.Xml;

namespace RevitModelMcp.Core.Spreadsheets;

public static partial class Spreadsheet
{
    private static void WriteWorkbook(Stream output, SpreadsheetTable table, string sheet, CancellationToken cancellationToken)
    {
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, true);
        var count = 0;
        Part("[Content_Types].xml", writer =>
        {
            writer.WriteStartElement("Types", ContentTypes);
            Content("Default", "Extension", "rels", "application/vnd.openxmlformats-package.relationships+xml");
            Content("Default", "Extension", "xml", "application/xml");
            Content("Override", "PartName", "/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
            Content("Override", "PartName", "/xl/worksheets/sheet1.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
            writer.WriteEndElement();

            void Content(string tag, string attribute, string name, string type)
            {
                writer.WriteStartElement(tag, ContentTypes);
                writer.WriteAttributeString(attribute, name);
                writer.WriteAttributeString("ContentType", type);
                writer.WriteEndElement();
            }
        });
        Relationship("_rels/.rels", "officeDocument", "xl/workbook.xml");
        Relationship("xl/_rels/workbook.xml.rels", "worksheet", "worksheets/sheet1.xml");
        Part("xl/workbook.xml", writer =>
        {
            writer.WriteStartElement("workbook", SpreadsheetNamespace);
            writer.WriteStartElement("sheets", SpreadsheetNamespace);
            writer.WriteStartElement("sheet", SpreadsheetNamespace);
            writer.WriteAttributeString("name", sheet);
            writer.WriteAttributeString("sheetId", "1");
            writer.WriteAttributeString("r", "id", DocumentRelationships, "rId1");
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
        });
        Part("xl/worksheets/sheet1.xml", writer =>
        {
            writer.WriteStartElement("worksheet", SpreadsheetNamespace);
            writer.WriteStartElement("sheetData", SpreadsheetNamespace);
            var rowNumber = 1;
            var columns = Enumerable.Range(0, table.Columns.Length).Select(ColumnName).ToArray();
            WriteRow(table.Columns);
            foreach (var row in table.Rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WriteRow(row);
            }
            writer.WriteEndElement();
            writer.WriteEndElement();

            void WriteRow(object?[] row)
            {
                var number = (rowNumber++).ToString(CultureInfo.InvariantCulture);
                writer.WriteStartElement("row", SpreadsheetNamespace);
                writer.WriteAttributeString("r", number);
                for (var column = 0; column < row.Length; column++)
                {
                    var value = row[column];
                    if (value is null) continue;
                    writer.WriteStartElement("c", SpreadsheetNamespace);
                    writer.WriteAttributeString("r", columns[column] + number);
                    if (value is string text)
                    {
                        writer.WriteAttributeString("t", "inlineStr");
                        writer.WriteStartElement("is", SpreadsheetNamespace);
                        writer.WriteStartElement("t", SpreadsheetNamespace);
                        writer.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
                        writer.WriteString(text);
                        writer.WriteEndElement();
                        writer.WriteEndElement();
                    }
                    else if (value is bool boolean)
                    {
                        writer.WriteAttributeString("t", "b");
                        writer.WriteElementString("v", SpreadsheetNamespace, boolean ? "1" : "0");
                    }
                    else writer.WriteElementString("v", SpreadsheetNamespace, Scalar(value));
                    writer.WriteEndElement();
                }
                writer.WriteEndElement();
            }
        });

        void Relationship(string part, string type, string target) => Part(part, writer =>
        {
            writer.WriteStartElement("Relationships", PackageRelationships);
            writer.WriteStartElement("Relationship", PackageRelationships);
            writer.WriteAttributeString("Id", "rId1");
            writer.WriteAttributeString("Type", DocumentRelationships + "/" + type);
            writer.WriteAttributeString("Target", target);
            writer.WriteEndElement();
            writer.WriteEndElement();
        });

        void Part(string name, Action<XmlWriter> contents)
        {
            using var stream = new EntryStream(null, bytes =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((count += bytes) > MaxExpandedBytes) ExpansionExceeded();
            }, archive.CreateEntry(name, CompressionLevel.Fastest).Open());
            using var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = Utf8, NewLineHandling = NewLineHandling.Entitize });
            contents(writer);
        }
    }

    private static string ColumnName(int index)
    {
        var name = "";
        for (var column = index + 1; column != 0; column = (column - 1) / 26)
            name = (char)('A' + (column - 1) % 26) + name;
        return name;
    }
}
