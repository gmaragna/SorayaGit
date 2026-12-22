using System.Text;

namespace SorayaGit.Git;

/// <summary>
/// A line of code, from the commit where it appears to the one where it goes away. Commits are numbered
/// along the main branch. <see cref="WrittenIn"/> is the commit that really wrote the line: it differs
/// from the one where it appears when a branch was merged or the file was renamed.
/// </summary>
public sealed class CodeLine
{
    public required long Id { get; init; }
    public required int FileId { get; init; }
    /// <summary>Gives the order of the lines that exist at the same time; it is not the line number.</summary>
    public required long SortKey { get; set; }
    /// <summary>The commit that added the line.</summary>
    public required int CorrelationId { get; init; }
    public required Oid WrittenIn { get; init; }
    /// <summary>The commit that removed the line; null while the line is there.</summary>
    public int? CancelCorrelationId { get; set; }
    /// <summary>Null when the line is already saved.</summary>
    public string? Text { get; set; }
}

public sealed record LineBatch(
    int FirstNumber, IReadOnlyList<Oid> Commits, IReadOnlyList<(int Id, string Path)> Files,
    IReadOnlyList<CodeLine> Added, IReadOnlyList<CodeLine> Changed);

public interface ILineStore
{
    /// <summary>Indexed commits, oldest first: the first has number 1.</summary>
    IReadOnlyList<Oid> Commits();
    Dictionary<string, int> Files();
    long LastLineId();
    /// <summary>Lines of a file, without text, in order. Dead ones only on request.</summary>
    List<CodeLine> Lines(int fileId, bool includeDead);
    void Save(LineBatch batch);
    /// <summary>Forgets everything that happened after the given commit number.</summary>
    void Rollback(int number);
}

/// <summary>Keeps the history of every line of the main branch, following first parents only.</summary>
public sealed class LineIndexer(IGitStore git, ILineStore lines)
{
    private const long Gap = 1 << 20;
    private const int MaxFileSize = 1 << 20, MaxPath = 800;
    public const int MaxLineLength = 4000;
    private const int BatchLines = 100_000, BatchCommits = 1000;

    private Dictionary<string, int> _files = [];
    private readonly Dictionary<int, FileState> _states = [];
    private readonly List<(int, string)> _newFiles = [];
    private readonly List<Oid> _newCommits = [];
    private readonly Dictionary<Oid, Dictionary<string, TreeItem>> _trees = [];
    private int _added;
    private long _lastId;
    private Oid _commit;
    private HashSet<Oid>? _merged; // commits that the current merge brings in

    private sealed class FileState
    {
        public required List<CodeLine> Live;
        public readonly List<CodeLine> Added = [];
        public readonly HashSet<CodeLine> Changed = [];
    }

    private sealed record Change(string Path, Oid Old, Oid New);

    /// <returns>How many commits were added to the index.</returns>
    public int Update(CancellationToken cancellationToken = default)
    {
        var indexed = lines.Commits();
        var numbers = new Dictionary<Oid, int>();
        for (var i = 0; i < indexed.Count; i++) numbers[indexed[i]] = i + 1;

        // From the tip back to the last commit already indexed
        var pending = new Stack<Oid>();
        var start = 0;
        for (var next = git.ReadRefs().ResolveHead(); next is { } id; )
        {
            if (numbers.TryGetValue(id, out start)) break;
            pending.Push(id);
            var commit = git.Commit(id) ?? throw new GitProtocolException($"Missing commit {id}");
            next = commit.Parents.Length > 0 ? commit.Parents[0] : null;
        }
        if (pending.Count == 0 && start == indexed.Count) return 0;
        if (start < indexed.Count) lines.Rollback(start); // the branch was rewritten

        _files = lines.Files();
        _lastId = lines.LastLineId();
        var tree = start > 0 ? git.Commit(indexed[start - 1])!.Tree : (Oid?)null;
        var number = start;
        var first = start + 1;
        var total = pending.Count;
        while (pending.TryPop(out var id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            number++;
            var newTree = git.Commit(id)!.Tree;
            _commit = id;
            _merged = null;
            var changes = new List<Change>();
            Compare(tree, newTree, "", changes);
            Apply(changes, number);
            tree = newTree;
            _newCommits.Add(id);
            if (_added >= BatchLines || _newCommits.Count >= BatchCommits || pending.Count == 0)
            {
                Flush(first);
                first = number + 1;
            }
        }
        return total;
    }

    private void Flush(int first)
    {
        lines.Save(new LineBatch(first, [.. _newCommits], [.. _newFiles],
            [.. _states.Values.SelectMany(s => s.Added)], [.. _states.Values.SelectMany(s => s.Changed)]));
        _newCommits.Clear();
        _newFiles.Clear();
        _added = 0;
        _trees.Clear();
        foreach (var state in _states.Values)
        {
            foreach (var line in state.Added) line.Text = null;
            state.Added.Clear();
            state.Changed.Clear();
        }
        if (_states.Values.Sum(s => (long)s.Live.Count) > 1_000_000) _states.Clear();
    }

    private void Compare(Oid? before, Oid? after, string folder, List<Change> changes)
    {
        if (before == after) return;
        var old = Entries(before);
        foreach (var (name, item) in Entries(after))
        {
            old.Remove(name, out var was);
            if (was.Id == item.Id && was.IsTree == item.IsTree) continue;
            if (was.IsTree || item.IsTree) Compare(was.IsTree ? was.Id : null, item.IsTree ? item.Id : null, $"{folder}{name}/", changes);
            if (!was.IsTree || !item.IsTree) Add(name, was.IsTree ? default : was, item.IsTree ? default : item);
        }
        foreach (var (name, item) in old)
        {
            if (item.IsTree) Compare(item.Id, null, $"{folder}{name}/", changes);
            else Add(name, item, default);
        }

        void Add(string name, TreeItem was, TreeItem now)
        {
            var from = was.IsSubmodule ? Oid.Zero : was.Id;
            var to = now.IsSubmodule ? Oid.Zero : now.Id;
            if (from != to) changes.Add(new Change(folder + name, from, to));
        }
    }

    private Dictionary<string, TreeItem> Entries(Oid? tree)
    {
        if (tree is not { } id) return [];
        return new Dictionary<string, TreeItem>(Folder(id));
    }

    private Dictionary<string, TreeItem> Folder(Oid id)
    {
        if (_trees.TryGetValue(id, out var known)) return known;
        var data = git.Read(id)?.Data ?? throw new GitProtocolException($"Missing object {id}");
        var result = new Dictionary<string, TreeItem>(StringComparer.Ordinal);
        foreach (var item in GitLinks.Tree(data)) result[Encoding.UTF8.GetString(data, item.NameStart, item.NameLength)] = item;
        if (_trees.Count > 50_000) _trees.Clear();
        return _trees[id] = result;
    }

    private void Apply(List<Change> changes, int number)
    {
        changes.RemoveAll(c => c.Path.Length > MaxPath);
        var origins = Renames(changes);

        // The new file is written first, while the lines of the old one are still there to be copied
        foreach (var (target, source) in origins)
            Rewrite(target.Path, [], ReadText(target.New)!, number, (Live(source.Path), ReadText(source.Old)!));
        foreach (var change in changes.Where(c => !origins.ContainsKey(c)))
        {
            var before = ReadText(change.Old);
            var after = ReadText(change.New);
            if (before == null && after == null) continue;
            Rewrite(change.Path, before ?? [], after ?? [], number, null);
        }
    }

    private List<CodeLine> Live(string path) => _files.TryGetValue(path, out var id) ? State(id).Live : [];

    private FileState State(int id)
    {
        if (!_states.TryGetValue(id, out var state)) _states[id] = state = new FileState { Live = lines.Lines(id, includeDead: false) };
        return state;
    }

    /// <summary>Pairs files that disappear with files that appear: same content, or same name and at least half the lines.</summary>
    private Dictionary<Change, Change> Renames(List<Change> changes)
    {
        var result = new Dictionary<Change, Change>();
        var removed = changes.Where(c => c.New.IsZero && ReadText(c.Old) is { Length: > 0 }).ToList();
        if (removed.Count == 0) return result;
        var added = changes.Where(c => c.Old.IsZero && ReadText(c.New) is { Length: > 0 }).ToList();

        var byContent = removed.GroupBy(c => c.Old).ToDictionary(g => g.Key, g => new Queue<Change>(g));
        foreach (var file in added)
            if (byContent.TryGetValue(file.New, out var same) && same.TryDequeue(out var source)) result[file] = source;

        var used = result.Values.ToHashSet();
        var byName = removed.Where(c => !used.Contains(c)).ToLookup(c => Path.GetFileName(c.Path));
        foreach (var file in added.Where(f => !result.ContainsKey(f)))
        {
            var text = ReadText(file.New)!;
            Change? best = null;
            var bestScore = 0.5;
            foreach (var candidate in byName[Path.GetFileName(file.Path)].Where(c => !used.Contains(c)).Take(20))
            {
                var old = ReadText(candidate.Old)!;
                var score = (double)LineDiff.Match(old, text).Count(m => m >= 0) / Math.Max(old.Length, text.Length);
                if (score >= bestScore) (best, bestScore) = (candidate, score);
            }
            if (best == null) continue;
            result[file] = best;
            used.Add(best);
        }
        return result;
    }

    private void Rewrite(string path, string[] before, string[] after, int number, (List<CodeLine> Lines, string[] Text)? origin)
    {
        if (!_files.TryGetValue(path, out var fileId))
        {
            fileId = _files.Count == 0 ? 1 : _files.Values.Max() + 1;
            _files[path] = fileId;
            _newFiles.Add((fileId, path));
        }
        var state = State(fileId);
        if (state.Live.Count != before.Length)
            throw new InvalidOperationException($"Line index out of step on '{path}': {state.Live.Count} lines instead of {before.Length}");

        var match = LineDiff.Match(before, after);
        var copied = origin is { } o && o.Lines.Count == o.Text.Length ? LineDiff.Match(o.Text, after) : null;
        var kept = match.Where(m => m >= 0).ToHashSet();
        for (var i = 0; i < before.Length; i++)
        {
            if (kept.Contains(i)) continue;
            state.Live[i].CancelCorrelationId = number;
            if (state.Live[i].Text == null) state.Changed.Add(state.Live[i]);
        }

        var writers = git.Commit(_commit)!.Parents.Length > 1 ? Writers(path, after, match) : null;
        var result = new List<CodeLine>(after.Length);
        for (var i = 0; i < after.Length;)
        {
            if (match[i] >= 0) { result.Add(state.Live[match[i++]]); continue; }
            var end = i;
            while (end < after.Length && match[end] < 0) end++;
            var count = end - i;
            var next = end < after.Length ? state.Live[match[end]] : null;
            if (result.Count > 0 && next != null && next.SortKey - result[^1].SortKey <= count) Renumber(fileId, state);
            var (from, step) = (result.Count > 0, next != null) switch
            {
                (true, true) => (result[^1].SortKey, (next!.SortKey - result[^1].SortKey) / (count + 1)),
                (true, false) => (result[^1].SortKey, Gap),
                (false, true) => (next!.SortKey - Gap * (count + 1), Gap),
                _ => (0L, Gap)
            };
            for (var j = 1; i < end; i++, j++)
            {
                var text = after[i];
                var line = new CodeLine
                {
                    Id = ++_lastId, FileId = fileId, SortKey = from + step * j, CorrelationId = number,
                    WrittenIn = copied is { } c && c[i] >= 0 ? origin!.Value.Lines[c[i]].WrittenIn : writers?[i] ?? _commit,
                    Text = text.Length > MaxLineLength ? text[..MaxLineLength] : text
                };
                state.Added.Add(line);
                result.Add(line);
                _added++;
            }
        }
        state.Live = result;
    }

    /// <summary>Who wrote the lines that a merge adds, looked for in the merged branches like git blame does.</summary>
    private Oid?[] Writers(string path, string[] text, int[] match)
    {
        var writers = new Oid?[text.Length];
        var parents = git.Commit(_commit)!.Parents;
        if (_merged == null)
        {
            var walker = new ObjectWalker(git);
            _merged = walker.Reachable(parents.Skip(1));
            _merged.ExceptWith(walker.Reachable([parents[0]]));
        }

        // Each step: a commit, its version of the file, and which of its lines are still to be explained
        var work = new Queue<(Oid Commit, Oid Blob, Dictionary<int, int> Lines)>();
        var left = Enumerable.Range(0, text.Length).Where(i => match[i] < 0).ToDictionary(i => i, i => i);
        foreach (var parent in parents.Skip(1)) Pass(parent, Oid.Zero, text, left);

        while (work.TryDequeue(out var step))
        {
            var lines = ReadText(step.Blob)!;
            foreach (var parent in git.Commit(step.Commit)!.Parents) Pass(parent, step.Blob, lines, step.Lines);
            foreach (var target in step.Lines.Values) writers[target] = step.Commit;
        }
        return writers;

        // Moves to the parent the lines that were already there, removing them from "pending"
        void Pass(Oid parent, Oid blob, string[] current, Dictionary<int, int> pending)
        {
            if (pending.Count == 0 || !_merged.Contains(parent)) return;
            var old = Find(git.Commit(parent)!.Tree, path);
            if (old == blob && !old.IsZero)
            {
                work.Enqueue((parent, old, new Dictionary<int, int>(pending)));
                pending.Clear();
                return;
            }
            if (ReadText(old) is not { } before) return;
            var same = LineDiff.Match(before, current);
            var passed = new Dictionary<int, int>();
            foreach (var (index, target) in pending.Where(p => same[p.Key] >= 0).ToList())
            {
                passed[same[index]] = target;
                pending.Remove(index);
            }
            if (passed.Count > 0) work.Enqueue((parent, old, passed));
        }
    }

    private Oid Find(Oid tree, string path)
    {
        var parts = path.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            if (!Folder(tree).TryGetValue(parts[i], out var item) || item.IsTree != i < parts.Length - 1 || item.IsSubmodule) return Oid.Zero;
            tree = item.Id;
        }
        return tree;
    }

    /// <summary>Makes room between the lines. The dead ones move too, or older versions would get mixed up.</summary>
    private void Renumber(int fileId, FileState state)
    {
        var known = state.Live.Concat(state.Added).Concat(state.Changed).DistinctBy(l => l.Id).ToDictionary(l => l.Id);
        foreach (var line in lines.Lines(fileId, includeDead: true)) known.TryAdd(line.Id, line);
        var key = 0L;
        foreach (var line in known.Values.OrderBy(l => l.SortKey).ThenBy(l => l.Id).ToList())
        {
            line.SortKey = key += Gap;
            if (line.Text == null) state.Changed.Add(line);
        }
    }

    /// <summary>The lines of a text file, without line endings; null for what is not text or is too large.</summary>
    private string[]? ReadText(Oid id)
    {
        if (id.IsZero || git.ReadHeader(id) is not { Type: GitType.Blob, Size: <= MaxFileSize }) return null;
        var data = git.Read(id)!.Data;
        if (data.AsSpan(0, Math.Min(data.Length, 8000)).Contains((byte)0)) return null;
        return SplitLines(data);
    }

    public static string[] SplitLines(byte[] data)
    {
        if (data.Length == 0) return [];
        var text = Encoding.UTF8.GetString(data);
        if (text.EndsWith('\n')) text = text[..^1];
        return [.. text.Split('\n').Select(l => l.EndsWith('\r') ? l[..^1] : l)];
    }
}
