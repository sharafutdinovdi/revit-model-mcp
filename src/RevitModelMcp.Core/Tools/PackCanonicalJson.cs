using System.Globalization;
#if NETFRAMEWORK
using System.Numerics;
#endif
using System.Text;
using RevitModelMcp.Core.Control;
using RevitModelMcp.Core.Localization;

namespace RevitModelMcp.Core.Tools;

internal static class PackCanonicalJson
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal readonly record struct JsonNumber(string Text);
    internal readonly record struct EncodedObject(string Text);

    internal static string Decode(byte[] bytes, int limit)
    {
        if (bytes is null) throw new ArgumentNullException(nameof(bytes));
        if (bytes.Length > limit) throw new ArgumentException(Loc.Source("Tool file exceeds {0} MB.", limit / (1024 * 1024)));
        var start = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
        try { return Utf8.GetString(bytes, start, bytes.Length - start); }
        catch (DecoderFallbackException exception) { throw new ArgumentException(Loc.Source("Tool file must contain valid UTF-8."), exception); }
    }

    internal static string ValidateDisplayText(string? text)
    {
        if (text is null) throw new ArgumentException(Loc.Source("Tool exchange text is required."));
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character is '\u2028' or '\u2029' || char.IsControl(character) && character is not ('\r' or '\n' or '\t') ||
                CharUnicodeInfo.GetUnicodeCategory(text, index) == UnicodeCategory.Format)
                throw new ArgumentException(Loc.Source("Tool exchange text contains characters that cannot be shown safely."));
            if (char.IsSurrogate(character))
            {
                if (!char.IsSurrogatePair(text, index)) throw new ArgumentException(Loc.Source("Tool exchange text contains invalid Unicode."));
                index++;
            }
        }
        return text;
    }

    internal static string NormalizeText(string? text) => ValidateDisplayText(text).Replace("\r\n", "\n").Replace('\r', '\n');

    internal static object? Parse(string text, int maxDepth = 12, int packMemberLimit = 0) => new Reader(text, maxDepth, packMemberLimit).Read();

    internal static string Write(object? value, bool indented = false, int indentationDepth = 0)
    {
        var builder = new StringBuilder();
        WriteValue(builder, value, indented, indentationDepth);
        if (indented && indentationDepth == 0) builder.Append('\n');
        return builder.ToString();
    }

    private static void WriteValue(StringBuilder builder, object? value, bool indented, int depth)
    {
        switch (value)
        {
            case Dictionary<string, object?> dictionary:
                builder.Append('{');
                var firstProperty = true;
                foreach (var key in dictionary.Keys.OrderBy(key => key, StringComparer.Ordinal))
                {
                    Separator(firstProperty);
                    firstProperty = false;
                    CodeResultLimiter.WriteJson(builder, key);
                    builder.Append(indented ? ": " : ":");
                    WriteValue(builder, dictionary[key], indented, depth + 1);
                }
                End('}', firstProperty);
                break;
            case System.Collections.IEnumerable items when value is not string:
                builder.Append('[');
                var firstItem = true;
                foreach (var item in items)
                {
                    Separator(firstItem);
                    firstItem = false;
                    WriteValue(builder, item, indented, depth + 1);
                }
                End(']', firstItem);
                break;
            case EncodedObject encoded:
                builder.Append(encoded.Text);
                break;
            case JsonNumber number:
                builder.Append(CanonicalNumber(number.Text));
                break;
            case double number:
                builder.Append(CanonicalDouble(number));
                break;
            case decimal number:
                builder.Append(CanonicalNumber(number.ToString(CultureInfo.InvariantCulture)));
                break;
            default:
                CodeResultLimiter.WriteJson(builder, value);
                break;
        }

        void Separator(bool first)
        {
            if (!first) builder.Append(',');
            if (indented) builder.Append('\n').Append(' ', 2 * (depth + 1));
        }

        void End(char delimiter, bool empty)
        {
            if (indented && !empty) builder.Append('\n').Append(' ', 2 * depth);
            builder.Append(delimiter);
        }
    }

    internal static object Scalar(object? value) => value switch
    {
        string text => NormalizeText(text),
        bool or int or long => value,
        JsonNumber number when ExactInteger(number.Text, out var integer) => integer,
        JsonNumber number => ReadDouble(number.Text),
        double number when !double.IsNaN(number) && !double.IsInfinity(number) => number,
        decimal number => Scalar(new JsonNumber(number.ToString("G29", CultureInfo.InvariantCulture))),
        _ => throw new ArgumentException(Loc.Source("Form values must be finite JSON scalars."))
    };

    internal static long IntegerScalar(object? value) => value switch
    {
        int integer => integer,
        long integer => integer,
        JsonNumber number when ExactInteger(number.Text, out var integer) => integer,
        decimal number when number >= long.MinValue && number <= long.MaxValue && decimal.Truncate(number) == number => (long)number,
        double number when number >= long.MinValue && number < 9223372036854775808d && Math.Truncate(number) == number => (long)number,
        _ => throw new ArgumentException(Loc.Source("Integer form and schema values must fit Int64 exactly."))
    };

    internal static double NumberScalar(object? value) => value switch
    {
        int integer => integer,
        long integer => integer,
        JsonNumber number => ReadDouble(number.Text),
        decimal number => (double)number,
        double number when !double.IsNaN(number) && !double.IsInfinity(number) => number,
        _ => throw new ArgumentException(Loc.Source("Numeric form values must be finite JSON numbers."))
    };

    private static string CanonicalNumber(string token) => ExactInteger(token, out var integer)
        ? integer.ToString(CultureInfo.InvariantCulture) : CanonicalDouble(ReadDouble(token));

    internal static object Int64Bound(JsonNumber number)
    {
        if (ExactInteger(number.Text, out var integer)) return integer;
        if (!decimal.TryParse(number.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var decimalValue) ||
            decimalValue < long.MinValue || decimalValue > long.MaxValue || decimal.Truncate(decimalValue) == decimalValue)
            throw new ArgumentException(Loc.Source("Integer schema bounds must fit Int64."));
        return number;
    }

    private static bool ExactInteger(string token, out long integer)
    {
        if (long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out integer)) return true;
        var marker = token.IndexOfAny(['e', 'E']);
        var mantissa = marker < 0 ? token : token[..marker];
        var negative = mantissa[0] == '-';
        var point = mantissa.IndexOf('.');
        var digits = (negative ? mantissa[1..] : mantissa).Replace(".", "").TrimStart('0');
        if (digits.Length == 0) return true;
        var exponent = 0;
        if (marker >= 0 && !int.TryParse(token[(marker + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
            return false;
        var significant = digits.TrimEnd('0');
        var scale = (long)exponent - (point < 0 ? 0 : mantissa.Length - point - 1) + digits.Length - significant.Length;
        if (scale < 0 || scale + significant.Length > 19) return false;
        return long.TryParse((negative ? "-" : "") + significant + new string('0', (int)scale),
            NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out integer);
    }

    private static int Utf8Length(string text, int start, int end)
    {
        var count = 0;
        for (var index = start; index < end; index++)
        {
            var character = text[index];
            if (character < 0x80) count++;
            else if (character < 0x800) count += 2;
            else if (char.IsHighSurrogate(character)) { count += 4; index++; }
            else count += 3;
        }
        return count;
    }

    private static double ReadDouble(string token)
    {
#if NETFRAMEWORK
        return ReadFrameworkDouble(token);
#else
        if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
            double.IsNaN(number) || double.IsInfinity(number))
            throw new ArgumentException(Loc.Source("Tool exchange numbers must be finite."));
        return number;
#endif
    }

    private static string CanonicalDouble(double value)
    {
        if (value == 0) return "0";
        var number = Math.Abs(value);
#if NETFRAMEWORK
        var (digits, exponent) = Shortest(number);
#else
        var formatted = number.ToString("R", CultureInfo.InvariantCulture);
        var exponentIndex = formatted.IndexOf('E');
        var significand = exponentIndex < 0 ? formatted : formatted[..exponentIndex];
        var point = significand.IndexOf('.');
        var digits = significand.Replace(".", "");
        var exponent = (exponentIndex < 0 ? 0 : int.Parse(formatted[(exponentIndex + 1)..], CultureInfo.InvariantCulture)) -
            (point < 0 ? 0 : significand.Length - point - 1);
#endif
        digits = digits.TrimStart('0');
        var significant = digits.TrimEnd('0');
        exponent += digits.Length - significant.Length;
        var decimalPoint = significant.Length + exponent;
        var result = decimalPoint switch
        {
            > 0 and <= 21 => decimalPoint < significant.Length ? significant.Insert(decimalPoint, ".") : significant + new string('0', decimalPoint - significant.Length),
            > -6 and <= 0 => "0." + new string('0', -decimalPoint) + significant,
            _ => significant.Insert(1, significant.Length > 1 ? "." : "") + "e" + (decimalPoint > 0 ? "+" : "") +
                (decimalPoint - 1).ToString(CultureInfo.InvariantCulture)
        };
        return value < 0 ? "-" + result : result;
    }

#if NETFRAMEWORK
    // The framework parser does not always round decimal inputs to the closest binary64 value.
    private static double ReadFrameworkDouble(string token)
    {
        var negative = token[0] == '-';
        var marker = token.IndexOfAny(['e', 'E']);
        var mantissa = marker < 0 ? token : token[..marker];
        var point = mantissa.IndexOf('.');
        var digits = (negative ? mantissa[1..] : mantissa).Replace(".", "").TrimStart('0');
        if (digits.Length == 0) return 0;
        var exponent = 0;
        if (marker >= 0 && !int.TryParse(token[(marker + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
            exponent = token[marker + 1] == '-' ? int.MinValue : int.MaxValue;
        var scale = (long)exponent - (point < 0 ? 0 : mantissa.Length - point - 1);
        if (scale + digits.Length > 309) throw new ArgumentException(Loc.Source("Tool exchange numbers must be finite."));
        if (scale + digits.Length < -323) return 0;
        // Binary64 midpoints terminate within 768 significant decimal digits.
        if (digits.Length > 800)
        {
            scale += digits.Length - 800;
            var endsInZeroes = true;
            for (var index = 800; index < digits.Length && endsInZeroes; index++) endsInZeroes = digits[index] == '0';
            digits = digits[..800];
            if (!endsInZeroes) { digits += "1"; scale--; }
        }
        var numerator = BigInteger.Parse(digits, CultureInfo.InvariantCulture);
        var power = BigInteger.Pow(10, Math.Abs((int)scale));
        var denominator = BigInteger.One;
        if (scale < 0) denominator = power;
        else numerator *= power;

        var binaryExponent = BitLength(numerator) - BitLength(denominator);
        var belowPower = binaryExponent >= 0 ? numerator < (denominator << binaryExponent) : (numerator << -binaryExponent) < denominator;
        if (belowPower) binaryExponent--;
        var spacing = Math.Max(-1074, binaryExponent - 52);
        if (spacing < 0) numerator <<= -spacing;
        else denominator <<= spacing;
        var significand = BigInteger.DivRem(numerator, denominator, out var remainder);
        if (remainder * 2 > denominator || remainder * 2 == denominator && !significand.IsEven) significand++;
        if (significand == 1L << 53) { significand >>= 1; spacing++; }
        if (spacing > 971) throw new ArgumentException(Loc.Source("Tool exchange numbers must be finite."));
        var bits = (long)significand;
        if (bits >= 1L << 52) bits += (long)(spacing + 1074) << 52;
        return BitConverter.Int64BitsToDouble(negative ? bits | long.MinValue : bits);

        static int BitLength(BigInteger value)
        {
            var bytes = value.ToByteArray();
            var leading = bytes.Length - 1;
            if (bytes[leading] == 0) leading--;
            var length = leading * 8;
            for (var digit = bytes[leading]; digit > 0; digit >>= 1) length++;
            return length;
        }
    }

    // The framework's round-trip formatter is not a shortest-round-trip formatter.
    private static (string Digits, int Exponent) Shortest(double value)
    {
        var bits = BitConverter.DoubleToInt64Bits(value);
        var binaryExponent = (int)(bits >> 52);
        var mantissa = (bits & ((1L << 52) - 1)) | (binaryExponent == 0 ? 0 : 1L << 52);
        binaryExponent = Math.Max(1, binaryExponent) - 1077;
        var denominator = BigInteger.One << Math.Max(0, -binaryExponent);
        var center = new BigInteger(mantissa * 4);
        var lower = center - (mantissa == 1L << 52 && binaryExponent != -1076 ? 1 : 2);
        var upper = center + 2;
        if (binaryExponent > 0)
        {
            center <<= binaryExponent;
            lower <<= binaryExponent;
            upper <<= binaryExponent;
        }
        var tieAccepted = (mantissa & 1) == 0;
        for (var exponent = (int)Math.Floor(Math.Log10(value)); ; exponent--)
        {
            var power = BigInteger.Pow(10, Math.Abs(exponent));
            var scale = exponent >= 0 ? denominator * power : denominator;
            var multiplier = exponent < 0 ? power : BigInteger.One;
            var nearest = BigInteger.DivRem(center * multiplier, scale, out var remainder);
            var roundUp = remainder * 2 > scale || remainder * 2 == scale && !nearest.IsEven;
            if (roundUp) nearest++;
            if (Inside(nearest)) return (nearest.ToString(CultureInfo.InvariantCulture), exponent);
            var alternate = roundUp ? nearest - 1 : nearest + 1;
            if (Inside(alternate)) return (alternate.ToString(CultureInfo.InvariantCulture), exponent);

            bool Inside(BigInteger candidate)
            {
                var scaled = candidate * scale;
                var low = (lower * multiplier).CompareTo(scaled);
                var high = (upper * multiplier).CompareTo(scaled);
                return (low < 0 || low == 0 && tieAccepted) && (high > 0 || high == 0 && tieAccepted);
            }
        }
    }
#endif

    private sealed class Reader(string text, int maxDepth, int packMemberLimit)
    {
        private int _position;
        private char Current => _position < text.Length ? text[_position] : '\0';

        internal object? Read()
        {
            var result = Value(0);
            SkipWhitespace();
            if (_position != text.Length) throw Invalid();
            return result;
        }

        private object? Value(int depth, bool packTools = false)
        {
            if (depth >= maxDepth) throw new ArgumentException(Loc.Source("Tool exchange JSON is nested too deeply."));
            SkipWhitespace();
            return Current switch
            {
                '{' => Object(depth),
                '[' => Array(depth, packTools),
                '"' => String(),
                't' => Literal("true", true),
                'f' => Literal("false", false),
                'n' => Literal("null", null),
                '-' or >= '0' and <= '9' => Number(),
                _ => throw Invalid()
            };
        }

        private Dictionary<string, object?> Object(int depth)
        {
            _position++;
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            SkipWhitespace();
            if (Take('}')) return result;
            do
            {
                SkipWhitespace();
                if (Current != '"') throw Invalid();
                var key = String();
                if (result.ContainsKey(key)) throw new ArgumentException(Loc.Source("Tool exchange JSON contains duplicate properties."));
                SkipWhitespace();
                if (!Take(':')) throw Invalid();
                result.Add(key, Value(depth + 1, packMemberLimit > 0 && depth == 0 && key == "tools"));
                SkipWhitespace();
            } while (Take(','));
            if (!Take('}')) throw Invalid();
            return result;
        }

        private List<object?> Array(int depth, bool packTools)
        {
            _position++;
            var result = new List<object?>();
            SkipWhitespace();
            if (Take(']')) return result;
            do
            {
                SkipWhitespace();
                var start = _position;
                if (packTools && result.Count == ToolShare.MaxPackTools) throw new ArgumentException(Loc.Source("A tool pack must contain 1 to 100 tools."));
                result.Add(Value(depth + 1));
                if (packTools && Utf8Length(text, start, _position) > packMemberLimit)
                    throw new ArgumentException(Loc.Source("Tool file exceeds 4 MB."));
                SkipWhitespace();
            } while (Take(','));
            if (!Take(']')) throw Invalid();
            return result;
        }

        private string String()
        {
            var start = ++_position;
            StringBuilder? builder = null;
            while (_position < text.Length)
            {
                var character = text[_position++];
                if (character == '"')
                {
                    var length = _position - start - 1;
                    return builder is null ? text.Substring(start, length) : builder.Append(text, start, length).ToString();
                }
                if (character < ' ') throw Invalid();
                if (character != '\\') continue;
                builder ??= new StringBuilder();
                builder.Append(text, start, _position - start - 1);
                var escaped = Current;
                _position++;
                builder.Append(escaped switch
                {
                    '"' or '\\' or '/' => escaped,
                    'b' => '\b',
                    'f' => '\f',
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    'u' => HexCharacter(),
                    _ => throw Invalid()
                });
                start = _position;
            }
            throw Invalid();
        }

        private char HexCharacter()
        {
            var code = 0;
            for (var digit = 0; digit < 4; digit++)
            {
                var character = Current;
                code = code * 16 + (character switch
                {
                    >= '0' and <= '9' => character - '0',
                    >= 'a' and <= 'f' => character - 'a' + 10,
                    >= 'A' and <= 'F' => character - 'A' + 10,
                    _ => throw Invalid()
                });
                _position++;
            }
            return (char)code;
        }

        private JsonNumber Number()
        {
            var start = _position;
            Take('-');
            if (!Take('0')) Digits();
            if (Take('.')) Digits();
            if (Take('e') || Take('E'))
            {
                if (!Take('+')) Take('-');
                Digits();
            }
            return new JsonNumber(text.Substring(start, _position - start));
        }

        private void Digits()
        {
            if (Current is < '0' or > '9') throw Invalid();
            do { _position++; } while (Current is >= '0' and <= '9');
        }

        private object? Literal(string spelling, object? value)
        {
            foreach (var character in spelling)
                if (!Take(character)) throw Invalid();
            return value;
        }

        private void SkipWhitespace()
        {
            while (Current is ' ' or '\t' or '\r' or '\n') _position++;
        }

        private bool Take(char character)
        {
            if (Current != character) return false;
            _position++;
            return true;
        }

        private static ArgumentException Invalid() => new(Loc.Source("Tool file must contain one complete JSON value."));
    }
}
