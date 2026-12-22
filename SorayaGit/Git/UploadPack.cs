using System.Text;

namespace SorayaGit.Git;

/// <summary>Server side of clone and fetch (protocol version 0).</summary>
public sealed class UploadPack(IGitStore store)
{
    private const string Capabilities =
        "multi_ack multi_ack_detailed no-done side-band side-band-64k shallow no-progress include-tag ofs-delta thin-pack " +
        "allow-tip-sha1-in-want allow-reachable-sha1-in-want object-format=sha1 agent=SorayaGit";

    private readonly ObjectWalker _walker = new(store);

    public void Advertise(Stream output)
    {
        var refs = store.ReadRefs();
        var lines = new List<string>();
        var symref = "";
        if (refs.ResolveHead() is { } head)
        {
            lines.Add($"{head} HEAD");
            if (refs["HEAD"].Target is { } target) symref = $" symref=HEAD:{target}";
        }
        foreach (var reference in refs.Values.Where(r => r.Target == null && r.Name != "HEAD").OrderBy(r => r.Name, StringComparer.Ordinal))
        {
            lines.Add($"{reference.Id} {reference.Name}");
            if (reference.Name.StartsWith("refs/tags/", StringComparison.Ordinal)
                && _walker.Peel(reference.Id) is { } peeled && peeled.Id != reference.Id)
                lines.Add($"{peeled.Id} {reference.Name}^{{}}");
        }
        if (lines.Count == 0) lines.Add($"{Oid.Zero} capabilities^{{}}");
        lines[0] += "\0" + Capabilities + symref;
        foreach (var line in lines) PktLine.Write(output, line + "\n");
        PktLine.Flush(output);
    }

    /// <param name="stateless">True over HTTP, where each round is a separate request.</param>
    /// <returns>True when a pack was sent.</returns>
    public bool Serve(Stream input, Stream output, bool stateless)
    {
        var wants = new List<Oid>();
        var clientShallow = new HashSet<Oid>();
        var capabilities = new HashSet<string>();
        var depth = 0;

        while (PktLine.ReadText(input, out var end) is { } line)
        {
            if (line.StartsWith("want ", StringComparison.Ordinal))
            {
                if (wants.Count == 0 && line.Length > 45) capabilities.UnionWith(line[45..].Split(' ', StringSplitOptions.RemoveEmptyEntries));
                wants.Add(Oid.Parse(line.AsSpan(5, 40)));
            }
            else if (line.StartsWith("shallow ", StringComparison.Ordinal)) clientShallow.Add(Oid.Parse(line.AsSpan(8)));
            else if (line.StartsWith("deepen ", StringComparison.Ordinal) && int.TryParse(line.AsSpan(7), out depth) && depth > 0) { }
            else throw new GitProtocolException($"Unsupported request '{line}'");
        }
        if (wants.Count == 0) return false;
        CheckWants(wants);

        var newShallow = clientShallow;
        if (depth > 0)
        {
            var tips = wants.Select(w => _walker.Peel(w)).Where(p => p?.Type == GitType.Commit).Select(p => p!.Value.Id);
            var (inside, border) = _walker.Depth(tips, depth);
            foreach (var id in border.Except(clientShallow)) PktLine.Write(output, $"shallow {id}\n");
            foreach (var id in clientShallow.Where(id => inside.Contains(id) && !border.Contains(id))) PktLine.Write(output, $"unshallow {id}\n");
            PktLine.Flush(output);
            newShallow = [.. border, .. clientShallow.Where(id => !inside.Contains(id))];
        }

        if (!Negotiate(input, output, stateless, wants, capabilities, out var common)) return false;

        var ids = _walker.Missing(wants, common, clientShallow, newShallow, capabilities.Contains("include-tag"));
        var maxPacket = capabilities.Contains("side-band-64k") ? 65520 : capabilities.Contains("side-band") ? 1000 : 0;
        if (maxPacket == 0)
        {
            PackWriter.Write(output, store, ids);
            output.Flush();
            return true;
        }
        if (!capabilities.Contains("no-progress"))
        {
            var messages = new PktLine.SideBand(output, 2, maxPacket);
            messages.Write(Encoding.UTF8.GetBytes($"SorayaGit: {ids.Count} objects\n"));
            messages.Flush();
        }
        var data = new PktLine.SideBand(output, 1, maxPacket);
        PackWriter.Write(data, store, ids);
        data.Flush();
        PktLine.Flush(output);
        return true;
    }

    /// <summary>Only what a branch or a tag can reach may be asked for.</summary>
    private void CheckWants(List<Oid> wants)
    {
        var tips = store.ReadRefs().Values.Where(r => r.Target == null).Select(r => r.Id).ToHashSet();
        var others = wants.Where(w => !tips.Contains(w)).ToList();
        if (others.Count == 0) return;
        var reachable = _walker.Reachable(tips.Select(t => _walker.Peel(t)).Where(p => p?.Type == GitType.Commit).Select(p => p!.Value.Id));
        var refused = others.FirstOrDefault(w => !reachable.Contains(w) && !tips.Any(t => _walker.Peel(t)?.Id == w));
        if (!refused.IsZero) throw new GitProtocolException($"upload-pack: not our ref {refused}");
    }

    /// <summary>Same exchange as git's own upload-pack: finds commits both sides have.</summary>
    private bool Negotiate(Stream input, Stream output, bool stateless, List<Oid> wants, HashSet<string> capabilities, out List<Oid> common)
    {
        common = [];
        var detailed = capabilities.Contains("multi_ack_detailed");
        var multi = detailed || capabilities.Contains("multi_ack");
        var noDone = capabilities.Contains("no-done");
        var last = Oid.Zero;
        bool gotCommon = false, gotOther = false, sentReady = false;
        var known = new HashSet<Oid>();
        var checkedAt = -1;
        var enough = false;
        List<HashSet<Oid>>? histories = null;

        bool Enough()
        {
            if (known.Count == 0) return false;
            if (checkedAt == known.Count) return enough;
            checkedAt = known.Count;
            histories ??= wants.Select(w => _walker.Peel(w)).Where(p => p?.Type == GitType.Commit)
                .Select(p => _walker.Reachable([p!.Value.Id])).ToList();
            return enough = histories.All(h => h.Overlaps(known));
        }

        while (true)
        {
            var line = PktLine.ReadText(input, out var end);
            if (line == null)
            {
                if (end) return false;
                if (detailed && gotCommon && !gotOther && Enough())
                {
                    sentReady = true;
                    PktLine.Write(output, $"ACK {last} ready\n");
                }
                if (known.Count == 0 || multi) PktLine.Write(output, "NAK\n");
                if (noDone && sentReady)
                {
                    PktLine.Write(output, $"ACK {last}\n");
                    return true;
                }
                output.Flush();
                if (stateless) return false;
                gotCommon = gotOther = false;
                continue;
            }

            if (line.StartsWith("have ", StringComparison.Ordinal))
            {
                var id = Oid.Parse(line.AsSpan(5));
                if (store.Commit(id) == null)
                {
                    gotOther = true;
                    if (!multi || !Enough()) continue;
                    sentReady |= detailed;
                    PktLine.Write(output, $"ACK {id} {(detailed ? "ready" : "continue")}\n");
                    continue;
                }
                gotCommon = true;
                last = id;
                if (known.Add(id)) common.Add(id);
                if (multi) PktLine.Write(output, $"ACK {id} {(detailed ? "common" : "continue")}\n");
                else if (known.Count == 1) PktLine.Write(output, $"ACK {id}\n");
            }
            else if (line == "done")
            {
                if (known.Count == 0) PktLine.Write(output, "NAK\n");
                else if (multi) PktLine.Write(output, $"ACK {last}\n");
                return true;
            }
            else throw new GitProtocolException($"Unexpected line '{line}'");
        }
    }
}
