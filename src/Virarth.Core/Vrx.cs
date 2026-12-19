using System.Reflection;
using System.Text;
using System.Text.Json.Serialization;

namespace Virarth;

/// <summary>The .vrx settings file: INI-like "key = value" lines under [vm]; a list repeats its key. Unknown keys are
/// skipped, so older Virarth versions read newer files.</summary>
public static class Vrx
{
    public const string Extension = ".vrx";

    static readonly PropertyInfo[] Props = typeof(VmConfig).GetProperties()
        .Where(p => p.CanWrite && p.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always })
        .ToArray();

    static string Key(PropertyInfo p) => string.Concat((p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? p.Name)
        .Select((c, i) => char.IsUpper(c) ? (i > 0 ? "-" : "") + char.ToLowerInvariant(c) : c.ToString()));

    public static string Write(VmConfig vm)
    {
        var sb = new StringBuilder();
        sb.Append("; Virarth 仮想マシン設定（ダブルクリックで Virarth に読み込み）\r\n[vm]\r\n");
        foreach (var p in Props)
        {
            var value = p.GetValue(vm);
            if (value is null) continue;
            var key = Key(p);
            if (value is IEnumerable<string> list)
                foreach (var item in list) sb.Append($"{key} = {item}\r\n");
            else
                sb.Append($"{key} = {(value is bool b ? (b ? "yes" : "no") : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture))}\r\n");
        }
        return sb.ToString();
    }

    public static VmConfig Read(string text)
    {
        var vm = new VmConfig();
        var byKey = Props.ToDictionary(Key, StringComparer.OrdinalIgnoreCase);
        var lists = new Dictionary<PropertyInfo, List<string>>();
        var section = "vm";
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line[0] == '[') { section = line.Trim('[', ']').Trim().ToLowerInvariant(); continue; }
            var eq = line.IndexOf('=');
            if (section != "vm" || eq <= 0 || !byKey.TryGetValue(line[..eq].Trim(), out var p)) continue;
            var value = line[(eq + 1)..].Trim();
            var type = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            if (p.PropertyType == typeof(List<string>))
            {
                if (!lists.TryGetValue(p, out var l)) lists[p] = l = [];
                l.Add(value);
            }
            else if (type == typeof(string)) p.SetValue(vm, value);
            else if (type == typeof(bool)) p.SetValue(vm, value.ToLowerInvariant() is "yes" or "true" or "on" or "1");
            else if (type == typeof(int) && int.TryParse(value, out var n)) p.SetValue(vm, n);
        }
        foreach (var (p, l) in lists) p.SetValue(vm, l);
        return vm;
    }

    /// <summary>Whether text looks like a .vrx (a vm.json starts with '{').</summary>
    public static bool Looks(string text) => text.TrimStart('\uFEFF', ' ', '\t', '\r', '\n') is var t && t.Length > 0 && t[0] != '{';
}
