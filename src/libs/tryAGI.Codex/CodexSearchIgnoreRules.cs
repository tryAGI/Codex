using System.Text;
using System.Text.RegularExpressions;

namespace tryAGI.Codex;

/// <summary>Ignore sources in increasing precedence. The host supplies authorized contents only.</summary>
public enum CodexSearchIgnoreKind
{
    /// <summary>Git global exclusions.</summary>
    Global,
    /// <summary>Repository info/exclude.</summary>
    Repository,
    /// <summary>Directory-specific .gitignore.</summary>
    GitIgnore,
    /// <summary>Directory-specific .ignore.</summary>
    Ignore,
}

/// <summary>Base is relative to the search root. For authorized parent files put the relative
/// path from the rule directory to the search root in ParentPrefix and leave Base empty.</summary>
public sealed record CodexSearchIgnoreFile(CodexSearchIgnoreKind Kind, string Base, string Contents,
    string ParentPrefix = "")
{
    /// <inheritdoc/>
    public override string ToString() => $"Search ignore source {Kind}";
}

/// <summary>Immutable ignore policy for one authorized root and configuration revision.
/// Pass IgnoredAsync to CodexStableDirectoryFileSearchSource. Never reads a filesystem.</summary>
public sealed class CodexSearchIgnoreRules
{
    private sealed record Rule(string Base, string Prefix, Regex Match, bool DirectoryOnly, bool Negated);
    private readonly CodexFileSearchRoot root;
    private readonly Rule[] rules;
    private readonly StringComparison comparison;

    /// <summary>Build a bounded rule set. Later matching lines at equal precedence win.</summary>
    public CodexSearchIgnoreRules(CodexFileSearchRoot root, IEnumerable<CodexSearchIgnoreFile> files,
        bool ignoreCase = false)
    {
        this.root = root ?? throw new ArgumentNullException(nameof(root));
        ArgumentNullException.ThrowIfNull(files);
        comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
        if (ignoreCase) options |= RegexOptions.IgnoreCase;
        var list = new List<Rule>();
        var sources = files.Take(4097).ToArray();
        if (sources.Length > 4096 || sources.Sum(x => (long)x.Contents.Length) > 4194304)
            throw new InvalidDataException("Ignore source budget exceeded.");
        foreach (var source in sources.OrderBy(x => x.Kind).ThenBy(x => Depth(x.Base) - Depth(x.ParentPrefix)))
        {
            if (!Enum.IsDefined(source.Kind) || !ValidPath(source.Base) || !ValidPath(source.ParentPrefix)
                || source.Base.Length > 0 && source.ParentPrefix.Length > 0)
                throw new InvalidDataException("Invalid ignore scope.");
            using var reader = new StringReader(source.Contents.TrimStart('\uFEFF'));
            while (reader.ReadLine() is { } raw)
            {
                if (raw.Length == 0 || raw[0] == '#') continue;
                var line = raw;
                while (line.EndsWith(' '))
                {
                    var escapes = 0;
                    for (var i = line.Length - 2; i >= 0 && line[i] == '\\'; i--) escapes++;
                    if ((escapes & 1) != 0) break;
                    line = line[..^1];
                }
                var negate = line.StartsWith('!');
                if (negate) line = line[1..];
                var directory = line.EndsWith('/');
                if (directory) line = line[..^1];
                var anchored = line.Contains('/');
                if (line.StartsWith('/')) line = line[1..];
                if (line.Length == 0) continue;
                if (line.Length > 4096 || list.Count >= 32768) throw new InvalidDataException("Ignore rule budget exceeded.");
                var pattern = (anchored ? @"\A" : @"\A(?:[^/]+/)*") + Glob(line) + @"\z";
                list.Add(new(source.Base, source.ParentPrefix, new Regex(pattern, options, TimeSpan.FromMilliseconds(100)),
                    directory, negate));
            }
        }
        rules = list.ToArray();
    }

    private static int Depth(string path) => path.Length == 0 ? 0 : 1 + path.Count(c => c == '/');
    private static bool ValidPath(string path) => path.Length == 0 ||
        !path.Contains('\0') && !path.Contains('\\') && path.Split('/').All(p => p is not ("" or "." or ".."));

    /// <summary>Check each ancestor as well, since negating a leaf cannot reopen a pruned directory.</summary>
    public ValueTask<bool> IgnoredAsync(CodexFileSearchRoot scope, CodexFileSearchEntry entry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (root != scope) throw new UnauthorizedAccessException("Ignore scope changed.");
        var path = entry.Path.Replace(Path.DirectorySeparatorChar, '/');
        if (path.Length == 0 || !ValidPath(path)) return ValueTask.FromResult(true);
        var offset = 0;
        while (true)
        {
            var end = path.IndexOf('/', offset);
            var part = end < 0 ? path : path[..end];
            if (part[offset..].Equals(".git", StringComparison.OrdinalIgnoreCase)) return ValueTask.FromResult(true);
            for (var i = rules.Length - 1; i >= 0; i--)
            {
                if ((i & 63) == 0) ct.ThrowIfCancellationRequested();
                var rule = rules[i];
                if (rule.DirectoryOnly && end < 0 && !entry.IsDirectory) continue;
                var relative = part;
                if (rule.Base.Length > 0)
                {
                    if (part.Length <= rule.Base.Length || part[rule.Base.Length] != '/' ||
                        !part.StartsWith(rule.Base, comparison)) continue;
                    relative = part[(rule.Base.Length + 1)..];
                }
                else if (rule.Prefix.Length > 0) relative = rule.Prefix + "/" + part;
                if (!rule.Match.IsMatch(relative)) continue;
                if (!rule.Negated) return ValueTask.FromResult(true);
                break;
            }
            if (end < 0) return ValueTask.FromResult(false);
            offset = end + 1;
        }
    }

    private static string Glob(string pattern)
    {
        var result = new StringBuilder();
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length) result.Append(Regex.Escape(pattern[++i].ToString()));
            else if (c == '?') result.Append("[^/]");
            else if (c == '*')
            {
                var first = i;
                while (i + 1 < pattern.Length && pattern[i + 1] == '*') i++;
                if (i == first + 1 && (first == 0 || pattern[first - 1] == '/') &&
                    (i + 1 == pattern.Length || pattern[i + 1] == '/'))
                {
                    if (i + 1 == pattern.Length) result.Append(@"[\s\S]*");
                    else { result.Append("(?:[^/]+/)*"); i++; }
                }
                else result.Append("[^/]*");
            }
            else if (c == '[' && CharacterClass(pattern, i, out var expression, out var last))
            {
                result.Append(expression);
                i = last;
            }
            else result.Append(Regex.Escape(c.ToString()));
        }
        return result.ToString();
    }

    private static bool CharacterClass(string pattern, int open, out string expression, out int last)
    {
        expression = "";
        last = open;
        var i = open + 1;
        var negative = i < pattern.Length && pattern[i] is '!' or '^';
        if (negative) i++;
        var body = new StringBuilder();
        for (; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == ']' && body.Length > 0)
            {
                // Even a range such as [.-0] must not consume a path separator.
                expression = negative ? "[^/" + body + "]" : "[" + body + "-[/]]";
                last = i;
                return true;
            }
            if (c == '[' && i + 1 < pattern.Length && pattern[i + 1] == ':')
            {
                var close = pattern.IndexOf(":]", i + 2, StringComparison.Ordinal);
                if (close < 0) return false;
                body.Append(pattern[(i + 2)..close] switch
                {
                    "alnum" => "a-zA-Z0-9",
                    "alpha" => "a-zA-Z",
                    "blank" => @" \t",
                    "cntrl" => @"\x00-\x1F\x7F",
                    "digit" => "0-9",
                    "graph" => @"\x21-\x7E",
                    "lower" => "a-z",
                    "print" => @"\x20-\x7E",
                    "punct" => @"\x21-\x2F\x3A-\x40\x5B-\x60\x7B-\x7E",
                    "space" => @"\x09-\x0D\x20",
                    "upper" => "A-Z",
                    "xdigit" => "0-9a-fA-F",
                    _ => throw new InvalidDataException("Unknown ignore character class."),
                });
                i = close + 1;
                continue;
            }
            var escaped = c == '\\' && i + 1 < pattern.Length;
            if (escaped) c = pattern[++i];
            if (c is '[' or ']' or '\\' or '^' ||
                c == '-' && (escaped || body.Length == 0 || i + 1 == pattern.Length || pattern[i + 1] == ']'))
                body.Append('\\');
            body.Append(c);
        }
        return false;
    }
}
