using Microsoft.Data.SqlClient;

namespace SorayaGit.Git;

/// <summary>
/// The schema of a repository database. Every script can be run again: procedures and functions are
/// updated at the first use after each start, tables are only created.
/// </summary>
public static class SqlRepositorySchema
{
    public static void Ensure(SqlConnection connection)
    {
        // This version keeps lines only: a database made by the other one would look empty
        using (var command = new SqlCommand("SELECT OBJECT_ID('dbo.Objects')", connection))
            if (command.ExecuteScalar() is int)
                throw new NotSupportedException($"'{connection.Database}' was created by a version that keeps whole objects: push it again to a new repository");

        foreach (var script in Tables.Concat(Code)) Execute(connection, script);
    }

    private static void Execute(SqlConnection connection, string sql)
    {
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        command.ExecuteNonQuery();
    }

    private static readonly string[] Tables =
    [
        // Every line of text, saved once by the first commit that has it
        """
        IF OBJECT_ID('dbo.Lines') IS NULL
        CREATE TABLE dbo.Lines
        (
            Id        bigint         NOT NULL CONSTRAINT PK_Lines PRIMARY KEY CLUSTERED,
            WrittenIn binary(20)     NULL,     -- commit
            Ending    tinyint        NOT NULL, -- 0 none (end of file, or a piece of a very long line), 1 LF, 2 CR LF
            Text      nvarchar(4000) COLLATE Latin1_General_100_CI_AS NOT NULL
        ) WITH (DATA_COMPRESSION = PAGE)
        """,
        // A version of a file is made of runs of consecutive lines
        """
        IF OBJECT_ID('dbo.Blobs') IS NULL
        CREATE TABLE dbo.Blobs
        (
            Id        int        NOT NULL CONSTRAINT PK_Blobs PRIMARY KEY CLUSTERED,
            Sha       binary(20) NOT NULL,
            Size      bigint     NOT NULL,
            LineCount int        NOT NULL,
            CONSTRAINT UX_Blobs_Sha UNIQUE NONCLUSTERED (Sha)
        )
        """,
        """
        IF OBJECT_ID('dbo.BlobLines') IS NULL
        CREATE TABLE dbo.BlobLines
        (
            BlobId    int    NOT NULL,
            Position  int    NOT NULL,
            FirstLine bigint NOT NULL,
            Lines     int    NOT NULL,
            CONSTRAINT PK_BlobLines PRIMARY KEY CLUSTERED (BlobId, Position)
        ) WITH (DATA_COMPRESSION = PAGE)
        """,
        """
        IF OBJECT_ID('dbo.Trees') IS NULL
        CREATE TABLE dbo.Trees
        (
            Id   int        NOT NULL CONSTRAINT PK_Trees PRIMARY KEY CLUSTERED,
            Sha  binary(20) NOT NULL,
            Size bigint     NOT NULL,
            CONSTRAINT UX_Trees_Sha UNIQUE NONCLUSTERED (Sha)
        )
        """,
        """
        IF OBJECT_ID('dbo.TreeItems') IS NULL
        CREATE TABLE dbo.TreeItems
        (
            TreeId   int            NOT NULL,
            Position int            NOT NULL,
            Mode     varchar(6)     NOT NULL,
            Name     nvarchar(1000) COLLATE Latin1_General_100_BIN2 NOT NULL,
            Sha      binary(20)     NOT NULL,
            CONSTRAINT PK_TreeItems PRIMARY KEY CLUSTERED (TreeId, Position)
        ) WITH (DATA_COMPRESSION = PAGE)
        """,
        // What cannot be rebuilt from rows: images and the like, tags, signed commits
        """
        IF OBJECT_ID('dbo.Binaries') IS NULL
        CREATE TABLE dbo.Binaries
        (
            Id   bigint IDENTITY NOT NULL CONSTRAINT PK_Binaries PRIMARY KEY CLUSTERED,
            Sha  binary(20)      NOT NULL,
            Type tinyint         NOT NULL, -- 1 commit, 2 tree, 3 blob, 4 tag
            Size bigint          NOT NULL,
            Data varbinary(max)  NOT NULL, -- GZIP: DECOMPRESS(Data)
            INDEX UX_Binaries_Sha UNIQUE NONCLUSTERED (Sha) INCLUDE (Type, Size)
        )
        """,
        // The files each commit changes, compared with its first parent
        """
        IF OBJECT_ID('dbo.Changes') IS NULL
        CREATE TABLE dbo.Changes
        (
            Id        bigint IDENTITY NOT NULL CONSTRAINT PK_Changes PRIMARY KEY CLUSTERED,
            CommitSha binary(20)      NOT NULL,
            Path      nvarchar(4000)  COLLATE Latin1_General_100_BIN2 NOT NULL,
            OldSha    binary(20)      NULL,
            NewSha    binary(20)      NULL,
            INDEX IX_Changes_CommitSha NONCLUSTERED (CommitSha)
        ) WITH (DATA_COMPRESSION = PAGE)
        """,
        // Commits already split into columns: history is read from here.
        """
        IF OBJECT_ID('dbo.Commits') IS NULL
        CREATE TABLE dbo.Commits
        (
            Seq         bigint IDENTITY NOT NULL CONSTRAINT PK_Commits PRIMARY KEY CLUSTERED,
            Sha         binary(20)      NOT NULL,
            Tree        binary(20)      NOT NULL,
            Parents     varbinary(max)  NOT NULL, -- 20 bytes each
            AuthorName  nvarchar(400)   NOT NULL,
            AuthorEmail nvarchar(400)   NOT NULL,
            AuthoredAt  datetimeoffset(0) NOT NULL,
            CommitterName  nvarchar(400) NOT NULL,
            CommitterEmail nvarchar(400) NOT NULL,
            CommittedAt datetimeoffset(0) NOT NULL,
            Message     nvarchar(max)   NOT NULL,
            Size        bigint          NOT NULL,
            IsExact     bit             NOT NULL  -- 0: there is more than these columns, the original is in Binaries
        ) WITH (DATA_COMPRESSION = PAGE)
        """,
        """
        IF INDEXPROPERTY(OBJECT_ID('dbo.Commits'), 'UX_Commits_Sha', 'IndexID') IS NULL
        CREATE UNIQUE NONCLUSTERED INDEX UX_Commits_Sha ON dbo.Commits (Sha) INCLUDE (Tree, Size) WITH (IGNORE_DUP_KEY = ON, FILLFACTOR = 80)
        """,
        """
        IF INDEXPROPERTY(OBJECT_ID('dbo.Commits'), 'IX_Commits_CommittedAt', 'IndexID') IS NULL
        CREATE NONCLUSTERED INDEX IX_Commits_CommittedAt ON dbo.Commits (CommittedAt DESC) INCLUDE (Sha, AuthorName, AuthorEmail)
        """,
        """
        IF INDEXPROPERTY(OBJECT_ID('dbo.Commits'), 'IX_Commits_AuthorEmail', 'IndexID') IS NULL
        CREATE NONCLUSTERED INDEX IX_Commits_AuthorEmail ON dbo.Commits (AuthorEmail, CommittedAt DESC) INCLUDE (Sha)
        """,
        """
        IF OBJECT_ID('dbo.Refs') IS NULL
        CREATE TABLE dbo.Refs
        (
            Name   nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT PK_Refs PRIMARY KEY CLUSTERED,
            Sha    binary(20)    NULL,
            Target nvarchar(400) COLLATE Latin1_General_100_BIN2 NULL, -- only for symbolic references, like HEAD
            CONSTRAINT CK_Refs CHECK ((Sha IS NULL AND Target IS NOT NULL) OR (Sha IS NOT NULL AND Target IS NULL))
        )
        """,
        """
        IF NOT EXISTS (SELECT 1 FROM dbo.Refs WHERE Name = N'HEAD')
        INSERT dbo.Refs (Name, Target) VALUES (N'HEAD', N'refs/heads/main')
        """,
        """
        IF OBJECT_ID('dbo.LfsObjects') IS NULL
        CREATE TABLE dbo.LfsObjects
        (
            Oid       char(64) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT PK_LfsObjects PRIMARY KEY CLUSTERED,
            Size      bigint         NOT NULL,
            CreatedAt datetime2(0)   NOT NULL CONSTRAINT DF_LfsObjects_CreatedAt DEFAULT SYSUTCDATETIME(),
            Data      varbinary(max) NOT NULL
        )
        """,
        "IF TYPE_ID('dbo.ShaList') IS NULL CREATE TYPE dbo.ShaList AS TABLE (Sha binary(20) NOT NULL PRIMARY KEY)",
        """
        IF TYPE_ID('dbo.RefChanges') IS NULL
        CREATE TYPE dbo.RefChanges AS TABLE
        (
            Name nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY,
            OldSha binary(20) NULL, OldTarget nvarchar(400) COLLATE Latin1_General_100_BIN2 NULL,
            NewSha binary(20) NULL, NewTarget nvarchar(400) COLLATE Latin1_General_100_BIN2 NULL
        )
        """
    ];

    private static readonly string[] Code =
    [
        """
        CREATE OR ALTER FUNCTION dbo.fn_Sha (@Hex varchar(40)) RETURNS binary(20) WITH SCHEMABINDING, RETURNS NULL ON NULL INPUT AS
        BEGIN
            RETURN TRY_CONVERT(binary(20), @Hex, 2);
        END
        """,
        """
        CREATE OR ALTER FUNCTION dbo.fn_Hex (@Sha binary(20)) RETURNS char(40) WITH SCHEMABINDING, RETURNS NULL ON NULL INPUT AS
        BEGIN
            RETURN LOWER(CONVERT(char(40), @Sha, 2));
        END
        """,
        """
        -- Commit of a branch, a tag, HEAD or a full SHA
        CREATE OR ALTER FUNCTION dbo.fn_Resolve (@Ref nvarchar(400)) RETURNS binary(20) AS
        BEGIN
            DECLARE @Sha binary(20), @Target nvarchar(400);
            SELECT @Target = Target FROM dbo.Refs WHERE Name = @Ref;
            SELECT TOP (1) @Sha = Sha FROM dbo.Refs
            WHERE Name IN (ISNULL(@Target, @Ref), N'refs/heads/' + @Ref, N'refs/tags/' + @Ref) AND Sha IS NOT NULL
            ORDER BY CASE WHEN Name = ISNULL(@Target, @Ref) THEN 0 WHEN Name LIKE N'refs/heads/%' THEN 1 ELSE 2 END;
            IF @Sha IS NULL AND LEN(@Ref) = 40 SET @Sha = TRY_CONVERT(binary(20), CAST(@Ref AS varchar(40)), 2);
            RETURN @Sha;
        END
        """,
        """
        CREATE OR ALTER VIEW dbo.vw_Refs AS
        SELECT r.Name, dbo.fn_Hex(r.Sha) AS Sha, r.Target, c.AuthorName, c.CommittedAt, c.Message
        FROM dbo.Refs r LEFT JOIN dbo.Commits c ON c.Sha = r.Sha
        """,
        """
        CREATE OR ALTER VIEW dbo.vw_Objects AS
        SELECT Sha, CAST(1 AS tinyint) AS Type, Size FROM dbo.Commits
        UNION ALL SELECT Sha, CAST(2 AS tinyint), Size FROM dbo.Trees
        UNION ALL SELECT Sha, CAST(3 AS tinyint), Size FROM dbo.Blobs
        UNION ALL SELECT Sha, Type, Size FROM dbo.Binaries WHERE Type <> 1 -- all the commits are in Commits
        """,
        """
        CREATE OR ALTER PROCEDURE dbo.usp_ReadObjects @Ids dbo.ShaList READONLY AS
        BEGIN
            SET NOCOUNT ON;
            SELECT o.Sha, o.Type, o.Size, o.Data
            FROM @Ids i INNER LOOP JOIN dbo.Binaries o ON o.Sha = i.Sha OPTION (RECOMPILE);

            SELECT c.Sha, c.Tree, c.Parents, c.AuthorName, c.AuthorEmail, c.AuthoredAt, c.CommitterName, c.CommitterEmail, c.CommittedAt, c.Message
            FROM @Ids i INNER LOOP JOIN dbo.Commits c ON c.Sha = i.Sha WHERE c.IsExact = 1 OPTION (RECOMPILE);

            -- Numbered as they come, so that nothing has to be sorted: sorting needs memory, and waits when there is little
            DECLARE @Found TABLE (N int IDENTITY NOT NULL PRIMARY KEY, Id int NOT NULL, Sha binary(20) NOT NULL, Size bigint NOT NULL);
            INSERT @Found (Id, Sha, Size) SELECT t.Id, t.Sha, t.Size FROM @Ids i INNER LOOP JOIN dbo.Trees t ON t.Sha = i.Sha OPTION (RECOMPILE);
            SELECT Id, Sha FROM @Found;
            SELECT f.Id, e.Mode, e.Name, e.Sha
            FROM @Found f INNER LOOP JOIN dbo.TreeItems e ON e.TreeId = f.Id
            ORDER BY f.N, e.Position OPTION (RECOMPILE);

            DELETE @Found;
            INSERT @Found (Id, Sha, Size) SELECT b.Id, b.Sha, b.Size FROM @Ids i INNER LOOP JOIN dbo.Blobs b ON b.Sha = i.Sha OPTION (RECOMPILE);
            SELECT Id, Sha, Size FROM @Found;
            -- In no order: to sort them SQL Server would reserve over 100 MB for a few files. The reader does it
            SELECT f.Id, p.Position, l.Id, l.Ending, l.Text
            FROM @Found f INNER LOOP JOIN dbo.BlobLines p ON p.BlobId = f.Id
            INNER LOOP JOIN dbo.Lines l ON l.Id >= p.FirstLine AND l.Id < p.FirstLine + p.Lines
            OPTION (RECOMPILE, MAXDOP 1);
        END
        """,
        """
        CREATE OR ALTER PROCEDURE dbo.usp_ExistingObjects @Ids dbo.ShaList READONLY AS
        BEGIN
            SET NOCOUNT ON;
            SELECT o.Sha FROM @Ids i INNER LOOP JOIN dbo.vw_Objects o ON o.Sha = i.Sha OPTION (RECOMPILE);
        END
        """,
        """
        -- All the changes or none. Fails with 50001 when a reference is no longer what the caller had seen.
        CREATE OR ALTER PROCEDURE dbo.usp_UpdateRefs @Changes dbo.RefChanges READONLY AS
        BEGIN
            SET NOCOUNT, XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @Conflict nvarchar(400);
            SELECT TOP (1) @Conflict = c.Name
            FROM @Changes c LEFT JOIN dbo.Refs r WITH (UPDLOCK, HOLDLOCK) ON r.Name = c.Name
            WHERE ISNULL(r.Sha, 0x) <> ISNULL(c.OldSha, 0x) OR ISNULL(r.Target, N'') <> ISNULL(c.OldTarget, N'')
            ORDER BY c.Name;
            IF @Conflict IS NOT NULL THROW 50001, @Conflict, 1;

            DELETE r FROM dbo.Refs r JOIN @Changes c ON c.Name = r.Name WHERE c.NewSha IS NULL AND c.NewTarget IS NULL;
            UPDATE r SET Sha = c.NewSha, Target = c.NewTarget
            FROM dbo.Refs r JOIN @Changes c ON c.Name = r.Name WHERE c.NewSha IS NOT NULL OR c.NewTarget IS NOT NULL;
            INSERT dbo.Refs (Name, Sha, Target)
            SELECT c.Name, c.NewSha, c.NewTarget FROM @Changes c
            WHERE (c.NewSha IS NOT NULL OR c.NewTarget IS NOT NULL) AND NOT EXISTS (SELECT 1 FROM dbo.Refs r WHERE r.Name = c.Name);
            COMMIT;
        END
        """,
        """
        -- History of a branch, newest first:  EXEC usp_Log 'main', 50
        CREATE OR ALTER PROCEDURE dbo.usp_Log @Ref nvarchar(400) = N'HEAD', @Top int = 50 AS
        BEGIN
            SET NOCOUNT ON;
            CREATE TABLE #seen (Sha binary(20) NOT NULL PRIMARY KEY WITH (IGNORE_DUP_KEY = ON), Level int NOT NULL);
            DECLARE @Level int = 0;
            INSERT #seen SELECT Sha, 0 FROM dbo.Commits WHERE Sha = dbo.fn_Resolve(@Ref);
            WHILE @@ROWCOUNT > 0 AND @Level < @Top
            BEGIN
                SET @Level += 1;
                INSERT #seen (Sha, Level)
                SELECT DISTINCT CAST(SUBSTRING(c.Parents, n.Position, 20) AS binary(20)), @Level
                FROM #seen s JOIN dbo.Commits c ON c.Sha = s.Sha
                CROSS APPLY (SELECT TOP (DATALENGTH(c.Parents) / 20) 1 + 20 * (ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1) AS Position
                             FROM sys.all_columns) n
                WHERE s.Level = @Level - 1
                  AND NOT EXISTS (SELECT 1 FROM #seen x WHERE x.Sha = CAST(SUBSTRING(c.Parents, n.Position, 20) AS binary(20)));
            END;
            SELECT TOP (@Top) dbo.fn_Hex(c.Sha) AS Sha, c.AuthorName, c.AuthorEmail, c.CommittedAt, c.Message
            FROM #seen s JOIN dbo.Commits c ON c.Sha = s.Sha
            ORDER BY c.CommittedAt DESC, s.Level;
        END
        """,
        """
        -- Lines of a version of a file
        CREATE OR ALTER FUNCTION dbo.fn_Lines (@Sha binary(20)) RETURNS TABLE AS RETURN
            SELECT ROW_NUMBER() OVER (ORDER BY p.Position, l.Id) AS LineNumber, l.Id, l.Text, l.Ending, l.WrittenIn
            FROM dbo.Blobs b JOIN dbo.BlobLines p ON p.BlobId = b.Id
            JOIN dbo.Lines l ON l.Id >= p.FirstLine AND l.Id < p.FirstLine + p.Lines
            WHERE b.Sha = @Sha
        """,
        """
        -- Content of a text file
        CREATE OR ALTER FUNCTION dbo.fn_Text (@Sha binary(20)) RETURNS nvarchar(max) AS
        BEGIN
            RETURN (SELECT STRING_AGG(CAST(Text AS nvarchar(max)) + CASE Ending WHEN 0 THEN N'' WHEN 1 THEN NCHAR(10) ELSE NCHAR(13) + NCHAR(10) END, N'')
                           WITHIN GROUP (ORDER BY LineNumber) FROM dbo.fn_Lines(@Sha));
        END
        """,
        """
        -- Entries of one folder
        CREATE OR ALTER FUNCTION dbo.fn_Tree (@Sha binary(20)) RETURNS TABLE AS RETURN
            SELECT i.Name, i.Mode, i.Sha FROM dbo.Trees t JOIN dbo.TreeItems i ON i.TreeId = t.Id WHERE t.Sha = @Sha
        """,
        """
        -- All the files of a branch:  SELECT * FROM fn_Files('main')
        CREATE OR ALTER FUNCTION dbo.fn_Files (@Ref nvarchar(400))
        RETURNS @Files TABLE (Path nvarchar(4000) COLLATE Latin1_General_100_BIN2 NOT NULL, Size bigint NULL, Sha binary(20) NOT NULL) AS
        BEGIN
            DECLARE @Folders TABLE (Path nvarchar(4000) COLLATE Latin1_General_100_BIN2 NOT NULL, Sha binary(20) NOT NULL, Level int NOT NULL);
            DECLARE @Level int = 0;
            INSERT @Folders SELECT N'', Tree, 0 FROM dbo.Commits WHERE Sha = dbo.fn_Resolve(@Ref);
            WHILE @@ROWCOUNT > 0
            BEGIN
                INSERT @Files SELECT f.Path + t.Name, o.Size, t.Sha
                FROM @Folders f CROSS APPLY dbo.fn_Tree(f.Sha) t LEFT JOIN dbo.vw_Objects o ON o.Sha = t.Sha
                WHERE f.Level = @Level AND t.Mode NOT IN ('40000', '040000', '160000');
                SET @Level += 1;
                INSERT @Folders SELECT f.Path + t.Name + N'/', t.Sha, @Level
                FROM @Folders f CROSS APPLY dbo.fn_Tree(f.Sha) t WHERE f.Level = @Level - 1 AND t.Mode IN ('40000', '040000');
            END;
            RETURN;
        END
        """,
        """
        -- Files of a branch that contain a text:  EXEC usp_SearchCode 'TODO', 'main', '%.cs'
        CREATE OR ALTER PROCEDURE dbo.usp_SearchCode @Text nvarchar(400), @Ref nvarchar(400) = N'HEAD', @Path nvarchar(400) = N'%' AS
        BEGIN
            SET NOCOUNT ON;
            SELECT Path, Sha INTO #files FROM dbo.fn_Files(@Ref) WHERE Path LIKE @Path;
            SELECT f.Path, b.Size, dbo.fn_Hex(f.Sha) AS Sha
            FROM #files f JOIN dbo.Blobs b ON b.Sha = f.Sha
            WHERE EXISTS (SELECT 1 FROM dbo.BlobLines p JOIN dbo.Lines l ON l.Id >= p.FirstLine AND l.Id < p.FirstLine + p.Lines
                          WHERE p.BlobId = b.Id AND CHARINDEX(@Text, l.Text) > 0)
            ORDER BY f.Path;
        END
        """,
        """
        -- Who wrote each line of the current version:  SELECT * FROM vw_Blame WHERE Path = 'README.md' ORDER BY LineNumber
        CREATE OR ALTER VIEW dbo.vw_Blame AS
        SELECT f.Path, l.LineNumber, l.Text, c.AuthorName, c.AuthorEmail, c.CommittedAt AS WrittenAt, dbo.fn_Hex(l.WrittenIn) AS WrittenIn
        FROM dbo.fn_Files(N'HEAD') f CROSS APPLY dbo.fn_Lines(f.Sha) l LEFT JOIN dbo.Commits c ON c.Sha = l.WrittenIn
        """,
        """
        -- A file as it was at any commit, of any branch:  SELECT * FROM fn_FileAt('README.md', 'main') ORDER BY LineNumber
        CREATE OR ALTER FUNCTION dbo.fn_FileAt (@Path nvarchar(4000), @Ref nvarchar(400)) RETURNS TABLE AS RETURN
            SELECT l.LineNumber, l.Text, dbo.fn_Hex(l.WrittenIn) AS WrittenIn
            FROM dbo.fn_Files(@Ref) f CROSS APPLY dbo.fn_Lines(f.Sha) l WHERE f.Path = @Path
        """,
        """
        -- Lines added (+) and removed (-) by a commit, compared with its first parent:  EXEC usp_CommitLines 'main'
        CREATE OR ALTER PROCEDURE dbo.usp_CommitLines @Ref nvarchar(400) AS
        BEGIN
            SET NOCOUNT ON;
            SELECT Path, OldSha, NewSha INTO #changes FROM dbo.Changes WHERE CommitSha = dbo.fn_Resolve(@Ref);
            SELECT c.Path, l.Id, l.LineNumber, l.Text INTO #old FROM #changes c CROSS APPLY dbo.fn_Lines(c.OldSha) l;
            SELECT c.Path, l.Id, l.LineNumber, l.Text INTO #new FROM #changes c CROSS APPLY dbo.fn_Lines(c.NewSha) l;
            SELECT x.Path, x.Change, x.Text
            FROM (SELECT Path, LineNumber, '-' AS Change, 0 AS Side, Text FROM #old o WHERE NOT EXISTS (SELECT 1 FROM #new n WHERE n.Id = o.Id)
                  UNION ALL
                  SELECT Path, LineNumber, '+', 1, Text FROM #new n WHERE NOT EXISTS (SELECT 1 FROM #old o WHERE o.Id = n.Id)) x
            ORDER BY x.Path, x.Side, x.LineNumber;
        END
        """,
        """
        -- Lines that contain a text, now or, with @Deleted = 1, in the past:  EXEC usp_FindLines 'TODO', '%.cs', 1
        CREATE OR ALTER PROCEDURE dbo.usp_FindLines @Text nvarchar(400), @Path nvarchar(400) = N'%', @Deleted bit = 0, @Top int = 200 AS
        BEGIN
            SET NOCOUNT ON;
            CREATE TABLE #hits (Id bigint NOT NULL PRIMARY KEY, WrittenIn binary(20) NULL);
            CREATE TABLE #where (BlobId int NOT NULL, LineId bigint NOT NULL, PRIMARY KEY (LineId, BlobId));
            INSERT #hits SELECT Id, WrittenIn FROM dbo.Lines WHERE CHARINDEX(@Text, Text) > 0;
            SELECT f.Path, b.Id AS BlobId INTO #files FROM dbo.fn_Files(N'HEAD') f JOIN dbo.Blobs b ON b.Sha = f.Sha;

            IF @Deleted = 0
            BEGIN
                SELECT TOP (@Top) f.Path,
                       CAST((SELECT ISNULL(SUM(q.Lines), 0) FROM dbo.BlobLines q WHERE q.BlobId = p.BlobId AND q.Position < p.Position) + h.Id - p.FirstLine + 1 AS int) AS LineNumber,
                       l.Text, w.AuthorName AS WrittenBy, w.CommittedAt AS WrittenAt, dbo.fn_Hex(h.WrittenIn) AS WrittenIn,
                       CAST(NULL AS nvarchar(400)) AS DeletedBy, CAST(NULL AS datetimeoffset(0)) AS DeletedAt, CAST(NULL AS char(40)) AS DeletedIn
                FROM #files f JOIN dbo.BlobLines p ON p.BlobId = f.BlobId
                JOIN #hits h ON h.Id >= p.FirstLine AND h.Id < p.FirstLine + p.Lines
                JOIN dbo.Lines l ON l.Id = h.Id LEFT JOIN dbo.Commits w ON w.Sha = h.WrittenIn
                WHERE f.Path LIKE @Path ORDER BY f.Path, LineNumber;
                RETURN;
            END;

            -- From the runs to the lines: the other way round SQL Server would read all the runs for every line
            DELETE h FROM #files f INNER LOOP JOIN dbo.BlobLines p ON p.BlobId = f.BlobId INNER LOOP JOIN #hits h ON h.Id >= p.FirstLine AND h.Id < p.FirstLine + p.Lines;
            INSERT #where SELECT p.BlobId, h.Id FROM dbo.BlobLines p INNER LOOP JOIN #hits h ON h.Id >= p.FirstLine AND h.Id < p.FirstLine + p.Lines;
            WITH gone AS
            (
                -- The commit that removed the line, rather than the merge that brought the removal in
                SELECT c.Path, h.LineId, d.AuthorName, d.CommittedAt, d.Sha,
                       ROW_NUMBER() OVER (PARTITION BY h.LineId ORDER BY CASE WHEN DATALENGTH(d.Parents) > 20 THEN 1 ELSE 0 END, d.CommittedAt DESC) AS Choice
                FROM dbo.Changes c JOIN dbo.Blobs b ON b.Sha = c.OldSha LEFT JOIN dbo.Blobs n ON n.Sha = c.NewSha
                JOIN #where h ON h.BlobId = b.Id JOIN dbo.Commits d ON d.Sha = c.CommitSha
                LEFT JOIN #where x ON x.LineId = h.LineId AND x.BlobId = n.Id
                WHERE x.LineId IS NULL
            )
            SELECT TOP (@Top) g.Path, CAST(NULL AS int) AS LineNumber, l.Text, w.AuthorName AS WrittenBy, w.CommittedAt AS WrittenAt,
                   dbo.fn_Hex(l.WrittenIn) AS WrittenIn, g.AuthorName AS DeletedBy, g.CommittedAt AS DeletedAt, dbo.fn_Hex(g.Sha) AS DeletedIn
            FROM gone g JOIN dbo.Lines l ON l.Id = g.LineId LEFT JOIN dbo.Commits w ON w.Sha = l.WrittenIn
            WHERE g.Choice = 1 AND g.Path LIKE @Path
            ORDER BY g.CommittedAt DESC, g.Path, g.LineId
            OPTION (RECOMPILE);
        END
        """,
        """
        -- Whose code is in the current version
        CREATE OR ALTER PROCEDURE dbo.usp_CodeOwners @Path nvarchar(400) = N'%' AS
        BEGIN
            SET NOCOUNT ON;
            SELECT Path, Sha INTO #files FROM dbo.fn_Files(N'HEAD') WHERE Path LIKE @Path;
            SELECT c.AuthorEmail, MAX(c.AuthorName) AS AuthorName, COUNT_BIG(*) AS Lines, COUNT(DISTINCT f.Path) AS Files,
                   CAST(100.0 * COUNT_BIG(*) / SUM(COUNT_BIG(*)) OVER () AS decimal(5, 2)) AS Percentage
            FROM #files f JOIN dbo.Blobs b ON b.Sha = f.Sha JOIN dbo.BlobLines p ON p.BlobId = b.Id
            JOIN dbo.Lines l ON l.Id >= p.FirstLine AND l.Id < p.FirstLine + p.Lines
            JOIN dbo.Commits c ON c.Sha = l.WrittenIn
            GROUP BY c.AuthorEmail ORDER BY COUNT_BIG(*) DESC;
        END
        """,
        """
        -- The files that get rewritten the most: Removed counts the lines deleted or replaced over time, merges excluded
        CREATE OR ALTER PROCEDURE dbo.usp_HotSpots @Top int = 20, @Path nvarchar(400) = N'%' AS
        BEGIN
            SET NOCOUNT ON;
            SELECT f.Path, b.LineCount INTO #files FROM dbo.fn_Files(N'HEAD') f JOIN dbo.Blobs b ON b.Sha = f.Sha WHERE f.Path LIKE @Path AND b.LineCount > 0;
            SELECT TOP (@Top) f.Path, f.LineCount AS Lines, SUM(ISNULL(o.LineCount, 0) - ISNULL(k.Lines, 0)) AS Removed, COUNT(*) AS Changes
            FROM #files f JOIN dbo.Changes c ON c.Path = f.Path
            JOIN dbo.Commits m ON m.Sha = c.CommitSha AND DATALENGTH(m.Parents) <= 20
            LEFT JOIN dbo.Blobs o ON o.Sha = c.OldSha LEFT JOIN dbo.Blobs n ON n.Sha = c.NewSha
            OUTER APPLY
            (
                -- Lines in both versions: where their runs overlap
                SELECT SUM(CASE WHEN p.FirstLine + p.Lines < q.FirstLine + q.Lines THEN p.FirstLine + p.Lines ELSE q.FirstLine + q.Lines END
                         - CASE WHEN p.FirstLine > q.FirstLine THEN p.FirstLine ELSE q.FirstLine END) AS Lines
                FROM dbo.BlobLines p JOIN dbo.BlobLines q ON q.BlobId = n.Id AND q.FirstLine < p.FirstLine + p.Lines AND p.FirstLine < q.FirstLine + q.Lines
                WHERE p.BlobId = o.Id
            ) k
            GROUP BY f.Path, f.LineCount ORDER BY Removed DESC, f.Path;
        END
        """,
        """
        CREATE OR ALTER PROCEDURE dbo.usp_Contributors AS
        BEGIN
            SET NOCOUNT ON;
            SELECT AuthorEmail, MAX(AuthorName) AS AuthorName, COUNT(*) AS Commits, MIN(CommittedAt) AS FirstCommit, MAX(CommittedAt) AS LastCommit
            FROM dbo.Commits GROUP BY AuthorEmail ORDER BY COUNT(*) DESC;
        END
        """,
        """
        CREATE OR ALTER PROCEDURE dbo.usp_Statistics AS
        BEGIN
            SET NOCOUNT ON;
            SELECT CASE Type WHEN 1 THEN 'commit' WHEN 2 THEN 'tree' WHEN 3 THEN 'blob' ELSE 'tag' END AS Type,
                   COUNT_BIG(*) AS Objects, SUM(Size) AS Bytes, MAX(Size) AS Largest
            FROM dbo.vw_Objects o GROUP BY o.Type ORDER BY o.Type;
        END
        """,
        """
        -- To be scheduled, for instance once a week: tidies up indexes and refreshes statistics
        CREATE OR ALTER PROCEDURE dbo.usp_Maintenance AS
        BEGIN
            SET NOCOUNT ON;
            DECLARE @Sql nvarchar(max) = N'';
            SELECT @Sql += N'ALTER INDEX ' + QUOTENAME(i.name) + N' ON dbo.' + QUOTENAME(OBJECT_NAME(i.object_id))
                + CASE WHEN s.avg_fragmentation_in_percent > 30 THEN N' REBUILD;' ELSE N' REORGANIZE;' END
            FROM sys.dm_db_index_physical_stats(DB_ID(), NULL, NULL, NULL, 'LIMITED') s
            JOIN sys.indexes i ON i.object_id = s.object_id AND i.index_id = s.index_id
            JOIN sys.tables t ON t.object_id = i.object_id
            WHERE i.name IS NOT NULL AND s.alloc_unit_type_desc = 'IN_ROW_DATA' AND s.page_count > 100 AND s.avg_fragmentation_in_percent > 10;
            EXEC sys.sp_executesql @Sql;
            EXEC sys.sp_updatestats;
        END
        """
    ];
}
