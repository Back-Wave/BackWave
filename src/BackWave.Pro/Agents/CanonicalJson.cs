using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace BackWave.Pro.Agents;

/// <summary>
/// The canonical JSON of the action hash, after the JSON Canonicalization Scheme of RFC 8785: object members
/// sorted by the UTF-16 code units of their names, no white space, and strings with only the escapes JSON
/// requires. It parts from the RFC on numbers: each number is written as its exact decimal value, in the layout
/// ECMAScript gives a number, and never through a double. So any JSON number has one canonical form, two
/// numbers share it only when they are equal, and a number no double can hold, such as a long above 2^53, keeps
/// every digit. A number written as the shortest form of its double gets the RFC's output.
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

    /// <summary>Writes the canonical UTF-8 bytes of <paramref name="element"/> to <paramref name="buffer"/>.</summary>
    /// <exception cref="ArgumentException">A string or a member name is not valid Unicode, so it has no canonical form.</exception>
    public static void Write(ArrayBufferWriter<byte> buffer, JsonElement element)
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
                buffer.Write(Encoding.ASCII.GetBytes(Number(element.GetRawText())));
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

    /// <summary>Writes <paramref name="text"/> as a canonical JSON string to <paramref name="buffer"/>.</summary>
    public static void WriteString(ArrayBufferWriter<byte> buffer, string text)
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
    /// The number JSON <paramref name="text"/> writes, as its exact decimal value laid out the way ECMAScript's
    /// Number::toString lays out its digits: plain notation for decimal exponents from -6 to 20, and exponent
    /// notation otherwise. Zero, negative or not, is <c>0</c>.
    /// </summary>
    private static string Number(string text)
    {
        var negative = text[0] == '-';
        var (digits, exponent) = Digits(negative ? text[1..] : text);
        if (digits.Length == 0)
        {
            return "0";
        }
        var k = digits.Length;
        var n = exponent + 1;
        string body;
        if (k <= n && n <= 21)
        {
            body = digits + new string('0', (int)n - k);
        }
        else if (n > 0 && n <= 21)
        {
            body = $"{digits[..(int)n]}.{digits[(int)n..]}";
        }
        else if (n > -6 && n <= 0)
        {
            body = $"0.{new string('0', (int)-n)}{digits}";
        }
        else
        {
            var e = n - 1;
            body = FormattableString.Invariant($"{digits[0]}{(k > 1 ? "." + digits[1..] : "")}e{(e.Sign < 0 ? "-" : "+")}{BigInteger.Abs(e)}");
        }
        return negative ? "-" + body : body;
    }

    /// <summary>
    /// The significant digits of an unsigned JSON number's text, without leading or trailing zeros, and the
    /// decimal exponent of the first one. Zero has no digits.
    /// </summary>
    private static (string Digits, BigInteger Exponent) Digits(string text)
    {
        var e = text.IndexOfAny(['E', 'e']);
        var exponent = e < 0 ? BigInteger.Zero : BigInteger.Parse(text[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var mantissa = e < 0 ? text : text[..e];
        var point = mantissa.IndexOf('.');
        var whole = point < 0 ? mantissa.Length : point;
        var all = mantissa.Replace(".", "", StringComparison.Ordinal);
        var leading = all.Length - all.TrimStart('0').Length;
        return (all.Trim('0'), exponent + whole - 1 - leading);
    }
}
