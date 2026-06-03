using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Claudio.Json
{
    /// <summary>
    /// Minimal, dependency-free JSON model + parser + serializer. Built because the
    /// project has neither Newtonsoft nor a JsonUtility capable of dynamic objects /
    /// arrays (needed for Gemini tool args and responses).
    /// </summary>
    public abstract class JNode
    {
        public virtual JNode this[string key] { get => JNull.Instance; set { } }
        public virtual JNode this[int index] { get => JNull.Instance; }
        public virtual int Count => 0;

        public virtual string AsString(string fallback = null) => fallback;
        public virtual double AsDouble(double fallback = 0) => fallback;
        public virtual int AsInt(int fallback = 0) => fallback;
        public virtual long AsLong(long fallback = 0) => fallback;
        public virtual bool AsBool(bool fallback = false) => fallback;
        public virtual bool IsNull => false;

        public string ToJson(bool pretty = false)
        {
            var sb = new StringBuilder();
            Write(sb, pretty, 0);
            return sb.ToString();
        }

        internal abstract void Write(StringBuilder sb, bool pretty, int indent);

        public static JNode Parse(string text)
        {
            int i = 0;
            var node = JsonParser.ParseValue(text, ref i);
            JsonParser.SkipWs(text, ref i);
            return node;
        }

        public static bool TryParse(string text, out JNode node)
        {
            try { node = Parse(text); return node != null; }
            catch { node = JNull.Instance; return false; }
        }
    }

    public sealed class JNull : JNode
    {
        public static readonly JNull Instance = new JNull();
        public override bool IsNull => true;
        internal override void Write(StringBuilder sb, bool pretty, int indent) => sb.Append("null");
    }

    public sealed class JBool : JNode
    {
        public readonly bool Value;
        public JBool(bool v) { Value = v; }
        public override bool AsBool(bool fallback = false) => Value;
        public override string AsString(string fallback = null) => Value ? "true" : "false";
        internal override void Write(StringBuilder sb, bool pretty, int indent) => sb.Append(Value ? "true" : "false");
    }

    public sealed class JNumber : JNode
    {
        public readonly double Value;
        public JNumber(double v) { Value = v; }
        public override double AsDouble(double fallback = 0) => Value;
        public override int AsInt(int fallback = 0) => (int)Value;
        public override long AsLong(long fallback = 0) => (long)Value;
        public override string AsString(string fallback = null) => Value.ToString(CultureInfo.InvariantCulture);
        internal override void Write(StringBuilder sb, bool pretty, int indent)
        {
            if (Value == Math.Floor(Value) && !double.IsInfinity(Value) && Math.Abs(Value) < 1e15)
                sb.Append(((long)Value).ToString(CultureInfo.InvariantCulture));
            else
                sb.Append(Value.ToString("R", CultureInfo.InvariantCulture));
        }
    }

    public sealed class JString : JNode
    {
        public readonly string Value;
        public JString(string v) { Value = v ?? ""; }
        public override string AsString(string fallback = null) => Value;
        public override double AsDouble(double fallback = 0)
            => double.TryParse(Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : fallback;
        public override bool AsBool(bool fallback = false)
            => bool.TryParse(Value, out var b) ? b : fallback;
        internal override void Write(StringBuilder sb, bool pretty, int indent) => JsonParser.WriteString(sb, Value);
    }

    public sealed class JArray : JNode
    {
        public readonly List<JNode> Items = new List<JNode>();
        public override int Count => Items.Count;
        public override JNode this[int index] => (index >= 0 && index < Items.Count) ? Items[index] : JNull.Instance;
        public JArray Add(JNode n) { Items.Add(n ?? JNull.Instance); return this; }
        public JArray Add(string s) => Add(new JString(s));
        public JArray Add(double d) => Add(new JNumber(d));

        internal override void Write(StringBuilder sb, bool pretty, int indent)
        {
            if (Items.Count == 0) { sb.Append("[]"); return; }
            sb.Append('[');
            for (int i = 0; i < Items.Count; i++)
            {
                if (i > 0) sb.Append(',');
                if (pretty) { sb.Append('\n'); JsonParser.Indent(sb, indent + 1); }
                Items[i].Write(sb, pretty, indent + 1);
            }
            if (pretty) { sb.Append('\n'); JsonParser.Indent(sb, indent); }
            sb.Append(']');
        }
    }

    public sealed class JObject : JNode
    {
        // Ordered for stable, readable output.
        public readonly List<string> Keys = new List<string>();
        public readonly Dictionary<string, JNode> Map = new Dictionary<string, JNode>();

        public override int Count => Keys.Count;
        public bool Has(string key) => Map.ContainsKey(key);

        public override JNode this[string key]
        {
            get => Map.TryGetValue(key, out var v) ? v : JNull.Instance;
            set => Set(key, value);
        }

        public JObject Set(string key, JNode value)
        {
            if (!Map.ContainsKey(key)) Keys.Add(key);
            Map[key] = value ?? JNull.Instance;
            return this;
        }
        public JObject Set(string key, string value) => Set(key, new JString(value));
        public JObject Set(string key, double value) => Set(key, new JNumber(value));
        public JObject Set(string key, bool value) => Set(key, new JBool(value));

        internal override void Write(StringBuilder sb, bool pretty, int indent)
        {
            if (Keys.Count == 0) { sb.Append("{}"); return; }
            sb.Append('{');
            for (int i = 0; i < Keys.Count; i++)
            {
                if (i > 0) sb.Append(',');
                if (pretty) { sb.Append('\n'); JsonParser.Indent(sb, indent + 1); }
                JsonParser.WriteString(sb, Keys[i]);
                sb.Append(pretty ? ": " : ":");
                Map[Keys[i]].Write(sb, pretty, indent + 1);
            }
            if (pretty) { sb.Append('\n'); JsonParser.Indent(sb, indent); }
            sb.Append('}');
        }
    }

    internal static class JsonParser
    {
        public static void Indent(StringBuilder sb, int n) { for (int i = 0; i < n; i++) sb.Append("  "); }

        public static void SkipWs(string s, ref int i)
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\n' || c == '\r') i++;
                else break;
            }
        }

        public static JNode ParseValue(string s, ref int i)
        {
            SkipWs(s, ref i);
            if (i >= s.Length) throw new FormatException("Unexpected end of JSON");
            char c = s[i];
            switch (c)
            {
                case '{': return ParseObject(s, ref i);
                case '[': return ParseArray(s, ref i);
                case '"': return new JString(ParseString(s, ref i));
                case 't': case 'f': return ParseBool(s, ref i);
                case 'n': Expect(s, ref i, "null"); return JNull.Instance;
                default: return ParseNumber(s, ref i);
            }
        }

        private static JNode ParseObject(string s, ref int i)
        {
            var obj = new JObject();
            i++; // {
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return obj; }
            while (true)
            {
                SkipWs(s, ref i);
                string key = ParseString(s, ref i);
                SkipWs(s, ref i);
                if (s[i] != ':') throw new FormatException("Expected ':'");
                i++;
                var val = ParseValue(s, ref i);
                obj.Set(key, val);
                SkipWs(s, ref i);
                if (i >= s.Length) throw new FormatException("Unterminated object");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == '}') { i++; break; }
                throw new FormatException("Expected ',' or '}'");
            }
            return obj;
        }

        private static JNode ParseArray(string s, ref int i)
        {
            var arr = new JArray();
            i++; // [
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return arr; }
            while (true)
            {
                var val = ParseValue(s, ref i);
                arr.Add(val);
                SkipWs(s, ref i);
                if (i >= s.Length) throw new FormatException("Unterminated array");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == ']') { i++; break; }
                throw new FormatException("Expected ',' or ']'");
            }
            return arr;
        }

        private static string ParseString(string s, ref int i)
        {
            if (s[i] != '"') throw new FormatException("Expected string");
            i++;
            var sb = new StringBuilder();
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c == '\\')
                {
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
                        case 'u':
                            int code = int.Parse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                            sb.Append((char)code);
                            i += 4;
                            break;
                        default: sb.Append(e); break;
                    }
                }
                else sb.Append(c);
            }
            throw new FormatException("Unterminated string");
        }

        private static JNode ParseBool(string s, ref int i)
        {
            if (s[i] == 't') { Expect(s, ref i, "true"); return new JBool(true); }
            Expect(s, ref i, "false"); return new JBool(false);
        }

        private static JNode ParseNumber(string s, ref int i)
        {
            int start = i;
            while (i < s.Length)
            {
                char c = s[i];
                if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E') i++;
                else break;
            }
            string num = s.Substring(start, i - start);
            if (num.Length == 0) throw new FormatException("Invalid number at " + start);
            return new JNumber(double.Parse(num, NumberStyles.Any, CultureInfo.InvariantCulture));
        }

        private static void Expect(string s, ref int i, string literal)
        {
            if (i + literal.Length > s.Length || s.Substring(i, literal.Length) != literal)
                throw new FormatException("Expected '" + literal + "'");
            i += literal.Length;
        }

        public static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
