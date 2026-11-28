#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AppBase.Kit
{
    // The host's own text (tray, dialogs, notifications) from the strings files the page uses too (02 section 1):
    // strings/languages.json and strings/<language>/*.json, keys to text, placeholders written {name}.
    // languages.json: { "default": "zh-CN", "languages": [ { "code": "zh-CN", "name": "...", "fallback": ["en"] } ] }
    public sealed class KitStringsException : Exception
    {
        public readonly string File;

        public KitStringsException(string file, string detail) : base("strings: " + file + ": " + detail)
        {
            File = file;
        }
    }

    public sealed class KitStrings
    {
        readonly Dictionary<string, Dictionary<string, string>> byLanguage = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        readonly List<string> chain = new List<string>();
        readonly HashSet<string> reported = new HashSet<string>(StringComparer.Ordinal);
        public readonly List<string> Warnings = new List<string>();

        public string Language => chain[0];
        public IReadOnlyList<string> Codes { get; private set; }

        // setting: "system" or a language code; system: the system's language, such as zh-CN or en-US
        public static KitStrings Load(string folder, string setting, string system)
        {
            var strings = new KitStrings();
            var tablePath = Path.Combine(folder, "languages.json");
            var table = ReadObject(tablePath);
            var fallback = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var codes = new List<string>();
            if (!(table.TryGetValue("default", out var d) && d is string defaultCode)) throw new KitStringsException(tablePath, "default: a language code is required");
            if (!(table.TryGetValue("languages", out var l) && l is List<object> languages && languages.Count > 0))
                throw new KitStringsException(tablePath, "languages: a non-empty array is required");
            foreach (var item in languages)
            {
                if (!(item is KitJsonObject entry && entry.TryGetValue("code", out var c) && c is string code))
                    throw new KitStringsException(tablePath, "languages: each entry needs a code");
                codes.Add(code);
                var after = new List<string>();
                if (entry.TryGetValue("fallback", out var f) && f is List<object> list)
                    foreach (var next in list) if (next is string s) after.Add(s);
                fallback[code] = after;
            }
            if (!codes.Contains(defaultCode)) throw new KitStringsException(tablePath, "default: " + defaultCode + " is not among the languages");
            strings.Codes = codes;
            // a setting naming a language the app lacks counts as "system"
            var chosen = (setting == "system" || string.IsNullOrEmpty(setting) ? null : Resolve(setting, codes)) ?? Resolve(system, codes) ?? defaultCode;
            strings.AddToChain(chosen, fallback);
            strings.AddToChain(defaultCode, fallback);
            foreach (var code in strings.chain) strings.byLanguage[code] = strings.ReadLanguage(Path.Combine(folder, code));
            return strings;
        }

        // The exact code, else the first language of the same family (zh-TW for zh-HK), else none.
        static string Resolve(string wanted, IList<string> codes)
        {
            if (string.IsNullOrEmpty(wanted)) return null;
            foreach (var code in codes)
                if (string.Equals(code, wanted, StringComparison.OrdinalIgnoreCase)) return code;
            var family = wanted.Split('-')[0];
            foreach (var code in codes)
                if (string.Equals(code.Split('-')[0], family, StringComparison.OrdinalIgnoreCase)) return code;
            return null;
        }

        void AddToChain(string code, Dictionary<string, List<string>> fallback)
        {
            if (code == null || chain.Contains(code)) return;
            chain.Add(code);
            if (fallback.TryGetValue(code, out var after))
                foreach (var next in after) AddToChain(next, fallback);
        }

        Dictionary<string, string> ReadLanguage(string folder)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!Directory.Exists(folder)) { Warnings.Add("missing-language:" + Path.GetFileName(folder)); return map; }
            var files = Directory.GetFiles(folder, "*.json");
            Array.Sort(files, StringComparer.Ordinal);
            foreach (var file in files)
            {
                foreach (var pair in ReadObject(file))
                {
                    if (pair.Key.StartsWith("_", StringComparison.Ordinal) || !(pair.Value is string text)) continue;
                    if (map.ContainsKey(pair.Key)) Warnings.Add("duplicate:" + pair.Key);
                    map[pair.Key] = text;
                }
            }
            return map;
        }

        static KitJsonObject ReadObject(string path)
        {
            try { return KitJson.ParseObject(KitJson.ReadFileText(path)); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is FormatException || e is ArgumentException)
            {
                throw new KitStringsException(path, e.Message);
            }
        }

        // T("tray.quit"), T("update.ready", "version", "1.2.0"). A key no language has comes back as the key itself and
        // is reported once in Warnings.
        public string T(string key, params object[] namesAndValues)
        {
            string text = null;
            foreach (var code in chain)
                if (byLanguage[code].TryGetValue(key, out text)) break;
            if (text == null)
            {
                if (reported.Add(key)) Warnings.Add("missing:" + key);
                return key;
            }
            if (namesAndValues == null || namesAndValues.Length == 0) return text;
            var sb = new StringBuilder(text);
            for (int i = 0; i + 1 < namesAndValues.Length; i += 2)
                sb.Replace("{" + namesAndValues[i] + "}", Convert.ToString(namesAndValues[i + 1], CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }
}
