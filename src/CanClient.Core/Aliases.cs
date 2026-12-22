using System.Text.RegularExpressions;
using CanClient.Core.Fsd;
using CanClient.Core.Util;

namespace CanClient.Core;

/// <summary>
/// 自定义指令，文件 Aliases\Alias.txt，格式和 CAN 管制客户端（以及 CRC）一样：每行“.名称 替换文字”，
/// $1 $2 … 是参数，可以嵌套；结果以“.”开头当命令执行，否则当文字发出。
/// 内置命令优先，不能被同名的自定义指令顶掉。
/// </summary>
public sealed partial class Aliases
{
    private const int MaxLength = 2000;
    private sealed record Alias(int ArgumentCount, string Replacement);

    private readonly Dictionary<string, Alias> _map = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^(\.\w+)\s+(.+)$")]
    private static partial Regex LineRegex();

    [GeneratedRegex(@"\$([A-Za-z]+\d?)")]
    private static partial Regex VariableRegex();

    public static string FilePath => Path.Combine(AppPaths.DataDirectory, "Aliases", "Alias.txt");

    public int Count => _map.Count;
    public bool Contains(string name) => _map.ContainsKey(name);

    /// <summary>重新读取文件；没有就先放一份带说明的模板。返回错误说明，成功返回 null。</summary>
    public string? Load(string? path = null)
    {
        path ??= FilePath;
        try
        {
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, Template.ReplaceLineEndings(), new System.Text.UTF8Encoding(true));
            }
            // 记事本存成 ANSI（GBK）的也认
            Parse(FsdProtocol.DecodePacket(File.ReadAllBytes(path)).TrimStart('\uFEFF'));
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"读取自定义指令失败：{e.Message}";
        }
    }

    internal void Parse(string text)
    {
        _map.Clear();
        foreach (var raw in text.Split('\n'))
        {
            var match = LineRegex().Match(raw.Trim());
            if (!match.Success)
                continue;
            var replacement = match.Groups[2].Value;
            var count = 0;
            while (replacement.Contains("$" + (count + 1), StringComparison.Ordinal))
                count++;
            _map[match.Groups[1].Value] = new Alias(count, replacement);
        }
    }

    private static string[] Tokenize(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>展开（从右往左，和管制客户端相同）。引用自己导致展开不完时抛 ArgumentException。</summary>
    public string Expand(string text, Func<string, string?> variable)
    {
        var tokens = Tokenize(text).ToList();
        var passes = 100;
        for (var n = tokens.Count - 1; n >= 0; n--)
        {
            if (!_map.TryGetValue(tokens[n], out var alias))
                continue;
            var result = alias.Replacement;
            for (var i = 1; i <= alias.ArgumentCount; i++)
                result = result.Replace("$" + i, n + i < tokens.Count ? tokens[n + i] : "", StringComparison.Ordinal);
            if (--passes <= 0 || result.Length > MaxLength)
                throw new ArgumentException("自定义指令展开不完或太长，可能引用了自己。");
            tokens.RemoveRange(n, Math.Min(alias.ArgumentCount + 1, tokens.Count - n));
            tokens.InsertRange(n, Tokenize(result));
            n = tokens.Count;
        }
        return VariableRegex().Replace(string.Join(' ', tokens),
            m => variable(m.Groups[1].Value.ToLowerInvariant()) is { } value ? value.Length > 0 ? value : "----" : m.Value);
    }

    private const string Template = """
        ; CAN Pilot 自定义指令（格式和 CAN 管制客户端的 Alias.txt 相同）
        ; 每行：.名称 替换文字      不以“.”开头的行（比如这行）是注释。
        ; 改完保存，在消息框输入 .reloadaliases 生效。
        ;
        ; $1 $2 … 是名称后面的词。替换结果以“.”开头就当命令执行，否则作为文字发出。
        ; 变量：$callsign $type $com1 $com2 $squawk $alt $time $dep $arr（取不到时为 ----）
        ;   $dep $arr 取客户端“飞行计划”窗口里的内容，网页交的计划读不到。
        ; 内置命令（.com1 .msg 等，见 .help）不能被同名指令替换。
        ;
        .tw .com1 118.100
        .radio $1, $callsign, radio check on $com1.
        .thx Thank you, good day.
        """;
}
