using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BackWave.Pro.Agents;

/// <summary>
/// The JSON Canonicalization Scheme of RFC 8785: object members sorted by the UTF-16 code units of their names,
/// no white space, strings with only the escapes JSON requires, and each number as the shortest form of its
/// IEEE 754 double that reads back to it, written the way ECMAScript writes a number.
/// </summary>
internal static class CanonicalJson
{
    /// <summary>The canonical UTF-8 bytes of <paramref name="element"/>.</summary>
    /// <exception cref="ArgumentException">A string or a member name is not valid Unicode, so it has no canonical form.</exception>
    public static byte[] Serialize(JsonElement element)
    {
        var buffer = new ArrayBufferWriter<byte>();
        Write(buffer, element);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// True when every number of <paramref name="element"/> keeps its decimal value in its canonical form, so two
    /// documents with one canonical form hold the same values. A number with more digits than a double holds,
    /// such as <c>9007199254740993</c>, is not.
    /// </summary>
    public static bool IsLossless(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().All(member => IsLossless(member.Value)),
        JsonValueKind.Array => element.EnumerateArray().All(IsLossless),
        JsonValueKind.Number => !element.TryGetDecimal(out var exact)
            || (decimal.TryParse(Number(element.GetDouble()), NumberStyles.Float, CultureInfo.InvariantCulture, out var canonical) && canonical == exact),
        _ => true,
    };

    private static void Write(ArrayBufferWriter<byte> buffer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                buffer.Write("{"u8);
                var first = true;
                foreach (var member in element.EnumerateObject().OrderBy(m => Text(() => m.Name), StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        buffer.Write(","u8);
                    }
                    first = false;
                    WriteString(buffer, member.Name);
                    buffer.Write(":"u8);
                    Write(buffer, member.Value);
                }
                buffer.Write("}"u8);
                break;
            case JsonValueKind.Array:
                buffer.Write("["u8);
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (index++ > 0)
                    {
                        buffer.Write(","u8);
                    }
                    Write(buffer, item);
                }
                buffer.Write("]"u8);
                break;
            case JsonValueKind.String:
                WriteString(buffer, Text(element.GetString)!);
                break;
            case JsonValueKind.Number:
                buffer.Write(Encoding.ASCII.GetBytes(Number(element.GetDouble())));
                break;
            case JsonValueKind.True:
                buffer.Write("true"u8);
                break;
            case JsonValueKind.False:
                buffer.Write("false"u8);
                break;
            default:
                buffer.Write("null"u8);
                break;
        }
    }

    /// <summary>A string of the document; one that is not valid Unicode has no canonical form.</summary>
    private static string? Text(Func<string?> read)
    {
        try
        {
            return read();
        }
        catch (InvalidOperationException exception)
        {
            throw new ArgumentException("A JSON string is not valid Unicode, so it has no canonical form.", exception);
        }
    }

    private static void WriteString(ArrayBufferWriter<byte> buffer, string text)
    {
        var escaped = new StringBuilder(text.Length + 2).Append('"');
        foreach (var c in text)
        {
            escaped.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\b' => "\\b",
                '\t' => "\\t",
                '\n' => "\\n",
                '\f' => "\\f",
                '\r' => "\\r",
                < ' ' => $"\\u{(int)c:x4}",
                _ => c.ToString(),
            });
        }
        escaped.Append('"');
        buffer.Write(Encoding.UTF8.GetBytes(escaped.ToString()));
    }

    /// <summary>
    /// <paramref name="value"/> as ECMAScript's Number::toString writes it: the shortest digits that read back to
    /// the same double, in plain notation for decimal exponents from -6 to 20, and in exponent notation otherwise.
    /// </summary>
    private static string Number(double value)
    {
        if (value == 0)
        {
            return "0";
        }
        var (digits, exponent) = Digits(Math.Abs(value).ToString("R", CultureInfo.InvariantCulture));
        var sign = value < 0 ? "-" : "";
        var k = digits.Length;
        var n = exponent + 1;
        var text = n switch
        {
            _ when k <= n && n <= 21 => digits + new string('0', n - k),
            > 0 and <= 21 => $"{digits[..n]}.{digits[n..]}",
            > -6 and <= 0 => $"0.{new string('0', -n)}{digits}",
            _ => $"{digits[0]}{(k > 1 ? "." + digits[1..] : "")}e{(n - 1 >= 0 ? "+" : "-")}{Math.Abs(n - 1)}",
        };
        return sign + text;
    }

    /// <summary>The significant digits of a positive number's text, without leading or trailing zeros, and the decimal exponent of the first one.</summary>
    private static (string Digits, int Exponent) Digits(string text)
    {
        var e = text.IndexOfAny(['E', 'e']);
        var exponent = e < 0 ? 0 : int.Parse(text[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var mantissa = e < 0 ? text : text[..e];
        var point = mantissa.IndexOf('.');
        var whole = point < 0 ? mantissa.Length : point;
        var all = mantissa.Replace(".", "", StringComparison.Ordinal);
        var leading = all.Length - all.TrimStart('0').Length;
        return (all.Trim('0'), exponent + whole - 1 - leading);
    }
}
