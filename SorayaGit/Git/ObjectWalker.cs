namespace SorayaGit.Git;

/// <summary>Works out which objects a client is missing.</summary>
public sealed class ObjectWalker(IGitStore store)
{
    /// <summary>All the commits reachable from the given ones, without going past <paramref name="shallow"/>.</summary>
    public HashSet<Oid> Reachable(IEnumerable<Oid> tips, IReadOnlySet<Oid>? shallow = null)
    {
        var seen = new HashSet<Oid>();
        var stack = new Stack<Oid>(tips);
        while (stack.TryPop(out var id))
        {
            if (!seen.Add(id)) continue;
            var commit = store.Commit(id);
            if (commit == null) { seen.Remove(id); continue; }
            if (shallow?.Contains(id) == true) continue;
            foreach (var parent in commit.Parents) stack.Push(parent);
        }
        return seen;
    }

    /// <summary>Commits within the given depth, and those at the border, whose parents are left out.</summary>
    public (HashSet<Oid> Inside, HashSet<Oid> Border) Depth(IEnumerable<Oid> tips, int depth)
    {
        var inside = new HashSet<Oid>();
        var border = new HashSet<Oid>();
        var level = tips.Distinct().ToList();
        for (var i = 1; level.Count > 0 && i <= depth; i++)
        {
            var next = new List<Oid>();
            foreach (var id in level)
            {
                if (!inside.Add(id) || store.Commit(id) is not { } commit) continue;
                if (i == depth && commit.Parents.Length > 0) border.Add(id);
                else next.AddRange(commit.Parents);
            }
            level = next;
        }
        // A border commit whose parents all came in through another path is not a border
        border.RemoveWhere(id => store.Commit(id)!.Parents.All(inside.Contains));
        return (inside, border);
    }

    /// <summary>Follows tags down to what they point to.</summary>
    public (Oid Id, GitType Type)? Peel(Oid id, List<Oid>? tags = null)
    {
        for (var i = 0; i < 50; i++)
        {
            if (store.Commit(id) != null) return (id, GitType.Commit);
            var item = store.Read(id);
            if (item == null) return null;
            if (item.Type != GitType.Tag) return (id, item.Type);
            tags?.Add(id);
            id = GitLinks.Tag(item.Data).Target;
        }
        return null;
    }

    public List<Oid> Missing(IReadOnlyCollection<Oid> wants, IReadOnlyCollection<Oid> haves,
        IReadOnlySet<Oid> clientShallow, IReadOnlySet<Oid> newShallow, bool includeTags)
    {
        var result = new List<Oid>();
        var seen = new HashSet<Oid>();
        var wantedCommits = new List<Oid>();
        var roots = new List<Oid>();

        void Add(Oid id) { if (seen.Add(id)) result.Add(id); }

        foreach (var want in wants)
        {
            var tags = new List<Oid>();
            var peeled = Peel(want, tags) ?? throw new GitProtocolException($"Missing object {want}");
            tags.ForEach(Add);
            if (peeled.Type == GitType.Commit) wantedCommits.Add(peeled.Id);
            else if (peeled.Type == GitType.Tree) roots.Add(peeled.Id);
            else Add(peeled.Id);
        }

        var haveCommits = Reachable(haves.Select(h => Peel(h)).Where(p => p?.Type == GitType.Commit).Select(p => p!.Value.Id), clientShallow);
        var commits = Reachable(wantedCommits, newShallow);
        commits.ExceptWith(haveCommits);

        foreach (var id in commits)
        {
            Add(id);
            roots.Add(store.Commit(id)!.Tree);
        }

        if (includeTags)
        {
            foreach (var reference in store.ReadRefs().Values.Where(r => r.Name.StartsWith("refs/tags/", StringComparison.Ordinal)))
            {
                var tags = new List<Oid>();
                if (Peel(reference.Id, tags) is { } peeled && commits.Contains(peeled.Id)) tags.ForEach(Add);
            }
        }

        // What the client certainly has: the content of the commits next to the ones being sent
        var known = commits.SelectMany(id => store.Commit(id)!.Parents).Where(haveCommits.Contains)
            .Concat(haves.Where(haveCommits.Contains)).Distinct();
        var unwanted = new HashSet<Oid>();
        WalkTrees(known.Select(id => store.Commit(id)!.Tree), unwanted, null);
        seen.UnionWith(unwanted);
        WalkTrees(roots, seen, result);
        return result;
    }

    /// <summary>Visits trees level by level, so that each level is one batch of reads.</summary>
    private void WalkTrees(IEnumerable<Oid> roots, HashSet<Oid> seen, List<Oid>? result)
    {
        var level = roots.Where(seen.Add).ToList();
        while (level.Count > 0)
        {
            result?.AddRange(level);
            var next = new List<Oid>();
            foreach (var batch in level.Chunk(1000))
            {
                var trees = store.ReadMany(batch);
                foreach (var id in batch)
                {
                    var tree = trees.GetValueOrDefault(id) ?? throw new GitProtocolException($"Missing object {id}");
                    foreach (var item in GitLinks.Tree(tree.Data))
                    {
                        if (item.IsSubmodule || !seen.Add(item.Id)) continue;
                        if (item.IsTree) next.Add(item.Id);
                        else result?.Add(item.Id);
                    }
                }
            }
            level = next;
        }
    }
}
