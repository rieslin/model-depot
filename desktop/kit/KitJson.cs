#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AppBase.Kit
{
    // A JSON object that keeps its keys in the order they were added (a plain Dictionary does not promise that).
    public sealed class KitJsonObject : IEnumerable<KeyValuePair<string, object>>
    {
        readonly List<string> order = new List<string>();
        readonly Dictionary<string, object> map = new Dictionary<string, object>(StringComparer.Ordinal);

        public int Count => order.Count;
        public IEnumerable<string> Keys => order;

        public object this[string key]
        {
            get => map[key];
            set
            {
                if (!map.ContainsKey(key)) order.Add(key);
                map[key] = value;
            }
        }

        public bool ContainsKey(string key) => map.ContainsKey(key);
        public bool TryGetValue(string key, out object value) => map.TryGetValue(key, out value);

        public bool Remove(string key)
        {
            if (!map.Remove(key)) return false;
            order.Remove(key);
            return true;
        }

        public IEnumerator<KeyValuePair<string, object>> GetEnumerator()
        {
            foreach (var key in order) yield return new KeyValuePair<string, object>(key, map[key]);
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed class KitJsonException : FormatException
    {
        public KitJsonException(string message) : base(message) { }
    }

    // JSON reading and writing with one behaviour on .NET Framework 4.8 and on current .NET, independent of the
    // culture settings. Values: null, bool, string, long (whole-number literals within 64 bits), double (everything
    // else), KitJsonObject, List<object>. The rules and their cases are in kit/contract/cases/json/cases.json.
    public static class KitJson
    {
        static readonly double NegativeZero = BitConverter.Int64BitsToDouble(unchecked((long)0x8000000000000000UL));

        public static object Parse(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            var reader = new Reader(text);
            reader.SkipSpace();
            var value = reader.Value(0);
            reader.SkipSpace();
            if (!reader.AtEnd) throw reader.Fail("content after the value");
            return value;
        }

        public static KitJsonObject ParseObject(string text)
        {
            var value = Parse(text) as KitJsonObject;
            if (value == null) throw new KitJsonException("not a JSON object");
            return value;
        }

        // Reads a UTF-8 file, removing one leading byte order mark (the parser itself refuses it). Bytes that are not
        // UTF-8 throw a DecoderFallbackException (an ArgumentException) instead of being replaced.
        public static string ReadFileText(string path) => DecodeFile(System.IO.File.ReadAllBytes(path));

        public static string DecodeFile(byte[] bytes)
        {
            int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            return new UTF8Encoding(false, true).GetString(bytes, start, bytes.Length - start);
        }

        // Values: see above; also IDictionary<string, object>, any IEnumerable and int. Anything else is refused.
        public static string Write(object value)
        {
            var sb = new StringBuilder();
            WriteValue(sb, value, 0);
            return sb.ToString();
        }

        // A deep copy of a parsed value: objects and arrays are copied, everything else is immutable.
        public static object Clone(object value)
        {
            if (value is KitJsonObject o)
            {
                var copy = new KitJsonObject();
                foreach (var pair in o) copy[pair.Key] = Clone(pair.Value);
                return copy;
            }
            if (value is List<object> list)
            {
                var copy = new List<object>(list.Count);
                foreach (var item in list) copy.Add(Clone(item));
                return copy;
            }
            return value;
        }

        // ---- reading ------------------------------------------------------------------------------------------------
        sealed class Reader
        {
            readonly string s;
            int i;

            public Reader(string text) { s = text; }

            public bool AtEnd => i >= s.Length;

            public KitJsonException Fail(string what) => new KitJsonException("JSON: " + what + " at " + i);

            public void SkipSpace()
            {
                while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\n' || s[i] == '\r')) i++;
            }

            public object Value(int depth)
            {
                if (AtEnd) throw Fail("value expected");
                char c = s[i];
                switch (c)
                {
                    case '{': return Object(depth + 1);
                    case '[': return Array(depth + 1);
                    case '"': return String();
                    case 't': Word("true"); return true;
                    case 'f': Word("false"); return false;
                    case 'n': Word("null"); return null;
                }
                if (c == '-' || (c >= '0' && c <= '9')) return Number();
                throw Fail("unexpected character");
            }

            void Word(string word)
            {
                if (string.CompareOrdinal(s, i, word, 0, word.Length) != 0) throw Fail("unknown literal");
                i += word.Length;
            }

            void Deeper(int depth)
            {
                if (depth > KitData.JsonMaxDepth) throw Fail("nested deeper than " + KitData.JsonMaxDepth);
            }

            object Object(int depth)
            {
                Deeper(depth);
                i++;
                var result = new KitJsonObject();
                SkipSpace();
                if (!AtEnd && s[i] == '}') { i++; return result; }
                while (true)
                {
                    SkipSpace();
                    if (AtEnd || s[i] != '"') throw Fail("key expected");
                    var key = String();
                    SkipSpace();
                    if (AtEnd || s[i] != ':') throw Fail("colon expected");
                    i++;
                    SkipSpace();
                    result[key] = Value(depth);
                    SkipSpace();
                    if (AtEnd) throw Fail("unclosed object");
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == '}') { i++; return result; }
                    throw Fail("comma or closing brace expected");
                }
            }

            object Array(int depth)
            {
                Deeper(depth);
                i++;
                var result = new List<object>();
                SkipSpace();
                if (!AtEnd && s[i] == ']') { i++; return result; }
                while (true)
                {
                    SkipSpace();
                    result.Add(Value(depth));
                    SkipSpace();
                    if (AtEnd) throw Fail("unclosed array");
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == ']') { i++; return result; }
                    throw Fail("comma or closing bracket expected");
                }
            }

            string String()
            {
                i++;
                var sb = new StringBuilder();
                while (true)
                {
                    if (AtEnd) throw Fail("unclosed string");
                    char c = s[i++];
                    if (c == '"') return sb.ToString();
                    if (c < 0x20) throw Fail("control character in a string");
                    if (c != '\\') { sb.Append(c); continue; }
                    if (AtEnd) throw Fail("unfinished escape");
                    char e = s[i++];
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u': sb.Append(Hex4()); break;
                        default: throw Fail("unknown escape");
                    }
                }
            }

            char Hex4()
            {
                if (i + 4 > s.Length) throw Fail("short unicode escape");
                int v = 0;
                for (int k = 0; k < 4; k++)
                {
                    char h = s[i++];
                    int d = h >= '0' && h <= '9' ? h - '0' : h >= 'a' && h <= 'f' ? h - 'a' + 10 : h >= 'A' && h <= 'F' ? h - 'A' + 10 : -1;
                    if (d < 0) throw Fail("bad unicode escape");
                    v = v * 16 + d;
                }
                return (char)v;
            }

            object Number()
            {
                int start = i;
                bool whole = true;
                if (s[i] == '-') i++;
                if (AtEnd) throw Fail("digit expected");
                if (s[i] == '0') i++;
                else if (s[i] >= '1' && s[i] <= '9') Digits();
                else throw Fail("digit expected");
                if (!AtEnd && s[i] == '.')
                {
                    whole = false;
                    i++;
                    if (AtEnd || s[i] < '0' || s[i] > '9') throw Fail("digit expected after the point");
                    Digits();
                }
                if (!AtEnd && (s[i] == 'e' || s[i] == 'E'))
                {
                    whole = false;
                    i++;
                    if (!AtEnd && (s[i] == '+' || s[i] == '-')) i++;
                    if (AtEnd || s[i] < '0' || s[i] > '9') throw Fail("digit expected in the exponent");
                    Digits();
                }
                var literal = s.Substring(start, i - start);
                if (whole && long.TryParse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) return n;
                double d;
                try { d = double.Parse(literal, NumberStyles.Float, CultureInfo.InvariantCulture); }
                catch (OverflowException) { throw Fail("number too large for a double"); }
                if (double.IsInfinity(d) || double.IsNaN(d)) throw Fail("number too large for a double");
                if (d == 0 && literal[0] == '-') d = NegativeZero;   // .NET Framework's parser drops the sign of -0.0
                return d;
            }

            void Digits()
            {
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
            }
        }

        // ---- writing ------------------------------------------------------------------------------------------------
        static void WriteValue(StringBuilder sb, object value, int depth)
        {
            if (depth > KitData.JsonMaxDepth) throw new KitJsonException("JSON: nested deeper than " + KitData.JsonMaxDepth);
            switch (value)
            {
                case null: sb.Append("null"); return;
                case bool b: sb.Append(b ? "true" : "false"); return;
                case string str: WriteString(sb, str); return;
                case long l: sb.Append(l.ToString(CultureInfo.InvariantCulture)); return;
                case int n: sb.Append(n.ToString(CultureInfo.InvariantCulture)); return;
                case double d: WriteDouble(sb, d); return;
                case KitJsonObject o:
                    sb.Append('{');
                    bool first = true;
                    foreach (var pair in o)
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        WriteString(sb, pair.Key);
                        sb.Append(':');
                        WriteValue(sb, pair.Value, depth + 1);
                    }
                    sb.Append('}');
                    return;
                case IDictionary<string, object> dict:
                    var copy = new KitJsonObject();
                    foreach (var pair in dict) copy[pair.Key] = pair.Value;
                    WriteValue(sb, copy, depth);
                    return;
                case IEnumerable list:
                    sb.Append('[');
                    bool firstItem = true;
                    foreach (var item in list)
                    {
                        if (!firstItem) sb.Append(',');
                        firstItem = false;
                        WriteValue(sb, item, depth + 1);
                    }
                    sb.Append(']');
                    return;
            }
            throw new KitJsonException("JSON: cannot write a " + value.GetType().FullName);
        }

        static void WriteDouble(StringBuilder sb, double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) throw new KitJsonException("JSON: NaN and infinities cannot be written");
            if (d == 0)
            {
                sb.Append(BitConverter.DoubleToInt64Bits(d) < 0 ? "-0.0" : "0.0");
                return;
            }
            // "R" does not always round-trip on .NET Framework; "G17" always does
            var text = d.ToString("R", CultureInfo.InvariantCulture);
            if (double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture) != d) text = d.ToString("G17", CultureInfo.InvariantCulture);
            if (text.IndexOf('.') < 0 && text.IndexOf('E') < 0 && text.IndexOf('e') < 0) text += ".0";   // stays a double when read back
            sb.Append(text);
        }

        static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case (char)0x2028: sb.Append("\\u2028"); break;
                    case (char)0x2029: sb.Append("\\u2029"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
