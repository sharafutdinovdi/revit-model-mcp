using System.Globalization;
using System.Xml;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Spreadsheets;

public static partial class Spreadsheet
{
    private sealed class WorkbookDates(bool epoch1904)
    {
        private enum DateStyle { None, Date, Time, DateTime }

        private readonly Dictionary<int, DateStyle> _numberFormats = [];
        private readonly List<int> _cellFormats = [];
        private bool _inCellFormats;

        internal void ReadStyle(XmlReader reader)
        {
            if (reader.Depth == 1 && reader.NodeType is XmlNodeType.Element or XmlNodeType.EndElement)
                _inCellFormats = Is(reader, "cellXfs") && !reader.IsEmptyElement;
            if (reader.Depth != 2) return;
            if (Is(reader, "numFmt"))
            {
                var id = Number(reader.GetAttribute("numFmtId"));
                var code = reader.GetAttribute("formatCode") ?? "";
                if (code.Length > MaxCellLength || _numberFormats.Count == 65_536 || _numberFormats.ContainsKey(id))
                    throw new InvalidDataException(Loc.Source("The workbook contains invalid number formats."));
                _numberFormats.Add(id, ParseStyle(code));
            }
            else if (_inCellFormats && Is(reader, "xf"))
            {
                if (_cellFormats.Count == 65_536) throw new InvalidDataException(Loc.Source("The workbook contains too many cell formats."));
                _cellFormats.Add(Number(reader.GetAttribute("numFmtId") ?? "0"));
            }
        }

        internal object Format(string? styleIndex, object value)
        {
            if (styleIndex is null) return value;
            var index = Number(styleIndex);
            if ((uint)index >= _cellFormats.Count)
                throw new InvalidDataException(Loc.Source("The workbook contains an unknown cell format."));
            var format = _cellFormats[index];
            if (!_numberFormats.TryGetValue(format, out var style))
                style = format switch
                {
                    14 or 15 or 16 or 17 or >= 27 and <= 36 or >= 50 and <= 58 => DateStyle.Date,
                    18 or 19 or 20 or 21 or 45 or 47 => DateStyle.Time,
                    22 => DateStyle.DateTime,
                    _ => DateStyle.None
                };
            if (style == DateStyle.None) return value;
            var serial = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (serial is < 0 or > 2_958_465)
                throw new InvalidDataException(Loc.Source("A date in the workbook is outside the supported range."));
            var pattern = style switch
            {
                DateStyle.Time => "HH:mm:ss.FFFFFFF",
                DateStyle.Date => "yyyy-MM-dd",
                _ => "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"
            };
            var origin = epoch1904 ? new DateTime(1904, 1, 1) : new DateTime(1899, 12, 31);
            var leapDay = !epoch1904 && serial is >= 60 and < 61;
            if (!epoch1904 && serial >= 60) serial--;
            try
            {
                var result = origin.AddDays(serial).ToString(pattern, CultureInfo.InvariantCulture);
                return leapDay && style != DateStyle.Time ? "1900-02-29" + result.Substring(10) : result;
            }
            catch (ArgumentOutOfRangeException exception)
            {
                throw new InvalidDataException(Loc.Source("A date in the workbook is outside the supported range."), exception);
            }
        }

        private static int Number(string? value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number : throw new InvalidDataException(Loc.Source("The workbook contains an invalid cell format."));

        private static DateStyle ParseStyle(string code)
        {
            var date = false;
            var time = false;
            var month = false;
            for (var index = 0; index < code.Length; index++)
            {
                var current = char.ToLowerInvariant(code[index]);
                if (current is '\\' or '_' or '*') { index++; continue; }
                if (current is '"' or '[')
                {
                    var close = code.IndexOf(current == '[' ? ']' : '"', index + 1);
                    if (close < 0) break;
                    index = close;
                    continue;
                }
                if (current == ';') break;
                date |= current is 'y' or 'd';
                time |= current is 'h' or 's';
                month |= current == 'm';
            }
            if (date) return time ? DateStyle.DateTime : DateStyle.Date;
            if (time) return DateStyle.Time;
            return month ? DateStyle.Date : DateStyle.None;
        }
    }
}
