using System.Globalization;
using System.Text;

namespace tryAGI.Codex;

// Rust file-search snapshot ranking and Nucleo 4253de9 path-scoring constants.
// Reuse the two score rows and the predecessor matrix across one bounded enumeration.
internal sealed class CodexFileSearchMatcher
{
    internal const uint NameBonus = 65536;
    private readonly string[][] atoms;
    private readonly bool rankNames;
    private Cell[] previous = [];
    private Cell[] current = [];
    private short[] links = [];
    private readonly record struct Cell(int Score, int Streak);

    internal CodexFileSearchMatcher(string query)
    {
        var words = new List<string[]>();
        var word = new StringBuilder();
        for (var i = 0; i < query.Length; i++)
        {
            if (query[i] == '\\' && i + 1 < query.Length && query[i + 1] == ' ')
                word.Append(query[++i]);
            else if (!char.IsWhiteSpace(query[i])) word.Append(query[i]);
            else if (word.Length != 0)
            {
                words.Add(Elements(word.ToString()));
                word.Clear();
            }
        }
        if (word.Length != 0) words.Add(Elements(word.ToString()));
        atoms = words.ToArray();
        rankNames = atoms.Length == 1 && query.IndexOfAny(['/', '\\']) < 0;
    }

    internal CodexFileSearchMatch? Match(string root, CodexFileSearchEntry entry, CancellationToken ct)
    {
        var path = entry.Path;
        var name = Path.GetFileName(path);
        var text = Elements(path);
        var indices = new List<uint>();
        uint score = 0;
        if (rankNames)
        {
            var basename = Elements(name);
            var exact = basename.Length == atoms[0].Length;
            if (!entry.IsDirectory && Score(basename, atoms[0], indices, text.Length - basename.Length, ct) is { } fileScore)
                return new(root, path, "file", name, (exact ? 3u : 1u) * NameBonus + fileScore, indices.ToArray());
            if (entry.IsDirectory && exact && Score(basename, atoms[0], indices, 0, ct) is not null)
                score = 2 * NameBonus;
            indices.Clear();
        }
        foreach (var atom in atoms)
        {
            if (Score(text, atom, indices, 0, ct) is not { } points) return null;
            score += points;
        }
        return new(root, path, entry.IsDirectory ? "directory" : "file", name, score,
            indices.Distinct().Order().ToArray());
    }

    private static string[] Elements(string value)
    {
        var starts = StringInfo.ParseCombiningCharacters(value);
        var elements = new string[starts.Length];
        for (var i = 0; i < starts.Length; i++)
            elements[i] = value[starts[i]..(i + 1 < starts.Length ? starts[i + 1] : value.Length)].Normalize(NormalizationForm.FormC);
        return elements;
    }

    private static string Fold(string element)
    {
        if (element.Length != 1 || element[0] < 128 || !char.IsLetter(element[0])) return element;
        var decomposed = element.Normalize(NormalizationForm.FormD);
        return decomposed.Length > 1 && char.IsAsciiLetter(decomposed[0]) ? decomposed[..1] : element;
    }

    private static int Boundary(string[] text, int i)
    {
        var c = text[i][0];
        if (PathInternalSeparator(c)) return 0;
        if (!char.IsLetterOrDigit(c)) return 8;
        if (i == 0 || PathInternalSeparator(text[i - 1][0])) return 9;
        var prior = text[i - 1][0];
        if (!char.IsLetterOrDigit(prior)) return 8;
        return char.IsLower(prior) && char.IsUpper(c) || !char.IsDigit(prior) && char.IsDigit(c) ? 5 : 0;
    }

    private static bool PathInternalSeparator(char c) => c == '/' || c == Path.DirectorySeparatorChar;

    private uint? Score(string[] text, string[] atom, List<uint> indices, int offset, CancellationToken ct)
    {
        var n = text.Length;
        if (atom.Length > n) return null;
        if (previous.Length < n)
        {
            previous = new Cell[n];
            current = new Cell[n];
        }
        if (links.Length < n * atom.Length) links = new short[n * atom.Length];
        var normalize = !atom.Any(x => Fold(x) != x);
        var end = -1;
        for (var row = 0; row < atom.Length; row++)
        {
            ct.ThrowIfCancellationRequested();
            var gap = -1;
            var from = -1;
            end = -1;
            for (var i = row; i <= n - atom.Length + row; i++)
            {
                current[i] = default;
                if (row > 0 && i >= row + 1)
                {
                    if (gap >= 0) gap = Math.Max(0, gap - 1);
                    var prior = previous[i - 2].Score;
                    if (prior > 0 && Math.Max(0, prior - 3) > gap)
                    {
                        gap = Math.Max(0, prior - 3);
                        from = i - 2;
                    }
                }
                if (!string.Equals(normalize ? Fold(text[i]) : text[i], atom[row], StringComparison.OrdinalIgnoreCase)) continue;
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
                        links[row * n + i] = (short)(i - 1);
                    }
                    else if (from >= 0)
                    {
                        current[i] = new(16 + gap + bonus, bonus);
                        links[row * n + i] = (short)from;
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
            if (row != 0) end = links[row * n + end];
        }
        indices.Reverse(start, atom.Length);
        return score;
    }
}
