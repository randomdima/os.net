using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Build.Framework;

/// <summary>
/// An image's definition (common/images/NAME.json, Build-Plan.md M17) resolved through its <c>extends</c> chain: each
/// boot entry's kernel command line, the menu, what the image carries, and the resolved image written as JSON for the
/// QEMU runner and osnet-remote (rewritten only when it changes, so the ISO built from it is rebuilt only then).
/// </summary>
/// <remarks>
/// A config writes each command-line name once: an override (Tests, Profile, Cmdline) replaces a name's value in place
/// rather than repeating the name, since the nucleus takes a name's first value and the host's configuration its last.
/// </remarks>
public class OsNetImageDefinition : Microsoft.Build.Utilities.Task
{
    /// <summary>An image in DefinitionDirectory, or a path to a definition (ending in .json).</summary>
    [Required] public string Name { get; set; }

    [Required] public string DefinitionDirectory { get; set; }

    /// <summary>Where the resolved image goes, as JSON.</summary>
    [Required] public string Resolved { get; set; }

    /// <summary>The ISO's and the reload image's paths, recorded in the resolved image.</summary>
    [Required] public string Iso { get; set; }
    public string ReloadDirectory { get; set; }

    /// <summary>The kernel suites' filter (<c>tests=</c>), for an image whose config has <c>test</c>.</summary>
    public string Tests { get; set; }

    /// <summary>Non-empty: <c>profile</c>, for an image whose config has <c>test</c>.</summary>
    public string Profile { get; set; }

    /// <summary>Command-line words, each replacing its name's value or following the image's.</summary>
    public string Cmdline { get; set; }

    /// <summary>The boot entries: identity the title, metadata CommandLine.</summary>
    [Output] public ITaskItem[] Entries { get; set; }
    [Output] public bool Menu { get; set; }
    [Output] public string Timeout { get; set; }
    [Output] public string DefaultEntry { get; set; }
    [Output] public string DataDisk { get; set; }
    [Output] public bool GpuFirmware { get; set; }
    [Output] public bool Reload { get; set; }
    /// <summary>machine.device: the image is for the device, reached with osnet-remote rather than booted in QEMU.</summary>
    [Output] public bool Device { get; set; }

    public override bool Execute()
    {
        try
        {
            var images = new ImageDefinitions(DefinitionDirectory);
            JsonObject image = images.Resolve(Name);
            List<KeyValuePair<string, JsonObject>> entries = images.EntryConfigs(Name, image);
            JsonObject imageConfig = image.Get("config") as JsonObject ?? new JsonObject();
            bool test = Equals(imageConfig.Get("test"), true);
            var overrides = new JsonObject();
            if (test && !string.IsNullOrEmpty(Tests))
                overrides.Set("tests", Tests);
            if (test && !string.IsNullOrEmpty(Profile))
                overrides.Set("profile", true);
            foreach (string word in (Cmdline ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = word.IndexOf('=');
                overrides.Set(equals < 0 ? word : word.Substring(0, equals), equals < 0 ? (object)true : word.Substring(equals + 1));
            }

            var items = new List<ITaskItem>();
            foreach (KeyValuePair<string, JsonObject> entry in entries)
            {
                var item = new Microsoft.Build.Utilities.TaskItem(entry.Key);
                item.SetMetadata("CommandLine", ImageDefinitions.CommandLine(Name, ImageDefinitions.Merge(entry.Value, overrides)));
                items.Add(item);
            }
            Entries = items.ToArray();

            JsonObject menu = image.Get("menu") as JsonObject;
            Menu = menu != null;
            Timeout = Menu ? Text(menu.Get("timeout")) ?? "5" : null;
            DefaultEntry = Menu ? Text(menu.Get("default")) ?? "1" : null;
            if (Menu && (int.Parse(DefaultEntry) < 1 || int.Parse(DefaultEntry) > items.Count))
                throw new DefinitionException($"image {Name}: menu.default {DefaultEntry} names no entry (1 to {items.Count})");
            DataDisk = image.Get("dataDisk") as string ?? "attached";
            GpuFirmware = Equals(image.Get("gpuFirmware"), true);
            Reload = Equals(image.Get("reload"), true);
            Device = image.Get("machine") is JsonObject machine && Equals(machine.Get("device"), true);

            var resolved = new JsonObject();
            resolved.Set("name", Path.GetFileNameWithoutExtension(Name));
            if (image.Get("description") is string description)
                resolved.Set("description", description);
            resolved.Set("iso", Iso.Replace('\\', '/'));
            resolved.Set("reload", Reload && !string.IsNullOrEmpty(ReloadDirectory) ? ReloadDirectory.Replace('\\', '/') : null);
            resolved.Set("dataDisk", DataDisk);
            resolved.Set("gpuFirmware", GpuFirmware);
            resolved.Set("entries", items.Select(i =>
            {
                var entry = new JsonObject();
                entry.Set("title", i.ItemSpec);
                entry.Set("commandLine", i.GetMetadata("CommandLine"));
                return (object)entry;
            }).ToList());
            if (Menu)
            {
                var menuOut = new JsonObject();
                menuOut.Set("timeout", new JsonNumber(Timeout));
                menuOut.Set("default", new JsonNumber(DefaultEntry));
                resolved.Set("menu", menuOut);
            }
            resolved.Set("machine", image.Get("machine") as JsonObject ?? new JsonObject());
            string content = Json.Write(resolved) + "\n";
            if (!File.Exists(Resolved) || File.ReadAllText(Resolved) != content)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(Resolved)));
                File.WriteAllText(Resolved, content);
            }
            return true;
        }
        catch (DefinitionException e)
        {
            Log.LogError(e.Message);
            return false;
        }
    }

    private static string Text(object value) => value is JsonNumber number ? number.Text : null;
}

public class DefinitionException : Exception
{
    public DefinitionException(string message) : base(message) { }
}

/// <summary>Reads, checks and merges image definitions; common/images/image.schema.json says the same for editors.</summary>
public class ImageDefinitions
{
    private static readonly string[] ImageKeys = { "$schema", "description", "extends", "config", "entries", "menu", "dataDisk", "gpuFirmware", "reload", "machine" };
    private static readonly string[] EntryKeys = { "title", "description", "extends", "config" };
    private static readonly string[] MenuKeys = { "timeout", "default" };
    private static readonly string[] MachineKeys = { "firmware", "gpu", "size", "smp", "device" };

    private readonly string _directory;

    public ImageDefinitions(string directory) => _directory = directory;

    /// <summary>The image merged over what it extends; configs flattened to command-line names.</summary>
    public JsonObject Resolve(string name) => Resolve(name, new List<string>());

    private JsonObject Resolve(string name, List<string> chain)
    {
        string path = name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? name : Path.Combine(_directory, name + ".json");
        if (chain.Contains(Path.GetFullPath(path)))
            throw new DefinitionException($"image {name}: extends itself ({string.Join(" -> ", chain.Select(Path.GetFileNameWithoutExtension))} -> {name})");
        if (!File.Exists(path))
            throw new DefinitionException(chain.Count == 0 ? $"no image {name}: no {path}" : $"{chain.Last()}: extends {name}, but there is no {path}");
        chain.Add(Path.GetFullPath(path));
        JsonObject own = Json.Parse(File.ReadAllText(path), path) as JsonObject
            ?? throw new DefinitionException($"{path}: not a JSON object");
        Check(path, own);
        string baseName = own.Get("extends") as string;
        own.Remove("extends");
        own.Remove("$schema");
        if (baseName == null)
            return Merge(new JsonObject(), own);
        JsonObject inherited = Resolve(baseName, chain);
        inherited.Remove("description");
        return Merge(inherited, own);
    }

    /// <summary>Each entry's title and config: the image it extends, its own, then the image's.</summary>
    public List<KeyValuePair<string, JsonObject>> EntryConfigs(string name, JsonObject image)
    {
        JsonObject imageConfig = image.Get("config") as JsonObject ?? new JsonObject();
        var result = new List<KeyValuePair<string, JsonObject>>();
        if (!(image.Get("entries") is List<object> entries) || entries.Count == 0)
        {
            if (image.Get("menu") != null)
                throw new DefinitionException($"image {name}: a menu needs entries");
            result.Add(new KeyValuePair<string, JsonObject>("os.net", imageConfig));
            return result;
        }
        if (entries.Count > 1 && image.Get("menu") == null)
            throw new DefinitionException($"image {name}: {entries.Count} entries need a menu");
        foreach (JsonObject entry in entries.Cast<JsonObject>())
        {
            var config = new JsonObject();
            if (entry.Get("extends") is string from)
            {
                JsonObject other = Resolve(from);
                if (other.Get("entries") is List<object> otherEntries && otherEntries.Count > 0)
                    throw new DefinitionException($"image {name}: entry '{entry.Get("title")}' extends {from}, which has entries of its own");
                config = other.Get("config") as JsonObject ?? new JsonObject();
            }
            config = Merge(config, entry.Get("config") as JsonObject ?? new JsonObject());
            result.Add(new KeyValuePair<string, JsonObject>((string)entry.Get("title"), Merge(config, imageConfig)));
        }
        return result;
    }

    /// <summary>
    /// Over <paramref name="under"/>: an object merges by key, a key keeping its place; null removes; anything else
    /// replaces. Neither argument changes.
    /// </summary>
    public static JsonObject Merge(JsonObject under, JsonObject over)
    {
        var result = new JsonObject();
        foreach (KeyValuePair<string, object> pair in under)
            result.Set(pair.Key, pair.Value);
        foreach (KeyValuePair<string, object> pair in over)
        {
            if (pair.Value == Json.Null)
                result.Remove(pair.Key);
            else if (pair.Value is JsonObject overObject && result.Get(pair.Key) is JsonObject underObject)
                result.Set(pair.Key, Merge(underObject, overObject));
            else
                result.Set(pair.Key, pair.Value);
        }
        return result;
    }

    /// <summary>The words of a flattened config: <c>name=value</c>, a bare name for true, nothing for false.</summary>
    public static string CommandLine(string image, JsonObject config)
    {
        var words = new List<string>();
        foreach (KeyValuePair<string, object> pair in config)
        {
            if (Equals(pair.Value, false) || pair.Value == Json.Null)
                continue;
            string word = Equals(pair.Value, true) ? pair.Key
                : pair.Key + "=" + (pair.Value is List<object> list ? string.Join(",", list.Select(Value)) : Value(pair.Value));
            if (word.Any(char.IsWhiteSpace))
                throw new DefinitionException($"image {image}: '{word}' has a space, which would split it on the command line");
            words.Add(word);
        }
        return string.Join(" ", words);
    }

    private static string Value(object value) => value is JsonNumber number ? number.Text : value.ToString();

    private static void Check(string path, JsonObject image)
    {
        Keys(path, "", image, ImageKeys);
        String(path, "extends", image);
        String(path, "description", image);
        if (image.Get("config") is object config && config != Json.Null)
            image.Set("config", Config(path, "config", image.Get("config")));
        if (image.Get("entries") is object entries && entries != Json.Null)
        {
            if (!(entries is List<object> list) || list.Any(e => !(e is JsonObject)))
                throw new DefinitionException($"{path}: entries: a list of objects");
            for (int i = 0; i < list.Count; i++)
            {
                var entry = (JsonObject)list[i];
                string at = $"entries[{i}]";
                Keys(path, at + ".", entry, EntryKeys);
                if (!(entry.Get("title") is string title) || title.Length == 0 || title.IndexOf('\n') >= 0)
                    throw new DefinitionException($"{path}: {at}.title: a one-line title is required");
                String(path, at + ".extends", entry);
                String(path, at + ".description", entry);
                if (entry.Get("config") is object entryConfig && entryConfig != Json.Null)
                    entry.Set("config", Config(path, at + ".config", entry.Get("config")));
            }
        }
        if (image.Get("menu") is object menu && menu != Json.Null)
        {
            if (!(menu is JsonObject menuObject))
                throw new DefinitionException($"{path}: menu: an object or null");
            Keys(path, "menu.", menuObject, MenuKeys);
            Whole(path, "menu.timeout", menuObject.Get("timeout"));
            Whole(path, "menu.default", menuObject.Get("default"));
        }
        OneOf(path, "dataDisk", image.Get("dataDisk"), "attached", "embedded");
        Boolean(path, "gpuFirmware", image.Get("gpuFirmware"));
        Boolean(path, "reload", image.Get("reload"));
        if (image.Get("machine") is object machine && machine != Json.Null)
        {
            if (!(machine is JsonObject m))
                throw new DefinitionException($"{path}: machine: an object");
            Keys(path, "machine.", m, MachineKeys);
            OneOf(path, "machine.firmware", m.Get("firmware"), "bios", "uefi");
            OneOf(path, "machine.gpu", m.Get("gpu"), "none", "2d", "venus");
            if (m.Get("size") is object size && !(size is string s && s.Split('x').Length == 2 && s.Split('x').All(p => p.Length > 0 && p.All(char.IsDigit))))
                throw new DefinitionException($"{path}: machine.size: WIDTHxHEIGHT, as 2560x1440");
            Whole(path, "machine.smp", m.Get("smp"));
            Boolean(path, "machine.device", m.Get("device"));
        }
    }

    /// <summary>A config flattened: nested objects' names joined with '.', values checked.</summary>
    private static JsonObject Config(string path, string at, object config)
    {
        if (!(config is JsonObject configObject))
            throw new DefinitionException($"{path}: {at}: an object of command-line names");
        var flat = new JsonObject();
        Flatten(path, at, "", configObject, flat);
        return flat;
    }

    private static void Flatten(string path, string at, string prefix, JsonObject config, JsonObject flat)
    {
        foreach (KeyValuePair<string, object> pair in config)
        {
            string name = prefix + pair.Key;
            if (name.Length == 0 || name.Any(c => char.IsWhiteSpace(c) || c == '='))
                throw new DefinitionException($"{path}: {at}: '{name}' is not a command-line name");
            if (pair.Value is JsonObject nested)
                Flatten(path, at, name + ".", nested, flat);
            else if (pair.Value is List<object> list && list.Any(v => !(v is string || v is JsonNumber)))
                throw new DefinitionException($"{path}: {at}.{name}: a list of strings and numbers");
            else
                flat.Set(name, pair.Value);
        }
    }

    private static void Keys(string path, string at, JsonObject value, string[] known)
    {
        foreach (KeyValuePair<string, object> pair in value)
        {
            if (!known.Contains(pair.Key))
                throw new DefinitionException($"{path}: {at}{pair.Key}: not a key of an image definition (known: {string.Join(", ", known)})");
        }
    }

    private static void String(string path, string at, JsonObject value)
    {
        object v = value.Get(at.Substring(at.LastIndexOf('.') + 1));
        if (v != null && !(v is string))
            throw new DefinitionException($"{path}: {at}: a string");
    }

    private static void Boolean(string path, string at, object value)
    {
        if (value != null && !(value is bool))
            throw new DefinitionException($"{path}: {at}: true or false");
    }

    private static void Whole(string path, string at, object value)
    {
        if (value != null && !(value is JsonNumber number && number.Text.All(char.IsDigit)))
            throw new DefinitionException($"{path}: {at}: a whole number");
    }

    private static void OneOf(string path, string at, object value, params string[] allowed)
    {
        if (value != null && !(value is string s && allowed.Contains(s)))
            throw new DefinitionException($"{path}: {at}: one of {string.Join(", ", allowed)}");
    }
}

/// <summary>A JSON object whose keys keep their order; setting a present key keeps its place.</summary>
public class JsonObject : List<KeyValuePair<string, object>>
{
    public object Get(string key)
    {
        int index = FindIndex(p => p.Key == key);
        return index < 0 ? null : this[index].Value;
    }

    public void Set(string key, object value)
    {
        int index = FindIndex(p => p.Key == key);
        if (index < 0)
            Add(new KeyValuePair<string, object>(key, value));
        else
            this[index] = new KeyValuePair<string, object>(key, value);
    }

    public void Remove(string key) => RemoveAll(p => p.Key == key);
}

/// <summary>A number as its JSON text, so a value reaches the command line as written.</summary>
public class JsonNumber
{
    public JsonNumber(string text) => Text = text;
    public string Text { get; }
    public override string ToString() => Text;
}

/// <summary>
/// The JSON an image definition needs (RFC 8259; .NET Standard 2.0, which tasks compile against, has no
/// System.Text.Json): objects as <see cref="JsonObject"/>, arrays as lists, strings, <see cref="JsonNumber"/>, booleans and
/// <see cref="Null"/>.
/// </summary>
public static class Json
{
    public static readonly object Null = new object();

    public static object Parse(string text, string source)
    {
        int at = 0;
        object value = ParseValue(text, ref at, source);
        SkipSpace(text, ref at);
        if (at != text.Length)
            throw Error(text, at, source, "text after the value");
        return value;
    }

    public static string Write(object value)
    {
        var text = new StringBuilder();
        Write(text, value, "");
        return text.ToString();
    }

    private static void Write(StringBuilder text, object value, string indent)
    {
        if (value == null || value == Null)
            text.Append("null");
        else if (value is bool b)
            text.Append(b ? "true" : "false");
        else if (value is JsonNumber number)
            text.Append(number.Text);
        else if (value is string s)
            WriteString(text, s);
        else if (value is JsonObject obj)
        {
            if (obj.Count == 0)
            {
                text.Append("{}");
                return;
            }
            text.Append("{\n");
            for (int i = 0; i < obj.Count; i++)
            {
                text.Append(indent).Append("  ");
                WriteString(text, obj[i].Key);
                text.Append(": ");
                Write(text, obj[i].Value, indent + "  ");
                text.Append(i + 1 < obj.Count ? ",\n" : "\n");
            }
            text.Append(indent).Append('}');
        }
        else if (value is List<object> list)
        {
            if (list.Count == 0)
            {
                text.Append("[]");
                return;
            }
            text.Append("[\n");
            for (int i = 0; i < list.Count; i++)
            {
                text.Append(indent).Append("  ");
                Write(text, list[i], indent + "  ");
                text.Append(i + 1 < list.Count ? ",\n" : "\n");
            }
            text.Append(indent).Append(']');
        }
        else
            throw new ArgumentException("not a JSON value: " + value.GetType());
    }

    private static void WriteString(StringBuilder text, string s)
    {
        text.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': text.Append("\\\""); break;
                case '\\': text.Append("\\\\"); break;
                case '\n': text.Append("\\n"); break;
                case '\r': text.Append("\\r"); break;
                case '\t': text.Append("\\t"); break;
                default:
                    if (c < ' ')
                        text.Append("\\u").Append(((int)c).ToString("x4"));
                    else
                        text.Append(c);
                    break;
            }
        }
        text.Append('"');
    }

    private static object ParseValue(string text, ref int at, string source)
    {
        SkipSpace(text, ref at);
        if (at >= text.Length)
            throw Error(text, at, source, "a value expected");
        char c = text[at];
        if (c == '{')
        {
            at++;
            var obj = new JsonObject();
            SkipSpace(text, ref at);
            if (at < text.Length && text[at] == '}')
            {
                at++;
                return obj;
            }
            while (true)
            {
                SkipSpace(text, ref at);
                if (at >= text.Length || text[at] != '"')
                    throw Error(text, at, source, "a key (a string) expected");
                int keyAt = at;
                string key = ParseString(text, ref at, source);
                if (obj.Get(key) != null)
                    throw Error(text, keyAt, source, $"'{key}' given twice");
                SkipSpace(text, ref at);
                Expect(text, ref at, ':', source);
                obj.Add(new KeyValuePair<string, object>(key, ParseValue(text, ref at, source)));
                SkipSpace(text, ref at);
                if (at < text.Length && text[at] == ',')
                {
                    at++;
                    continue;
                }
                Expect(text, ref at, '}', source);
                return obj;
            }
        }
        if (c == '[')
        {
            at++;
            var list = new List<object>();
            SkipSpace(text, ref at);
            if (at < text.Length && text[at] == ']')
            {
                at++;
                return list;
            }
            while (true)
            {
                list.Add(ParseValue(text, ref at, source));
                SkipSpace(text, ref at);
                if (at < text.Length && text[at] == ',')
                {
                    at++;
                    continue;
                }
                Expect(text, ref at, ']', source);
                return list;
            }
        }
        if (c == '"')
            return ParseString(text, ref at, source);
        if (Word(text, ref at, "true"))
            return true;
        if (Word(text, ref at, "false"))
            return false;
        if (Word(text, ref at, "null"))
            return Null;
        if (c == '-' || char.IsDigit(c))
        {
            int start = at;
            at++;
            while (at < text.Length && (char.IsDigit(text[at]) || "+-.eE".IndexOf(text[at]) >= 0))
                at++;
            return new JsonNumber(text.Substring(start, at - start));
        }
        throw Error(text, at, source, "a value expected");
    }

    private static string ParseString(string text, ref int at, string source)
    {
        at++;
        var s = new StringBuilder();
        while (at < text.Length && text[at] != '"')
        {
            char c = text[at++];
            if (c != '\\')
            {
                s.Append(c);
                continue;
            }
            if (at >= text.Length)
                break;
            char e = text[at++];
            switch (e)
            {
                case 'n': s.Append('\n'); break;
                case 't': s.Append('\t'); break;
                case 'r': s.Append('\r'); break;
                case 'b': s.Append('\b'); break;
                case 'f': s.Append('\f'); break;
                case 'u':
                    if (at + 4 > text.Length)
                        throw Error(text, at, source, "a \\u escape needs four hex digits");
                    s.Append((char)Convert.ToInt32(text.Substring(at, 4), 16));
                    at += 4;
                    break;
                default: s.Append(e); break;
            }
        }
        Expect(text, ref at, '"', source);
        return s.ToString();
    }

    private static bool Word(string text, ref int at, string word)
    {
        if (string.CompareOrdinal(text, at, word, 0, word.Length) != 0)
            return false;
        at += word.Length;
        return true;
    }

    private static void Expect(string text, ref int at, char c, string source)
    {
        if (at >= text.Length || text[at] != c)
            throw Error(text, at, source, $"'{c}' expected");
        at++;
    }

    private static void SkipSpace(string text, ref int at)
    {
        while (at < text.Length && char.IsWhiteSpace(text[at]))
            at++;
    }

    private static DefinitionException Error(string text, int at, string source, string what)
    {
        int line = 1 + text.Take(Math.Min(at, text.Length)).Count(c => c == '\n');
        return new DefinitionException($"{source}({line}): {what}");
    }
}
