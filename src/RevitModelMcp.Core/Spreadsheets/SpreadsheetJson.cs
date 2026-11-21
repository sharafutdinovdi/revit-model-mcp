using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using RevitModelMcp.Core.Control;

namespace RevitModelMcp.Core.Spreadsheets;

internal static class SpreadsheetJson
{
    internal const int ArgumentBytes = 65_536;
    private const int MaxJsonBytes = 210 * 1024 * 1024;
    private static readonly DataContractJsonSerializer Serializer = new(typeof(WireTable), new DataContractJsonSerializerSettings
    {
        MaxItemsInObjectGraph = Spreadsheet.MaxCells + Spreadsheet.MaxRows + Spreadsheet.MaxColumns + 10
    });

    internal static string Write(SpreadsheetTable table) => CodeResultLimiter.ToJson(new Dictionary<string, object?>
    {
        ["columns"] = table.Columns,
        ["rows"] = table.Rows
    });

    internal static SpreadsheetTable Read(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return Read(stream);
    }

    internal static SpreadsheetTable Read(Stream stream)
    {
        if (stream.Length > MaxJsonBytes) throw new InvalidDataException("The run table exceeds its JSON size limit.");
        try
        {
            using var reader = JsonReaderWriterFactory.CreateJsonReader(stream, new XmlDictionaryReaderQuotas
            {
                MaxDepth = 8,
                MaxArrayLength = Spreadsheet.MaxRows,
                MaxStringContentLength = Spreadsheet.MaxCellLength
            });
            var table = (WireTable?)Serializer.ReadObject(reader);
            if (table?.Columns is null || table.Rows is null) throw new InvalidDataException("The run table must have columns and rows.");
            return new SpreadsheetTable(table.Columns, table.Rows);
        }
        catch (Exception exception) when (exception is SerializationException or XmlException)
        {
            throw new InvalidDataException("The run table has invalid JSON.", exception);
        }
    }

    [DataContract]
    private sealed class WireTable
    {
        [DataMember(Name = "columns")] public string[]? Columns { get; set; }
        [DataMember(Name = "rows")] public object?[][]? Rows { get; set; }
    }
}
