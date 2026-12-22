namespace SorayaGit.Git;

/// <summary>Finds which lines two versions of a file have in common.</summary>
public static class LineDiff
{
    private const int MaxEdits = 1000;

    /// <returns>For each new line, the index of the old line it comes from, or -1. Always increasing.</returns>
    public static int[] Match(IReadOnlyList<string> before, IReadOnlyList<string> after)
    {
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        int Id(string line) => ids.TryGetValue(line, out var id) ? id : ids[line] = ids.Count;
        var a = before.Select(Id).ToArray();
        var b = after.Select(Id).ToArray();
        var result = new int[b.Length];
        Array.Fill(result, -1);

        var work = new Stack<(int A0, int A1, int B0, int B1)>([(0, a.Length, 0, b.Length)]);
        while (work.TryPop(out var part))
        {
            var (a0, a1, b0, b1) = part;
            while (a0 < a1 && b0 < b1 && a[a0] == b[b0]) result[b0++] = a0++;
            while (a0 < a1 && b0 < b1 && a[a1 - 1] == b[b1 - 1]) result[--b1] = --a1;
            if (a0 == a1 || b0 == b1 || Myers(a, a0, a1, b, b0, b1, result)) continue;

            // Too different for an exact answer: split at the lines that appear only once on both sides
            var (lastA, lastB) = (a0, b0);
            foreach (var (x, y) in Anchors(a, a0, a1, b, b0, b1))
            {
                result[y] = x;
                work.Push((lastA, x, lastB, y));
                (lastA, lastB) = (x + 1, y + 1);
            }
            if (lastA > a0 || lastB > b0) work.Push((lastA, a1, lastB, b1));
        }
        return result;
    }

    /// <summary>The classic O(ND) algorithm; gives up beyond <see cref="MaxEdits"/> changes.</summary>
    private static bool Myers(int[] a, int a0, int a1, int[] b, int b0, int b1, int[] result)
    {
        int n = a1 - a0, m = b1 - b0;
        var limit = Math.Min(n + m, MaxEdits);
        var offset = limit + 1;
        var v = new int[2 * limit + 3];
        var trace = new List<int[]>();
        for (var d = 0; d <= limit; d++)
        {
            trace.Add(v[(offset - d - 1)..(offset + d + 2)]);
            for (var k = -d; k <= d; k += 2)
            {
                var x = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]) ? v[offset + k + 1] : v[offset + k - 1] + 1;
                var y = x - k;
                while (x < n && y < m && a[a0 + x] == b[b0 + y]) { x++; y++; }
                v[offset + k] = x;
                if (x < n || y < m) continue;

                for (; d >= 0; d--)
                {
                    var old = trace[d];
                    int At(int diagonal) => old[diagonal + d + 1];
                    k = x - y;
                    var previous = k == -d || (k != d && At(k - 1) < At(k + 1)) ? k + 1 : k - 1;
                    var previousX = d == 0 ? 0 : At(previous);
                    var previousY = d == 0 ? 0 : previousX - previous;
                    while (x > previousX && y > previousY) result[b0 + --y] = a0 + --x;
                    (x, y) = (previousX, previousY);
                }
                return true;
            }
        }
        return false;
    }

    private static List<(int A, int B)> Anchors(int[] a, int a0, int a1, int[] b, int b0, int b1)
    {
        var inA = Unique(a, a0, a1);
        var inB = Unique(b, b0, b1);
        var pairs = inB.Where(p => p.Value >= 0 && inA.GetValueOrDefault(p.Key, -1) >= 0)
            .Select(p => (A: inA[p.Key], B: p.Value)).OrderBy(p => p.B).ToList();

        // Longest increasing subsequence
        var tails = new List<int>();
        var previous = new int[pairs.Count];
        for (var i = 0; i < pairs.Count; i++)
        {
            int low = 0, high = tails.Count;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (pairs[tails[middle]].A < pairs[i].A) low = middle + 1; else high = middle;
            }
            previous[i] = low > 0 ? tails[low - 1] : -1;
            if (low == tails.Count) tails.Add(i); else tails[low] = i;
        }
        var result = new List<(int, int)>();
        for (var i = tails.Count > 0 ? tails[^1] : -1; i >= 0; i = previous[i]) result.Add(pairs[i]);
        result.Reverse();
        return result;

        static Dictionary<int, int> Unique(int[] items, int from, int to)
        {
            var found = new Dictionary<int, int>();
            for (var i = from; i < to; i++) found[items[i]] = found.ContainsKey(items[i]) ? -1 : i;
            return found;
        }
    }
}
