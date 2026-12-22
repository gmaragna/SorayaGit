using LibGit2Sharp;

namespace SorayaGit.Git;

/// <summary>
/// A LibGit2Sharp repository whose content lives in SQL Server. libgit2 has no pluggable storage for
/// references, so they are lent to it in a tiny temporary folder (names and ids only, never content)
/// and what it changes there is saved back to the database.
/// </summary>
internal sealed class SqlRepository : IRepository
{
    private readonly SqlOdbBackend _backend;
    private readonly string _folder;
    private readonly Repository _inner;
    private readonly Action<SqlRepository> _closed;
    private readonly Lock _lock = new();
    private Dictionary<string, GitRef> _saved;
    private bool _disposed;

    public SqlRepository(SqlGitStore store, Quarantine? quarantine, Action<SqlRepository> closed)
    {
        _closed = closed;
        _folder = Path.Combine(Path.GetTempPath(), $"{GitStorage.TempPrefix}{Guid.NewGuid():N}");
        _saved = new Dictionary<string, GitRef>(store.ReadRefs(), StringComparer.Ordinal);
        try
        {
            WriteFolder(_folder, _saved.Values);
            _inner = new Repository(_folder);
            _backend = new SqlOdbBackend(store, quarantine);
            _inner.ObjectDatabase.AddBackend(_backend, 10);
        }
        catch
        {
            _inner?.Dispose();
            GitStorage.DeleteFolder(_folder);
            throw;
        }
    }

    /// <summary>Creates the minimum that git accepts as a bare repository.</summary>
    internal static void WriteFolder(string folder, IEnumerable<GitRef> refs)
    {
        Directory.CreateDirectory(Path.Combine(folder, "objects", "pack"));
        Directory.CreateDirectory(Path.Combine(folder, "refs", "heads"));
        Directory.CreateDirectory(Path.Combine(folder, "refs", "tags"));
        File.WriteAllText(Path.Combine(folder, "config"), "[core]\n\trepositoryformatversion = 0\n\tbare = true\n");
        var head = "ref: refs/heads/main\n";
        using (var packed = new StreamWriter(Path.Combine(folder, "packed-refs")) { NewLine = "\n" })
        {
            packed.WriteLine("# pack-refs with: sorted ");
            foreach (var reference in refs.OrderBy(r => r.Name, StringComparer.Ordinal))
            {
                if (reference.Name == "HEAD") head = Text(reference) + "\n";
                else if (reference.Target == null) packed.WriteLine($"{reference.Id} {reference.Name}");
                else
                {
                    var file = Path.Combine(folder, reference.Name.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllText(file, Text(reference) + "\n");
                }
            }
        }
        File.WriteAllText(Path.Combine(folder, "HEAD"), head);

        static string Text(GitRef reference) => reference.Target == null ? reference.Id.ToString() : $"ref: {reference.Target}";
    }

    internal static Dictionary<string, GitRef> ReadFolder(string folder)
    {
        var refs = new Dictionary<string, GitRef>(StringComparer.Ordinal);
        var packed = Path.Combine(folder, "packed-refs");
        if (File.Exists(packed))
            foreach (var line in File.ReadLines(packed))
                if (line.Length > 41 && line[0] is not ('#' or '^'))
                    refs[line[41..]] = new GitRef(line[41..], Oid.Parse(line.AsSpan(0, 40)));

        var root = Path.Combine(folder, "refs");
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Append(Path.Combine(folder, "HEAD")))
        {
            if (file.EndsWith(".lock", StringComparison.Ordinal)) continue;
            var name = Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/');
            var text = File.ReadAllText(file).Trim();
            if (text.StartsWith("ref: ", StringComparison.Ordinal)) refs[name] = new GitRef(name, Oid.Zero, text[5..].Trim());
            else if (Oid.TryParse(text, out var id)) refs[name] = new GitRef(name, id);
        }
        return refs;
    }

    internal static List<RefChange> Changes(IReadOnlyDictionary<string, GitRef> before, IReadOnlyDictionary<string, GitRef> after)
    {
        var changes = new List<RefChange>();
        foreach (var name in before.Keys.Union(after.Keys))
        {
            var old = before.GetValueOrDefault(name);
            var now = after.GetValueOrDefault(name);
            if (old != now) changes.Add(new RefChange(name, old?.Id ?? Oid.Zero, now?.Id ?? Oid.Zero, old?.Target, now?.Target));
        }
        return changes;
    }

    /// <summary>Saves what changed so far, so that whoever opens the repository next can see it.</summary>
    public void Sync()
    {
        lock (_lock)
        {
            if (_disposed) return;
            var now = ReadFolder(_folder);
            _backend.Save(Changes(_saved, now));
            _saved = now;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            try
            {
                Sync();
            }
            finally
            {
                _disposed = true;
                _closed(this);
                _inner.Dispose();
                GitStorage.DeleteFolder(_folder);
            }
        }
    }

    public Branch Head => _inner.Head;
    public Configuration Config => _inner.Config;
    public LibGit2Sharp.Index Index => _inner.Index;
    public ReferenceCollection Refs => _inner.Refs;
    public IQueryableCommitLog Commits => _inner.Commits;
    public BranchCollection Branches => _inner.Branches;
    public TagCollection Tags => _inner.Tags;
    public RepositoryInformation Info => _inner.Info;
    public Diff Diff => _inner.Diff;
    public ObjectDatabase ObjectDatabase => _inner.ObjectDatabase;
    public NoteCollection Notes => _inner.Notes;
    public SubmoduleCollection Submodules => _inner.Submodules;
    public WorktreeCollection Worktrees => _inner.Worktrees;
    public Rebase Rebase => _inner.Rebase;
    public Ignore Ignore => _inner.Ignore;
    public Network Network => _inner.Network;
    public StashCollection Stashes => _inner.Stashes;
    public void Checkout(Tree tree, IEnumerable<string> paths, CheckoutOptions opts) => _inner.Checkout(tree, paths, opts);
    public void CheckoutPaths(string committishOrBranchSpec, IEnumerable<string> paths, CheckoutOptions checkoutOptions) => _inner.CheckoutPaths(committishOrBranchSpec, paths, checkoutOptions);
    public GitObject Lookup(ObjectId id) => _inner.Lookup(id);
    public GitObject Lookup(string objectish) => _inner.Lookup(objectish);
    public GitObject Lookup(ObjectId id, ObjectType type) => _inner.Lookup(id, type);
    public GitObject Lookup(string objectish, ObjectType type) => _inner.Lookup(objectish, type);
    public Commit Commit(string message, Signature author, Signature committer, CommitOptions options) => _inner.Commit(message, author, committer, options);
    public void Reset(ResetMode resetMode, Commit commit) => _inner.Reset(resetMode, commit);
    public void Reset(ResetMode resetMode, Commit commit, CheckoutOptions options) => _inner.Reset(resetMode, commit, options);
    public void RemoveUntrackedFiles() => _inner.RemoveUntrackedFiles();
    public RevertResult Revert(Commit commit, Signature reverter, RevertOptions options) => _inner.Revert(commit, reverter, options);
    public MergeResult Merge(Commit commit, Signature merger, MergeOptions options) => _inner.Merge(commit, merger, options);
    public MergeResult Merge(Branch branch, Signature merger, MergeOptions options) => _inner.Merge(branch, merger, options);
    public MergeResult Merge(string committish, Signature merger, MergeOptions options) => _inner.Merge(committish, merger, options);
    public MergeResult MergeFetchedRefs(Signature merger, MergeOptions options) => _inner.MergeFetchedRefs(merger, options);
    public CherryPickResult CherryPick(Commit commit, Signature committer, CherryPickOptions options) => _inner.CherryPick(commit, committer, options);
    public BlameHunkCollection Blame(string path, BlameOptions options) => _inner.Blame(path, options);
    public FileStatus RetrieveStatus(string filePath) => _inner.RetrieveStatus(filePath);
    public RepositoryStatus RetrieveStatus(StatusOptions options) => _inner.RetrieveStatus(options);
    public string Describe(Commit commit, DescribeOptions options) => _inner.Describe(commit, options);
    public void RevParse(string revision, out Reference reference, out GitObject obj) => _inner.RevParse(revision, out reference, out obj);
}
