using System.Text;

namespace SorayaGit.Git;

public sealed record PushedRef(string Name, Oid Old, Oid New, bool IsForce);

/// <summary>Server side of push.</summary>
public sealed class ReceivePack(IGitStore store)
{
    private const string Capabilities = "report-status delete-refs side-band-64k quiet atomic ofs-delta object-format=sha1 agent=SorayaGit";

    public void Advertise(Stream output)
    {
        var lines = store.ReadRefs().Values.Where(r => r.Target == null && r.Name != "HEAD")
            .OrderBy(r => r.Name, StringComparer.Ordinal).Select(r => $"{r.Id} {r.Name}").ToList();
        if (lines.Count == 0) lines.Add($"{Oid.Zero} capabilities^{{}}");
        lines[0] += "\0" + Capabilities;
        foreach (var line in lines) PktLine.Write(output, line + "\n");
        PktLine.Flush(output);
    }

    /// <param name="authorize">
    /// Called when the objects are complete but not saved yet: returns the reason to refuse the push, or null.
    /// </param>
    /// <returns>The references that were changed.</returns>
    public IReadOnlyList<PushedRef> Serve(Stream input, Stream output, Func<Quarantine, IReadOnlyList<PushedRef>, string?> authorize)
    {
        var commands = new List<(Oid Old, Oid New, string Name)>();
        var capabilities = new HashSet<string>();
        while (PktLine.ReadText(input, out _) is { } line)
        {
            if (line.StartsWith("shallow ", StringComparison.Ordinal)) continue;
            var zero = line.IndexOf('\0');
            if (zero >= 0)
            {
                capabilities.UnionWith(line[(zero + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries));
                line = line[..zero];
            }
            if (line.Length < 83) throw new GitProtocolException("Invalid push command");
            commands.Add((Oid.Parse(line.AsSpan(0, 40)), Oid.Parse(line.AsSpan(41, 40)), line[82..]));
        }
        if (commands.Count == 0) return [];

        var sideBand = capabilities.Contains("side-band-64k");
        void Message(string text)
        {
            if (!sideBand) return;
            var band = new PktLine.SideBand(output, 2, 65520);
            band.Write(Encoding.UTF8.GetBytes(text + "\n"));
            band.Flush();
        }

        using var quarantine = new Quarantine();
        var results = new Dictionary<string, string?>();
        var accepted = new List<PushedRef>();
        var unpack = "ok";
        try
        {
            if (commands.Any(c => !c.New.IsZero))
            {
                PackReader.Read(input, quarantine, store.Read);
            }
            CheckComplete(quarantine, commands.Where(c => !c.New.IsZero).Select(c => c.New));
        }
        catch (GitProtocolException ex)
        {
            unpack = ex.Message;
        }

        var refs = store.ReadRefs();
        foreach (var (old, @new, name) in commands)
        {
            var problem = unpack != "ok" ? "unpacker error"
                : results.ContainsKey(name) ? "multiple updates for the same reference"
                : Problem(refs, commands, old, @new, name);
            results[name] = problem;
            if (problem == null) accepted.Add(new PushedRef(name, old, @new, IsForce(quarantine, old, @new)));
        }
        if (accepted.Count < commands.Count && capabilities.Contains("atomic")) Refuse("atomic push failed");

        if (accepted.Count > 0 && authorize(quarantine, accepted) is { } reason)
        {
            Message("*** " + reason);
            Refuse("pre-receive hook declined");
        }
        if (accepted.Count > 0)
        {
            try
            {
                store.Save(quarantine.All(), accepted.Select(a => new RefChange(a.Name, a.Old, a.New)).ToList());
            }
            catch (RefConflictException ex)
            {
                Refuse(ex.Message);
            }
        }

        void Refuse(string why)
        {
            foreach (var item in accepted) results[item.Name] = why;
            accepted.Clear();
        }

        if (capabilities.Contains("report-status"))
        {
            var report = new MemoryStream();
            PktLine.Write(report, $"unpack {unpack}\n");
            foreach (var command in commands)
                PktLine.Write(report, results[command.Name] is { } why ? $"ng {command.Name} {why}\n" : $"ok {command.Name}\n");
            PktLine.Flush(report);
            if (sideBand)
            {
                var band = new PktLine.SideBand(output, 1, 65520);
                band.Write(report.GetBuffer().AsSpan(0, (int)report.Length));
                band.Flush();
                PktLine.Flush(output);
            }
            else output.Write(report.GetBuffer().AsSpan(0, (int)report.Length));
        }
        output.Flush();
        return accepted;
    }

    private static string? Problem(IReadOnlyDictionary<string, GitRef> refs, List<(Oid Old, Oid New, string Name)> commands, Oid old, Oid @new, string name)
    {
        if (!GitStoreExtensions.IsValidRefName(name)) return "funny refname";
        var current = refs.TryGetValue(name, out var existing) ? existing.Id : Oid.Zero;
        if (current != old) return "fetch first";
        if (@new.IsZero)
            return old.IsZero ? "no such reference" : refs.GetValueOrDefault("HEAD")?.Target == name ? "deletion of the current branch prohibited" : null;

        // "a" and "a/b" cannot both exist
        if (!old.IsZero) return null;
        var others = refs.Keys.Except(commands.Where(c => c.New.IsZero).Select(c => c.Name))
            .Concat(commands.Where(c => !c.New.IsZero && c.Name != name).Select(c => c.Name));
        return others.Any(o => o.StartsWith(name + "/", StringComparison.Ordinal) || name.StartsWith(o + "/", StringComparison.Ordinal))
            ? "conflicts with an existing reference" : null;
    }

    private bool IsForce(Quarantine quarantine, Oid old, Oid @new)
    {
        if (old.IsZero || @new.IsZero) return false;
        // Walk the new commits until the old one shows up
        var seen = new HashSet<Oid>();
        var stack = new Stack<Oid>([@new]);
        while (stack.TryPop(out var id))
        {
            if (id == old) return false;
            if (!seen.Add(id)) continue;
            var commit = quarantine.Read(id) is { Type: GitType.Commit } item ? GitLinks.Commit(item.Data) : store.Commit(id);
            foreach (var parent in commit?.Parents ?? []) stack.Push(parent);
        }
        return true;
    }

    /// <summary>Every object must have everything it refers to, here or already saved.</summary>
    private void CheckComplete(Quarantine quarantine, IEnumerable<Oid> tips)
    {
        var missing = tips.Where(t => quarantine.Header(t) == null).ToHashSet();
        void Check()
        {
            var found = store.Existing(missing);
            foreach (var id in missing.Where(id => !found.Contains(id))) throw new GitProtocolException($"missing necessary object {id}");
            missing.Clear();
        }

        foreach (var id in quarantine.Ids)
        {
            if (quarantine.Header(id)!.Value.Type == GitType.Blob) continue;
            foreach (var link in GitLinks.All(quarantine.Read(id)!))
                if (quarantine.Header(link) == null) missing.Add(link);
            if (missing.Count > 20000) Check();
        }
        Check();
    }
}
