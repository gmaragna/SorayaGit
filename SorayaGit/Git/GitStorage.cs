using System.Diagnostics;
using LibGit2Sharp;

namespace SorayaGit.Git;

/// <summary>
/// The only door to the repositories. They are still named with the path they would have on disk;
/// with SQL Server the last part of that path, without ".git", is the name of the repository.
/// </summary>
public static class GitStorage
{
    internal const string TempPrefix = "sorayagit-";
    private static readonly AsyncLocal<(string Name, Quarantine Objects)?> Incoming = new();

    /// <summary>Null when repositories are folders on disk.</summary>
    public static SqlRepositories? Sql { get; private set; }

    public static void UseSqlServer(string connectionString)
    {
        Sql = new SqlRepositories(connectionString);
        // Left behind if the process was killed
        foreach (var folder in Directory.GetDirectories(Path.GetTempPath(), TempPrefix + "*"))
            if (Directory.GetLastWriteTimeUtc(folder) < DateTime.UtcNow.AddDays(-1)) DeleteFolder(folder);
    }

    public static void UseDisk() => Sql = null;

    /// <summary>Null when the path cannot be a repository, for example "repo/.git".</summary>
    public static string? NameOf(string? path)
    {
        var name = Path.GetFileName(path?.TrimEnd('/', '\\')) ?? "";
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name.Length == 0 ? null : name;
    }

    private static string Name(string path) => NameOf(path) ?? throw new RepositoryNotFoundException($"'{path}' is not a repository");

    public static IRepository Open(string path)
    {
        if (Sql == null) return new Repository(path);
        var name = Name(path);
        var incoming = Incoming.Value;
        return Sql.Open(name, incoming?.Name.Equals(name, StringComparison.OrdinalIgnoreCase) == true ? incoming.Value.Objects : null);
    }

    /// <summary>With SQL Server there is always somewhere to look for repositories.</summary>
    public static bool RootExists(string? root) => Sql != null || Directory.Exists(root);

    public static bool IsValid(string? path) => Sql == null ? Repository.IsValid(path) : Exists(path);

    public static bool Exists(string? path) => Sql == null ? Directory.Exists(path) : NameOf(path) is { } name && Sql.Exists(name);

    public static string[] List(string root) => Sql == null
        ? Directory.Exists(root) ? Directory.GetDirectories(root) : []
        : [.. Sql.Names.Select(name => Path.Combine(root, name))];

    /// <summary>Creates an empty bare repository.</summary>
    public static void Create(string path)
    {
        if (Sql == null) Repository.Init(path, isBare: true);
        else Sql.Create(Name(path));
    }

    public static void Delete(string path)
    {
        if (Sql == null) Directory.Delete(path, true);
        else Sql.Delete(Name(path));
    }

    public static void Move(string oldPath, string newPath)
    {
        if (Sql == null) Directory.Move(oldPath, newPath);
        else Sql.Rename(Name(oldPath), Name(newPath));
    }

    public static void Clone(string sourcePath, string targetPath)
    {
        if (Sql == null)
        {
            Repository.Clone(sourcePath, targetPath, new CloneOptions { IsBare = true });
            return;
        }
        Create(targetPath);
        var target = Sql.Store(Name(targetPath));
        Copy(Sql.Store(Name(sourcePath)), target, r => r.Name == "HEAD" || r.Name.StartsWith("refs/heads/", StringComparison.Ordinal) || r.Name.StartsWith("refs/tags/", StringComparison.Ordinal));
    }

    /// <summary>Copies objects and references, overwriting the references that already exist.</summary>
    internal static int Copy(IGitStore source, IGitStore target, Func<GitRef, bool> filter)
    {
        var refs = source.ReadRefs().Values.Where(filter).ToList();
        var current = target.ReadRefs();
        var changes = refs.Where(r => current.GetValueOrDefault(r.Name) != r)
            .Select(r => new RefChange(r.Name, current.GetValueOrDefault(r.Name)?.Id ?? Oid.Zero, r.Id, current.GetValueOrDefault(r.Name)?.Target, r.Target)).ToList();
        var walker = new ObjectWalker(source);
        var none = new HashSet<Oid>();
        var haves = current.Values.Where(r => r.Target == null && source.ReadHeader(r.Id) != null).Select(r => r.Id).ToList();
        var ids = walker.Missing(refs.Where(r => r.Target == null).Select(r => r.Id).Distinct().ToList(), haves, none, none, false);
        target.Save(ids.Chunk(200).SelectMany(batch => source.ReadMany(batch).Values), changes);
        return changes.Count;
    }

    /// <summary>Brings the existing branches of a fork up to date with the original.</summary>
    public static int SyncFork(string upstreamPath, string forkPath)
    {
        var fork = Sql!.Store(Name(forkPath));
        var existing = fork.ReadRefs();
        return Copy(Sql.Store(Name(upstreamPath)), fork, r => r.Name.StartsWith("refs/heads/", StringComparison.Ordinal) && existing.ContainsKey(r.Name));
    }

    /// <summary>The raw content of an object, header excluded.</summary>
    public static byte[]? ReadRaw(string path, string sha)
    {
        if (Sql == null || !Oid.TryParse(sha, out var id)) return null;
        return Sql.Store(Name(path)).Read(id)?.Data;
    }

    /// <summary>Lets the checks that run before a push is accepted see its objects.</summary>
    internal static async Task<T> WithIncoming<T>(string name, Quarantine objects, Func<Task<T>> action)
    {
        Incoming.Value = (name, objects);
        try { return await action(); }
        finally { Incoming.Value = null; }
    }

    /// <summary>
    /// A real folder for tools that need one, like the git command line. With SQL Server it is a temporary
    /// copy, deleted at the end: call <see cref="ImportAsync"/> to keep what the tool changed.
    /// </summary>
    /// <param name="only">Copies just these objects instead of the whole repository.</param>
    public static async Task<ExportedRepository> ExportAsync(string path, IReadOnlyCollection<string>? only = null)
    {
        if (Sql == null) return new ExportedRepository(path, temporary: false);
        var store = Sql.Store(Name(path));
        var folder = Path.Combine(Path.GetTempPath(), $"{TempPrefix}{Guid.NewGuid():N}");
        try
        {
            SqlRepository.WriteFolder(folder, only == null ? store.ReadRefs().Values : []);
            var ids = only?.Select(s => Oid.Parse(s)).Distinct().ToList() ?? store.AllIds().ToList();
            if (ids.Count > 0)
            {
                var pack = Path.Combine(folder, "objects", "pack", "pack-export.pack");
                await using (var file = File.Create(pack)) PackWriter.Write(file, store, ids);
                await GitAsync(folder, null, "index-pack", pack);
            }
            return new ExportedRepository(folder, temporary: true);
        }
        catch
        {
            DeleteFolder(folder);
            throw;
        }
    }

    /// <summary>Makes a repository identical to a folder: new objects, and references added, moved and removed.</summary>
    public static async Task ImportAsync(string folder, string path)
    {
        if (Sql == null) return;
        var store = Sql.Store(Name(path));
        await GitAsync(folder, null, "pack-refs", "--all");
        var refs = SqlRepository.ReadFolder(folder);
        var before = store.ReadRefs();
        using var objects = new Quarantine();
        if (refs.Values.Any(r => r.Target == null))
        {
            using var pack = Quarantine.TempFile();
            await GitAsync(folder, pack, "pack-objects", "--all", "--stdout", "--delta-base-offset", "-q");
            pack.Position = 0;
            PackReader.Read(pack, objects, store.Read);
        }
        store.Save(objects.All(), SqlRepository.Changes(before, refs));
    }

    /// <summary>Keeps a commit that a tool created in an exported folder.</summary>
    public static async Task ImportCommitAsync(ExportedRepository exported, string sha, string path)
    {
        if (Sql == null) return;
        var data = new MemoryStream();
        await GitAsync(exported.Path, data, "cat-file", "commit", sha);
        Sql.Store(Name(path)).Save([RawObject.Create(GitType.Commit, data.ToArray())], []);
    }

    /// <summary>A temporary working folder with the files of the default branch. Changes made there are not saved.</summary>
    public static async Task<ExportedRepository> CheckoutAsync(string path)
    {
        using var exported = await ExportAsync(path);
        var folder = TemporaryFolder(path);
        await GitAsync(Path.GetTempPath(), null, "clone", "-q", exported.Path, folder.Path);
        return folder;
    }

    /// <summary>Where to put a repository that is about to be imported; with folders on disk, its final place.</summary>
    public static ExportedRepository TemporaryFolder(string path) => Sql == null
        ? new ExportedRepository(path, temporary: false)
        : new ExportedRepository(Path.Combine(Path.GetTempPath(), $"{TempPrefix}{Guid.NewGuid():N}"), temporary: true);

    /// <summary>Saves mirrors from copying a whole repository just to find out that nothing changed.</summary>
    public static async Task<bool> IsSameAsRemoteAsync(string path, string url)
    {
        var output = new MemoryStream();
        try { await GitAsync(Path.GetTempPath(), output, "ls-remote", "-q", url, "refs/*"); }
        catch (InvalidOperationException) { return false; }
        var remote = System.Text.Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !l.EndsWith("^{}", StringComparison.Ordinal)).Order(StringComparer.Ordinal);
        var local = Sql!.Store(Name(path)).ReadRefs().Values.Where(r => r.Target == null && r.Name != "HEAD")
            .Select(r => $"{r.Id}\t{r.Name}").Order(StringComparer.Ordinal);
        return remote.SequenceEqual(local);
    }

    private static async Task GitAsync(string folder, Stream? output, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git not found");
        process.StandardInput.Close();
        var errors = process.StandardError.ReadToEndAsync();
        await process.StandardOutput.BaseStream.CopyToAsync(output ?? Stream.Null);
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new InvalidOperationException($"git {arguments[0]}: {await errors}");
    }

    internal static void DeleteFolder(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            // git marks its files as read-only, which stops Windows from deleting them
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(folder, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

public sealed class ExportedRepository(string path, bool temporary) : IDisposable
{
    public string Path { get; } = path;
    public void Dispose() { if (temporary) GitStorage.DeleteFolder(Path); }
}
