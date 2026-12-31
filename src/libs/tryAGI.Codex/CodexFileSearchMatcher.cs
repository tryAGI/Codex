using System.Globalization;
using System.Text;
using static tryAGI.Codex.CodexFileSearchUnicode;

namespace tryAGI.Codex;

// Rust file-search snapshot ranking and Nucleo 4253de9 path-scoring constants.
// Reuse the two score rows and the predecessor matrix across one bounded enumeration.
internal sealed class CodexFileSearchMatcher
{
    internal const uint NameBonus = 65536;
    private readonly Atom[] atoms;
    private enum Mode { Fuzzy, Prefix, Suffix, Exact, Contains }
    private readonly record struct Atom(Rune[] Needle, bool NormalizeHaystack, Mode Kind, bool Negative);
    private readonly bool rankNames;
    private Rune[] haystack = [];
    private Cell[] previous = [];
    private Cell[] current = [];
    private short[] links = [];
    private readonly record struct Cell(int Score, int Streak);

    internal CodexFileSearchMatcher(string query)
    {
        var words = new List<Atom>();
        var start = 0;
        for (var i = 0; i <= query.Length; i++)
        {
            if (i < query.Length && (!char.IsWhiteSpace(query[i]) || i > start && query[i - 1] == '\\'))
                continue;
            if (i > start && Parse(query[start..i]) is { Needle.Length: > 0 } atom)
                words.Add(atom);
            start = i + 1;
        }
        atoms = words.ToArray();
        rankNames = atoms is [{ Kind: Mode.Fuzzy, Negative: false }] && query.IndexOfAny(['/', '\\']) < 0;
    }

    private static Atom Parse(string raw)
    {
        var negative = raw.StartsWith('!');
        if (negative || raw.StartsWith("\\!", StringComparison.Ordinal)) raw = raw[1..];
        var kind = Mode.Fuzzy;
        if (raw.StartsWith('^') || raw.StartsWith('\''))
        {
            kind = raw[0] == '^' ? Mode.Prefix : Mode.Contains;
            raw = raw[1..];
        }
        else if (raw.Length >= 2 && raw[0] == '\\' && raw[1] is '^' or '\'')
            raw = raw[1..];
        if (raw.EndsWith("\\$", StringComparison.Ordinal)) raw = raw[..^2] + "$";
        else if (raw.EndsWith('$'))
        {
            kind = kind == Mode.Fuzzy ? Mode.Suffix : Mode.Exact;
            raw = raw[..^1];
        }
        if (negative && kind == Mode.Fuzzy) kind = Mode.Contains;
        var word = Elements(raw.Replace("\\ ", " ", StringComparison.Ordinal));
        var normalize = true;
        for (var i = 0; i < word.Length; i++)
        {
            word[i] = CaseFold(word[i]);
            normalize &= Normalize(word[i]) == word[i];
        }
        return new Atom(word, normalize, kind, negative);
    }

    // Only positive fuzzy atoms can be narrowed this way. A new combining mark,
    // escaped operator or change to smart folding can invalidate a raw string prefix.
    internal bool Narrows(CodexFileSearchMatcher prior)
    {
        if (prior.atoms.Length == 0 || atoms.Length < prior.atoms.Length) return false;
        for (var i = 0; i < prior.atoms.Length; i++)
        {
            var before = prior.atoms[i];
            var after = atoms[i];
            if (before.Negative || after.Negative || before.Kind != Mode.Fuzzy || after.Kind != Mode.Fuzzy ||
                before.NormalizeHaystack != after.NormalizeHaystack ||
                !after.Needle.AsSpan().StartsWith(before.Needle)) return false;
        }
        return true;
    }

    internal sealed record Candidate(CodexFileSearchMatch Result, uint PathScore, int PathLength,
        int Sequence, uint[]? ExactDirectoryIndices);

    internal Candidate? Rank(string root, CodexFileSearchEntry entry, int sequence, CancellationToken ct)
    {
        var path = entry.Path;
        var name = Path.GetFileName(path);
        var text = Elements(path);
        var indices = new List<uint>();
        uint pathScore = 0;
        foreach (var atom in atoms)
        {
            var points = Score(text, atom, indices, 0, ct);
            if (atom.Negative)
            {
                if (points.HasValue) return null;
                continue;
            }
            if (!points.HasValue) return null;
            pathScore += points.Value;
        }
        var result = new CodexFileSearchMatch(root, path, entry.IsDirectory ? "directory" : "file", name,
            pathScore, indices.Distinct().Order().ToArray());
        uint[]? directory = null;
        if (rankNames)
        {
            var basename = Elements(name);
            var exact = basename.Length == atoms[0].Needle.Length;
            indices.Clear();
            if ((!entry.IsDirectory || exact) &&
                Score(basename, atoms[0], indices, text.Length - basename.Length, ct) is { } fileScore)
            {
                if (entry.IsDirectory) directory = indices.ToArray();
                else result = result with
                {
                    Score = (exact ? 3u : 1u) * NameBonus + fileScore,
                    Indices = indices.ToArray(),
                };
            }
        }
        return new(result, pathScore, text.Length, sequence, directory);
    }

    internal CodexFileSearchMatch? Match(string root, CodexFileSearchEntry entry, CancellationToken ct)
    {
        var candidate = Rank(root, entry, 0, ct);
        return candidate?.ExactDirectoryIndices is { } indices
            ? candidate.Result with { Score = candidate.PathScore + 2 * NameBonus, Indices = indices }
            : candidate?.Result;
    }

    // The matcher consumes one scalar per extended grapheme. Never compose the path:
    // e + combining acute and a precomposed accented letter have distinct smart-fold rules.
    private static Rune[] Elements(string value)
    {
        var starts = StringInfo.ParseCombiningCharacters(value);
        var elements = new Rune[starts.Length];
        for (var i = 0; i < starts.Length; i++)
            elements[i] = Rune.TryGetRuneAt(value, starts[i], out var rune) ? rune : Rune.ReplacementChar;
        return elements;
    }

    private static int Boundary(Rune[] text, int i)
    {
        var c = text[i];
        if (PathInternalSeparator(c)) return 0;
        if (!Rune.IsLetter(c) && !Rune.IsNumber(c)) return 8;
        if (i == 0 || PathInternalSeparator(text[i - 1])) return 9;
        var prior = text[i - 1];
        if (!Rune.IsLetter(prior) && !Rune.IsNumber(prior)) return 8;
        return Rune.IsLower(prior) && CaseFold(c) != c && !Rune.IsLower(c) || !Rune.IsNumber(prior) && Rune.IsNumber(c) ? 5 : 0;
    }

    private static bool PathInternalSeparator(Rune c) => c.Value == '/' || c.Value == Path.DirectorySeparatorChar;

    private uint? Contiguous(Rune[] text, Atom pattern, List<uint> indices, CancellationToken ct)
    {
        var needle = pattern.Needle;
        var left = 0;
        var right = text.Length;
        var prefix = pattern.Kind is Mode.Prefix or Mode.Exact;
        var suffix = pattern.Kind is Mode.Suffix or Mode.Exact;
        if (prefix && !Rune.IsWhiteSpace(needle[0]))
            while (left < right && Rune.IsWhiteSpace(text[left])) left++;
        if (suffix && !Rune.IsWhiteSpace(needle[^1]))
            while (right > left && Rune.IsWhiteSpace(text[right - 1])) right--;
        if (right - left < needle.Length || prefix && suffix && right - left != needle.Length)
            return null;
        var last = prefix ? left : right - needle.Length;
        var best = -1;
        var bestBonus = -1;
        for (var start = suffix ? last : left; start <= last; start++)
        {
            if ((start & 255) == 0) ct.ThrowIfCancellationRequested();
            if (haystack[start] != needle[0] ||
                !haystack.AsSpan(start, needle.Length).SequenceEqual(needle)) continue;
            if (pattern.Negative) return 0;
            var bonus = Boundary(text, start);
            if (bonus <= bestBonus) continue;
            bestBonus = bonus;
            best = start;
            if (bonus == 9) break;
        }
        if (best < 0) return null;
        indices.Add((uint)best);
        var score = 16 + 2 * bestBonus;
        for (var i = 1; i < needle.Length; i++)
        {
            var bonus = Boundary(text, best + i);
            if (bonus >= 8) bestBonus = Math.Max(bestBonus, bonus);
            score += 16 + Math.Max(4, Math.Max(bestBonus, bonus));
            indices.Add((uint)(best + i));
        }
        return (uint)score;
    }

    private uint Greedy(Rune[] text, Rune[] needle, int end, List<uint> indices, int offset, CancellationToken ct)
    {
        // Minimize the earliest complete subsequence in reverse. Then walk
        // forward again to recover Nucleo's leftmost highlights in that window.
        var start = end;
        for (var j = needle.Length - 1; j >= 0; j--)
        {
            ct.ThrowIfCancellationRequested();
            do { start--; } while (haystack[start] != needle[j]);
        }
        var streak = Boundary(text, start);
        var score = 16 + 2 * streak;
        indices.Add((uint)(offset + start));
        var next = 1;
        var gap = false;
        for (var i = start + 1; i < end && next < needle.Length; i++)
        {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            if (haystack[i] != needle[next])
            {
                score = Math.Max(0, score - (gap ? 1 : 3));
                gap = true;
                continue;
            }
            var bonus = Boundary(text, i);
            if (gap) streak = bonus;
            else
            {
                if (bonus >= 8) streak = Math.Max(streak, bonus);
                bonus = Math.Max(4, Math.Max(streak, bonus));
            }
            score += 16 + bonus;
            indices.Add((uint)(offset + i));
            next++;
            gap = false;
        }
        return (uint)score;
    }

    private uint? Score(Rune[] text, Atom pattern, List<uint> indices, int offset, CancellationToken ct)
    {
        var atom = pattern.Needle;
        var n = text.Length;
        if (atom.Length > n) return null;
        if (haystack.Length < n) haystack = new Rune[n];
        for (var i = 0; i < n; i++)
            haystack[i] = CaseFold(pattern.NormalizeHaystack ? Normalize(text[i]) : text[i]);
        if (pattern.Kind != Mode.Fuzzy)
            return Contiguous(text, pattern, indices, ct);
        // Bound the dynamic program by the first possible start and last
        // possible end. Reject impossible subsequences before allocating rows.
        var first = 0;
        while (first < n && haystack[first] != atom[0]) first++;
        if (n - first < atom.Length) return null;
        var greedyEnd = first;
        foreach (var character in atom)
        {
            while (greedyEnd < n && haystack[greedyEnd] != character) greedyEnd++;
            if (greedyEnd == n) return null;
            greedyEnd++;
        }
        while (n > greedyEnd && haystack[n - 1] != atom[^1]) n--;
        var width = n - first;
        if (width > 100 * 1024 / atom.Length)
            return Greedy(text, atom, greedyEnd, indices, offset, ct);
        if (previous.Length < n)
        {
            previous = new Cell[n];
            current = new Cell[n];
        }
        if (links.Length < width * atom.Length) links = new short[width * atom.Length];
        var end = -1;
        for (var row = 0; row < atom.Length; row++)
        {
            ct.ThrowIfCancellationRequested();
            var needle = atom[row];
            var gap = -1;
            var from = -1;
            end = -1;
            for (var i = first + row; i <= n - atom.Length + row; i++)
            {
                current[i] = default;
                if (row > 0 && i >= first + row + 1)
                {
                    if (gap >= 0) gap = Math.Max(0, gap - 1);
                    var prior = previous[i - 2].Score;
                    if (prior > 0 && Math.Max(0, prior - 3) > gap)
                    {
                        gap = Math.Max(0, prior - 3);
                        from = i - 2;
                    }
                }
                if (haystack[i] != needle) continue;
                var bonus = Boundary(text, i);
                if (row == 0) current[i] = new(16 + 2 * bonus, bonus);
                else
                {
                    var adjacent = previous[i - 1];
                    var streak = Math.Max(4, adjacent.Streak);
                    if (bonus >= 8) streak = Math.Max(streak, bonus);
                    var direct = adjacent.Score + Math.Max(streak, bonus);
                    if (adjacent.Score > 0 && direct > gap + bonus)
                    {
                        current[i] = new(16 + direct, streak);
                        links[row * width + i - first] = (short)(i - 1);
                    }
                    else if (from >= 0)
                    {
                        current[i] = new(16 + gap + bonus, bonus);
                        links[row * width + i - first] = (short)from;
                    }
                    else continue;
                }
                if (end < 0 || current[i].Score > current[end].Score ||
                    atom.Length > 1 && current[i].Score == current[end].Score) end = i;
            }
            if (end < 0) return null;
            (previous, current) = (current, previous);
        }
        var score = (uint)previous[end].Score;
        var start = indices.Count;
        for (var row = atom.Length - 1; row >= 0; row--)
        {
            indices.Add((uint)(offset + end));
            if (row != 0) end = links[row * width + end - first];
        }
        indices.Reverse(start, atom.Length);
        return score;
    }
}
