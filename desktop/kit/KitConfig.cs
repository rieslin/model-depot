#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace AppBase.Kit
{
    public sealed class KitConfigException : Exception
    {
        public readonly string Kind;   // missing or type
        public readonly string Key;

        public KitConfigException(string kind, string key, string detail)
            : base("configuration: " + key + (kind == "missing" ? " is missing" : " has another type")
                + (detail == null ? "" : " (" + detail + ")"))
        {
            Kind = kind;
            Key = key;
        }
    }

    // The factory configuration with the local layers and environment overrides on top (02 section 2.2). The rules and
    // their cases are in kit/contract/cases/config/cases.json; every reader of every language passes the same cases.
    public sealed class KitConfig
    {
        // \A and \z: in .NET, $ also matches before a final line break
        static readonly Regex JsonInteger = new Regex(@"\A-?(0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant);
        static readonly Regex JsonNumber = new Regex(@"\A-?(0|[1-9][0-9]*)(\.[0-9]+)?([eE][+-]?[0-9]+)?\z", RegexOptions.CultureInvariant);

        public readonly KitJsonObject Data;
        public readonly IReadOnlyList<string> Warnings;

        KitConfig(KitJsonObject data, List<string> warnings)
        {
            Data = data;
            Warnings = warnings;
        }

        // layers: objects, or anything else for a layer that could not be read (counted as layer:<n>); env: name -> text
        public static KitConfig Load(KitJsonObject defaults, IList<object> layers, Func<string, string> env)
        {
            if (defaults == null) throw new ArgumentNullException(nameof(defaults));
            var warnings = new List<string>();
            var factory = (KitJsonObject)Copy(defaults, false);
            DropDotted(factory, "", warnings);
            var tree = (KitJsonObject)Copy(factory, false);
            for (int n = 0; n < layers.Count; n++)
            {
                if (layers[n] is KitJsonObject layer) Merge(tree, layer, factory, "", warnings);
                else warnings.Add("layer:" + (n + 1));
            }
            if (factory.TryGetValue("_env", out var map) && map is KitJsonObject names && env != null)
            {
                foreach (var pair in names)
                {
                    var text = env(pair.Key);
                    if (text == null) continue;
                    if (!(pair.Value is string key) || !ApplyEnvironment(tree, factory, key, text)) warnings.Add("env:" + pair.Key);
                }
            }
            return new KitConfig((KitJsonObject)StripNotes(tree), warnings);
        }

        // Every key of the reference the factory leaves out is added; an object present on both sides is filled in turn; a
        // null leaf takes the reference value. A reference object with _absent stands for that value when the key is left
        // out, and is not filled into a null the factory wrote (update: null, engine: null stay without update or engine).
        internal static void Fill(KitJsonObject factory, KitJsonObject reference)
        {
            foreach (var pair in reference)
            {
                if (pair.Key.StartsWith("_", StringComparison.Ordinal)) continue;
                var refObject = pair.Value as KitJsonObject;
                if (!factory.TryGetValue(pair.Key, out var have))
                {
                    if (refObject != null && refObject.TryGetValue("_absent", out var absent)) factory[pair.Key] = absent;
                    else factory[pair.Key] = Copy(pair.Value, false);
                }
                else if (have is KitJsonObject inner && refObject != null) Fill(inner, refObject);
                else if (have == null && refObject == null) factory[pair.Key] = Copy(pair.Value, false);
            }
        }

        static void DropDotted(KitJsonObject node, string path, List<string> warnings)
        {
            foreach (var key in new List<string>(node.Keys))
            {
                if (key.StartsWith("_", StringComparison.Ordinal)) continue;
                if (key.IndexOf('.') >= 0)
                {
                    warnings.Add("dot:" + path + key);
                    node.Remove(key);
                }
                else if (node[key] is KitJsonObject inner) DropDotted(inner, path + key + ".", warnings);
            }
        }

        // Files: the factory file must read; a layer file that does not exist is no layer; one that exists but does not
        // read counts as layer:<n> (its position in the list). reference (kernel.json reference) fills what the factory
        // file leaves out, before anything else.
        public static KitConfig LoadFiles(string defaultsPath, IList<string> layerPaths, Func<string, string> env, KitJsonObject reference = null)
        {
            var defaults = KitJson.ParseObject(KitJson.ReadFileText(defaultsPath));
            if (reference != null) Fill(defaults, reference);
            var layers = new List<object>();
            foreach (var path in layerPaths)
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) { layers.Add(new KitJsonObject()); continue; }
                try { layers.Add(KitJson.Parse(KitJson.ReadFileText(path))); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is FormatException || e is ArgumentException)
                {
                    layers.Add(null);
                }
            }
            return Load(defaults, layers, env);
        }

        // ---- reading values -----------------------------------------------------------------------------------------
        // type: string, integer, number, boolean, object, array
        public object Get(string key, string type, bool nullable = false)
        {
            if (!Find(Data, key, out var value)) throw new KitConfigException("missing", key, null);
            if (value == null && nullable) return null;
            if (!HasType(value, type)) throw new KitConfigException("type", key, "expected " + type + ", found " + KindOf(value));
            return value;
        }

        public string Str(string key) => (string)Get(key, "string");
        public long Int(string key) => (long)Get(key, "integer");
        public double Num(string key) => Convert.ToDouble(Get(key, "number"), CultureInfo.InvariantCulture);
        public bool Bool(string key) => (bool)Get(key, "boolean");
        public KitJsonObject Obj(string key, bool nullable = false) => (KitJsonObject)Get(key, "object", nullable);
        public List<object> Arr(string key) => (List<object>)Get(key, "array");

        public bool Has(string key) => Find(Data, key, out _);

        // A key the product may leave out: absent or null gives the reference value; written, it must have the type.
        public object Optional(string key, string type, object fallback) => Has(key) ? Get(key, type, true) ?? fallback : fallback;
        public bool OptBool(string key, bool fallback) => (bool)Optional(key, "boolean", fallback);
        public long OptInt(string key, long fallback) => (long)Optional(key, "integer", fallback);

        internal static bool Find(KitJsonObject root, string key, out object value)
        {
            value = null;
            object node = root;
            foreach (var part in key.Split('.'))
            {
                var o = node as KitJsonObject;
                if (o == null || part.Length == 0 || part[0] == '_' || !o.TryGetValue(part, out node)) return false;
            }
            value = node;
            return true;
        }

        static bool HasType(object value, string type)
        {
            switch (type)
            {
                case "string": return value is string;
                case "integer": return value is long;
                case "number": return value is long || value is double;
                case "boolean": return value is bool;
                case "object": return value is KitJsonObject;
                case "array": return value is List<object>;
            }
            throw new ArgumentException("unknown configuration type " + type);
        }

        public static string KindOf(object value)
        {
            if (value == null) return "null";
            if (value is bool) return "boolean";
            if (value is long) return "integer";
            if (value is double) return "number";
            if (value is string) return "string";
            if (value is KitJsonObject) return "object";
            if (value is List<object>) return "array";
            return value.GetType().Name;
        }

        // ---- merging ------------------------------------------------------------------------------------------------
        // The type a layer value must have is the defaults' type for that key, never an earlier layer's.
        static bool Accepts(object factoryValue, object value)
        {
            var old = KindOf(factoryValue);
            var now = KindOf(value);
            return old == now || (old == "number" && now == "integer");
        }

        // A whole number given for a decimal default is kept as a decimal.
        static object Store(object value, object factoryValue) =>
            value is long l && factoryValue is double ? (object)(double)l : value;

        // factory: the defaults at this level, or null inside an entry an open object took, where any type goes.
        static void Merge(KitJsonObject into, KitJsonObject layer, KitJsonObject factory, string path, List<string> warnings)
        {
            bool open = into.TryGetValue("_open", out var flag) && flag is bool b && b;
            foreach (var pair in layer)
            {
                if (pair.Key.StartsWith("_", StringComparison.Ordinal)) continue;
                var full = path + pair.Key;
                if (!into.TryGetValue(pair.Key, out var current))
                {
                    if (open) into[pair.Key] = Copy(pair.Value, true);
                    else warnings.Add("unknown:" + full);
                    continue;
                }
                if (factory == null || !factory.TryGetValue(pair.Key, out var factoryValue))
                {
                    if (current is KitJsonObject added && pair.Value is KitJsonObject more) Merge(added, more, null, full + ".", warnings);
                    else into[pair.Key] = Copy(pair.Value, true);
                    continue;
                }
                if (factoryValue == null) { into[pair.Key] = Copy(pair.Value, true); continue; }
                if (!Accepts(factoryValue, pair.Value)) { warnings.Add("type:" + full); continue; }
                if (factoryValue is KitJsonObject factoryInner) Merge((KitJsonObject)current, (KitJsonObject)pair.Value, factoryInner, full + ".", warnings);
                else into[pair.Key] = Store(Copy(pair.Value, false), factoryValue);
            }
        }

        // A deep copy without notes; with open, every object in it is marked open (a new entry of an open object).
        static object Copy(object value, bool open)
        {
            if (value is KitJsonObject o)
            {
                var copy = new KitJsonObject();
                foreach (var pair in o)
                {
                    if (open && pair.Key.StartsWith("_", StringComparison.Ordinal)) continue;
                    copy[pair.Key] = Copy(pair.Value, open);
                }
                if (open) copy["_open"] = true;
                return copy;
            }
            if (value is List<object> list)
            {
                var copy = new List<object>(list.Count);
                foreach (var item in list) copy.Add(Copy(item, open));
                return copy;
            }
            return value;
        }

        static object StripNotes(object value)
        {
            if (value is KitJsonObject o)
            {
                var copy = new KitJsonObject();
                foreach (var pair in o)
                    if (!pair.Key.StartsWith("_", StringComparison.Ordinal)) copy[pair.Key] = StripNotes(pair.Value);
                return copy;
            }
            if (value is List<object> list)
            {
                var copy = new List<object>(list.Count);
                foreach (var item in list) copy.Add(StripNotes(item));
                return copy;
            }
            return value;
        }

        // ---- environment overrides ------------------------------------------------------------------------------------
        // The text is read as the type of the defaults' value for the key; the key must be one the defaults have.
        static bool ApplyEnvironment(KitJsonObject tree, KitJsonObject factory, string key, string text)
        {
            if (!Find(factory, key, out var factoryValue)) return false;
            var parts = key.Split('.');
            KitJsonObject parent = tree;
            for (int k = 0; k < parts.Length - 1; k++)
            {
                if (!parent.TryGetValue(parts[k], out var next) || !(next is KitJsonObject o)) return false;
                parent = o;
            }
            var last = parts[parts.Length - 1];
            var current = factoryValue;
            object value;
            switch (KindOf(current))
            {
                case "boolean":
                    if (text == "true" || text == "1") value = true;
                    else if (text == "false" || text == "0") value = false;
                    else return false;
                    break;
                case "integer":
                    if (!JsonInteger.IsMatch(text) || !long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) return false;
                    value = n;
                    break;
                case "number":
                    if (!JsonNumber.IsMatch(text)) return false;
                    double d;
                    try { d = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture); }
                    catch (OverflowException) { return false; }
                    if (double.IsInfinity(d)) return false;
                    value = d;
                    break;
                case "string":
                    value = text;
                    break;
                default:
                    try { value = KitJson.Parse(text); }
                    catch (FormatException) { return false; }
                    if (current != null && KindOf(value) != KindOf(current)) return false;
                    if (current == null) value = Copy(value, true);
                    break;
            }
            parent[last] = value;
            return true;
        }
    }
}
