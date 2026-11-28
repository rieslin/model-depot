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
    // What reading a store file found. Unwritable: the file exists but could not be read or moved aside, so it is not
    // written during this run.
    public enum KitStoreRead { Absent, Read, MovedAside, Unwritable }

    // A JSON object kept in one file. Writing goes to a temporary file, flushed to disk, which then replaces the old one,
    // so a crash never leaves half a file. One writer per file at a time within the process.
    public static class KitStore
    {
        static readonly Dictionary<string, object> gates = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        // The time in the names of moved-aside files (tests fix it to give two files the same moment).
        internal static Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

        static object GateFor(string path)
        {
            var full = Path.GetFullPath(path);
            lock (gates)
            {
                if (!gates.TryGetValue(full, out var gate)) gates[full] = gate = new object();
                return gate;
            }
        }

        // A file that is not UTF-8 JSON is moved aside under a new name, never deleted, and reading starts empty. A file
        // that cannot be opened (warning locked:), or a bad file that cannot be moved aside, gives Unwritable.
        public static KitJsonObject Read(string path, IList<string> warnings, out KitStoreRead outcome)
        {
            var name = Path.GetFileName(path);
            lock (GateFor(path))
            {
                outcome = KitStoreRead.Absent;
                if (!File.Exists(path)) return new KitJsonObject();
                byte[] bytes;
                try { bytes = File.ReadAllBytes(path); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    warnings?.Add("locked:" + name);
                    outcome = KitStoreRead.Unwritable;
                    return new KitJsonObject();
                }
                try
                {
                    var data = KitJson.ParseObject(KitJson.DecodeFile(bytes));
                    outcome = KitStoreRead.Read;
                    return data;
                }
                catch (Exception e) when (e is FormatException || e is ArgumentException)
                {
                    var aside = MoveAside(path);
                    warnings?.Add("unreadable:" + name + (aside == null ? " kept in place" : " moved to " + Path.GetFileName(aside)));
                    outcome = aside == null ? KitStoreRead.Unwritable : KitStoreRead.MovedAside;
                    return new KitJsonObject();
                }
            }
        }

        static string MoveAside(string path)
        {
            var stem = path + ".unreadable-" + Clock().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            var aside = stem;
            for (int n = 2; File.Exists(aside) || Directory.Exists(aside); n++) aside = stem + "-" + n.ToString(CultureInfo.InvariantCulture);
            try
            {
                File.Move(path, aside);
                return aside;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return null; }
        }

        // Throws IOException or UnauthorizedAccessException when the file cannot be written; the old file is then
        // unchanged and no temporary file is left.
        public static void Write(string path, KitJsonObject data)
        {
            var bytes = new UTF8Encoding(false).GetBytes(KitJson.Write(data));
            var full = Path.GetFullPath(path);
            lock (GateFor(path))
            {
                var folder = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
                var temporary = full + ".writing";
                try
                {
                    using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush(true);
                    }
                    if (File.Exists(full)) File.Replace(temporary, full, null);
                    else File.Move(temporary, full);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    try { File.Delete(temporary); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    throw;
                }
            }
        }
    }

    public sealed class KitSettingsException : Exception
    {
        public readonly string Key;   // null when the problem is the file, not one setting

        public KitSettingsException(string key, string detail) : base(key == null ? "settings: " + detail : "setting " + key + ": " + detail)
        {
            Key = key;
        }
    }

    // User settings (02 section 2.1). The keys, types and defaults are declared in the factory configuration's settings
    // section, by group: settings.<group>.<name> is the setting "<group>.<name>". Types: string, integer, number,
    // boolean, and object or array, which are replaced whole. settings.json holds the values the user set. A stored
    // value this build does not use (undeclared, of another type, refused by a rule) is reported and left in the file,
    // so going back to an older version does not lose what a newer one stored. Values go in and out as copies.
    public sealed class KitSettings
    {
        sealed class Declaration
        {
            public string Key;
            public string Type;
            public object Default;
            public List<object> Values;
        }

        readonly List<Declaration> declarations = new List<Declaration>();
        readonly Dictionary<string, Declaration> byKey = new Dictionary<string, Declaration>(StringComparer.Ordinal);
        readonly Dictionary<string, Func<object, bool>> rules = new Dictionary<string, Func<object, bool>>(StringComparer.Ordinal);
        readonly object gate = new object();
        readonly string path;
        // Both objects are replaced whole, never changed once in place, so a reader needs no lock.
        volatile KitJsonObject stored;   // the file's content when last read or written
        volatile KitJsonObject values;   // the stored values this build uses
        volatile bool writable;
        public readonly List<string> Warnings = new List<string>();

        KitSettings(string path)
        {
            this.path = path;
        }

        // False when settings.json exists but could not be read or moved aside: the defaults apply for this run and the
        // file is left as it is.
        public bool Writable => writable;

        public static KitSettings Load(KitConfig config, string path)
        {
            var settings = new KitSettings(path);
            foreach (var group in config.Obj("settings"))
            {
                if (group.Key.StartsWith("_", StringComparison.Ordinal)) continue;
                var names = group.Value as KitJsonObject;
                if (names == null) throw new KitConfigException("type", "settings." + group.Key, "expected object");
                foreach (var item in names)
                {
                    if (item.Key.StartsWith("_", StringComparison.Ordinal)) continue;
                    var key = group.Key + "." + item.Key;
                    var spec = item.Value as KitJsonObject;
                    if (spec == null || !spec.TryGetValue("type", out var type) || !(type is string) || !spec.ContainsKey("default"))
                        throw new KitConfigException("type", "settings." + key, "a setting declares type and default");
                    var d = new Declaration { Key = key, Type = (string)type };
                    if (spec.TryGetValue("values", out var v))
                    {
                        d.Values = v as List<object>;
                        if (d.Values == null) throw new KitConfigException("type", "settings." + key + ".values", "expected array");
                    }
                    d.Default = Normal(d, spec["default"]);
                    if (!Fits(d, d.Default)) throw new KitConfigException("type", "settings." + key, "the default does not fit the declaration");
                    settings.declarations.Add(d);
                    settings.byKey[key] = d;
                }
            }
            var file = KitStore.Read(path, settings.Warnings, out var outcome);
            settings.writable = outcome != KitStoreRead.Unwritable;
            settings.stored = file;
            settings.values = settings.Usable(file, settings.Warnings);
            return settings;
        }

        // The stored values this build can use; what it cannot use is reported when warnings is given.
        KitJsonObject Usable(KitJsonObject file, List<string> warnings)
        {
            var usable = new KitJsonObject();
            foreach (var pair in file)
            {
                if (!byKey.TryGetValue(pair.Key, out var d)) { warnings?.Add("unknown:" + pair.Key); continue; }
                var value = Normal(d, pair.Value);
                if (!Fits(d, value)) { warnings?.Add("type:" + pair.Key); continue; }
                if (rules.TryGetValue(pair.Key, out var rule) && !rule(value)) { warnings?.Add("rule:" + pair.Key); continue; }
                usable[pair.Key] = value;
            }
            return usable;
        }

        // An extra check for a setting the kernel owns (a theme id from themes.json, a scale from interface.scales).
        // A stored value it refuses is no longer used; it stays in the file.
        public void AddRule(string key, Func<object, bool> rule)
        {
            lock (gate)
            {
                if (!byKey.ContainsKey(key)) throw new KitSettingsException(key, "not declared");
                rules[key] = rule;
                if (values.TryGetValue(key, out var current) && !rule(current))
                {
                    var next = Copy(values);
                    next.Remove(key);
                    values = next;
                    Warnings.Add("rule:" + key);
                }
            }
        }

        public bool IsDeclared(string key) => byKey.ContainsKey(key);

        public object Get(string key)
        {
            if (!byKey.TryGetValue(key, out var d)) throw new KitSettingsException(key, "not declared");
            return KitJson.Clone(values.TryGetValue(key, out var v) ? v : d.Default);
        }

        public KitJsonObject All()
        {
            var now = values;
            var all = new KitJsonObject();
            foreach (var d in declarations) all[d.Key] = KitJson.Clone(now.TryGetValue(d.Key, out var v) ? v : d.Default);
            return all;
        }

        // All or nothing: every change is checked, the file is written, and only then do the new values apply. When
        // writing fails the IOException or UnauthorizedAccessException comes through and nothing has changed; when the
        // file could not be read at start, a KitSettingsException without a key.
        public IList<string> Set(KitJsonObject changes)
        {
            lock (gate)
            {
                if (!writable) throw new KitSettingsException(null, "settings.json could not be read, so it is not changed");
                var next = Copy(stored);
                foreach (var pair in changes)
                {
                    if (!byKey.TryGetValue(pair.Key, out var d)) throw new KitSettingsException(pair.Key, "not declared");
                    var value = Normal(d, pair.Value);
                    if (!Fits(d, value)) throw new KitSettingsException(pair.Key, "expected " + d.Type + (d.Values == null ? "" : " from the declared values"));
                    if (rules.TryGetValue(pair.Key, out var rule) && !rule(value)) throw new KitSettingsException(pair.Key, "value not allowed");
                    next[pair.Key] = KitJson.Clone(value);
                }
                var before = All();
                KitStore.Write(path, next);
                stored = next;
                values = Usable(next, null);
                return ChangedSince(before);
            }
        }

        IList<string> ChangedSince(KitJsonObject before)
        {
            var now = All();
            var changed = new List<string>();
            foreach (var d in declarations)
                if (!JsonEquals(before[d.Key], now[d.Key])) changed.Add(d.Key);
            return changed;
        }

        // Whole numbers are kept as long, and as a decimal for a number setting, as the configuration does.
        static object Normal(Declaration d, object value)
        {
            switch (value)
            {
                case int n: value = (long)n; break;
            }
            return d.Type == "number" && value is long l ? (object)(double)l : value;
        }

        static KitJsonObject Copy(KitJsonObject o)
        {
            var copy = new KitJsonObject();
            foreach (var pair in o) copy[pair.Key] = pair.Value;
            return copy;
        }

        static bool Fits(Declaration d, object value)
        {
            bool typed;
            switch (d.Type)
            {
                case "string": typed = value is string; break;
                case "integer": typed = value is long; break;
                case "number": typed = value is double; break;              // whole numbers arrive here as doubles (Normal)
                case "boolean": typed = value is bool; break;
                case "object": typed = value is KitJsonObject; break;      // replaced whole, like an array
                case "array": typed = value is List<object>; break;
                default: throw new KitConfigException("type", "settings." + d.Key, "unknown setting type " + d.Type);
            }
            if (!typed) return false;
            if (d.Values == null) return true;
            foreach (var allowed in d.Values)
                if (JsonEquals(Normal(d, allowed), value)) return true;
            return false;
        }

        public static bool JsonEquals(object a, object b) => KitJson.Write(a) == KitJson.Write(b);
    }
}
