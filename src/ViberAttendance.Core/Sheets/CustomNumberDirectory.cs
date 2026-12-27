using System.Globalization;
using System.Text;
using ViberAttendance.Core.Configuration;

namespace ViberAttendance.Core.Sheets;

public static class CustomNumberDirectory
{
    public static string Key(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(name.Length);
        foreach (var character in name.Normalize(NormalizationForm.FormKC))
        {
            if (!char.IsWhiteSpace(character) &&
                char.GetUnicodeCategory(character) != UnicodeCategory.Format)
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    public static List<CustomNumber> Normalize(IEnumerable<CustomNumber>? items)
    {
        var result = new List<CustomNumber>();
        var byIdentity = new Dictionary<string, int>(StringComparer.Ordinal);
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items ?? [])
        {
            if (item is null)
            {
                continue;
            }

            var name = item.Name?.Trim() ?? string.Empty;
            var code = item.Code?.Trim() ?? string.Empty;
            var identity = item.Identity?.Trim() ?? string.Empty;
            var nameKey = Key(name);
            if (code.Length == 0 || (nameKey.Length == 0 && identity.Length == 0))
            {
                continue;
            }

            var stored = new CustomNumber { Name = name, Code = code, Identity = identity };
            if (identity.Length > 0)
            {
                if (byIdentity.TryGetValue(identity, out var index))
                {
                    result[index] = stored;
                }
                else
                {
                    byIdentity[identity] = result.Count;
                    result.Add(stored);
                }
            }
            else if (byName.TryGetValue(nameKey, out var index))
            {
                result[index] = stored;
            }
            else
            {
                byName[nameKey] = result.Count;
                result.Add(stored);
            }
        }

        return result;
    }

    public static List<CustomNumber> Merge(IEnumerable<CustomNumber>? current, IEnumerable<CustomNumber>? incoming) =>
        Normalize((current ?? []).Concat(incoming ?? []));

    public static CustomNumberIndex Index(IEnumerable<CustomNumber>? items) => CustomNumberIndex.Build(Normalize(items));

    public static string Find(CustomNumberIndex? index, string? name, string? identity = null) =>
        index?.Find(name, identity) ?? string.Empty;

    /// <summary>
    /// 把同一个人收成一格用的键。有内部编号时按编号原文，没有时按去掉空白的名字。
    /// 两者都空时返回空，调用方再给这一行单独的键。
    /// </summary>
    public static string MergeToken(string? name, string? identity)
    {
        var id = identity?.Trim() ?? string.Empty;
        if (id.Length > 0)
        {
            return "\u0001" + id;
        }

        var nameKey = Key(name);
        return nameKey.Length == 0 ? string.Empty : "\u0002" + nameKey.ToUpperInvariant();
    }

    public static HashSet<string> SharedNameKeys(IEnumerable<string?> names)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var key = Key(name);
            if (key.Length == 0)
            {
                continue;
            }

            counts[key] = counts.GetValueOrDefault(key) + 1;
        }

        return counts
            .Where(pair => pair.Value > 1)
            .Select(pair => pair.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static List<CustomNumber> Parse(string? text)
    {
        var result = new List<CustomNumber>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            if (!TrySplit(raw.Trim(), out var name, out var code, out var identity) || IsHeader(name, code, identity))
            {
                continue;
            }

            result.Add(new CustomNumber { Name = name, Code = code, Identity = identity });
        }

        return result;
    }

    private static bool TrySplit(string line, out string name, out string code, out string identity)
    {
        name = string.Empty;
        code = string.Empty;
        identity = string.Empty;
        if (line.Length == 0)
        {
            return false;
        }

        if (line.Contains('\t'))
        {
            var parts = line.Split('\t');
            name = parts[0].Trim();
            code = parts.Length > 1 ? parts[1].Trim() : string.Empty;
            identity = parts.Length > 2 ? parts[2].Trim() : string.Empty;
        }
        else if (line.Contains(',') || line.Contains('，'))
        {
            var parts = line.Split([',', '，'], 3);
            name = parts[0].Trim();
            code = parts.Length > 1 ? parts[1].Trim() : string.Empty;
            identity = parts.Length > 2 ? parts[2].Trim() : string.Empty;
        }
        else
        {
            var split = -1;
            for (var index = line.Length - 1; index >= 0; index--)
            {
                if (char.IsWhiteSpace(line[index]))
                {
                    split = index;
                    break;
                }
            }

            if (split <= 0)
            {
                return false;
            }

            name = line[..split].Trim();
            code = line[(split + 1)..].Trim();
        }

        return code.Length > 0 && (name.Length > 0 || identity.Length > 0);
    }

    private static bool IsHeader(string name, string code, string identity)
    {
        var nameKey = Key(name);
        var codeKey = Key(code);
        var nameIsHeader = nameKey.Equals("姓名", StringComparison.OrdinalIgnoreCase)
            || nameKey.Equals("名字", StringComparison.OrdinalIgnoreCase)
            || nameKey.Equals("名称", StringComparison.OrdinalIgnoreCase)
            || nameKey.Equals("name", StringComparison.OrdinalIgnoreCase);
        var codeIsHeader = codeKey.Equals("自定义号码", StringComparison.OrdinalIgnoreCase)
            || codeKey.Equals("号码", StringComparison.OrdinalIgnoreCase)
            || codeKey.Equals("编号", StringComparison.OrdinalIgnoreCase)
            || codeKey.Equals("编码", StringComparison.OrdinalIgnoreCase)
            || codeKey.Equals("code", StringComparison.OrdinalIgnoreCase)
            || codeKey.Equals("number", StringComparison.OrdinalIgnoreCase);
        if (!nameIsHeader || !codeIsHeader)
        {
            return false;
        }

        if (identity.Length == 0)
        {
            return true;
        }

        var identityKey = Key(identity);
        return identityKey.Equals("内部编号", StringComparison.OrdinalIgnoreCase)
            || identityKey.Equals("编号", StringComparison.OrdinalIgnoreCase)
            || identityKey.Equals("identity", StringComparison.OrdinalIgnoreCase)
            || identityKey.Equals("id", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class CustomNumberIndex
{
    private readonly Dictionary<string, string> _byIdentity;
    private readonly Dictionary<string, string> _byName;
    private readonly List<(string NameKey, string Code)> _identityNames;

    private CustomNumberIndex(
        Dictionary<string, string> byIdentity,
        Dictionary<string, string> byName,
        List<(string NameKey, string Code)> identityNames)
    {
        _byIdentity = byIdentity;
        _byName = byName;
        _identityNames = identityNames;
    }

    public static CustomNumberIndex Build(IEnumerable<CustomNumber> items)
    {
        var byIdentity = new Dictionary<string, string>(StringComparer.Ordinal);
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var identityNames = new List<(string NameKey, string Code)>();
        foreach (var item in items)
        {
            var identity = item.Identity?.Trim() ?? string.Empty;
            if (identity.Length > 0)
            {
                byIdentity[identity] = item.Code;
                var nameKey = CustomNumberDirectory.Key(item.Name);
                if (nameKey.Length > 0)
                {
                    identityNames.Add((nameKey, item.Code));
                }
            }
            else
            {
                var nameKey = CustomNumberDirectory.Key(item.Name);
                if (nameKey.Length > 0)
                {
                    byName[nameKey] = item.Code;
                }
            }
        }

        return new CustomNumberIndex(byIdentity, byName, identityNames);
    }

    public string Find(string? name, string? identity)
    {
        var id = identity?.Trim() ?? string.Empty;
        if (id.Length > 0 && _byIdentity.TryGetValue(id, out var byIdentity))
        {
            return byIdentity;
        }

        var nameKey = CustomNumberDirectory.Key(name);
        if (nameKey.Length > 0 && _byName.TryGetValue(nameKey, out var byName))
        {
            return byName;
        }

        return id.Length == 0 && TryMatchNameRow(name, out var code) ? code : string.Empty;
    }

    /// <summary>
    /// 表格里已有的行只有姓名。号码只有一个时可以写；同一个名字对上了多个不同号码时不写，避免串号。
    /// 没有号码时 <paramref name="code"/> 为空，调用方照旧清掉格子。
    /// </summary>
    public bool TryMatchNameRow(string? name, out string code)
    {
        code = string.Empty;
        var nameKey = CustomNumberDirectory.Key(name);
        if (nameKey.Length == 0)
        {
            return false;
        }

        var codes = new List<string>();
        if (_byName.TryGetValue(nameKey, out var nameCode))
        {
            codes.Add(nameCode);
        }

        foreach (var item in _identityNames)
        {
            if (item.NameKey.Equals(nameKey, StringComparison.OrdinalIgnoreCase))
            {
                codes.Add(item.Code);
            }
        }

        var distinct = codes.Distinct(StringComparer.Ordinal).ToArray();
        if (distinct.Length > 1)
        {
            return false;
        }

        if (distinct.Length == 1)
        {
            code = distinct[0];
        }

        return true;
    }
}

public static class RecordCellCopy
{
    public static string Text(string? shown)
    {
        if (string.IsNullOrWhiteSpace(shown))
        {
            return string.Empty;
        }

        var value = shown.Trim();
        return value is "—" or "–" or "-" ? string.Empty : value;
    }

    public static string Choose(string? header, string? shown, string? displayName = null, string? statusText = null)
    {
        var value = header switch
        {
            "用户" => displayName,
            "当前状态" => statusText ?? shown,
            _ => shown
        };
        return Text(value);
    }
}
