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
        foreach (var script in Tables.Concat(Code)) Execute(connection, script);

        // Reading UTF-8 text needs SQL Server 2019 or later; everything else works without it
        using var version = new SqlCommand("SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS int)", connection);
        if (version.ExecuteScalar() is int major && major >= 15)
            foreach (var script in TextFunctions) Execute(connection, script);
    }

    private static void Execute(SqlConnection connection, string sql)
    {
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        command.ExecuteNonQuery();
    }

    private static readonly string[] Tables =
    [
        // Rows arrive in order of Id, so the table never fragments; lookups go through the covering index on Sha.
        """
        IF OBJECT_ID('dbo.Objects') IS NULL
        CREATE TABLE dbo.Objects
        (
            Id   bigint IDENTITY NOT NULL CONSTRAINT PK_Objects PRIMARY KEY CLUSTERED,
            Sha  binary(20)      NOT NULL,
            Type tinyint         NOT NULL, -- 1 commit, 2 tree, 3 blob, 4 tag
            Size bigint          NOT NULL,
            Data varbinary(max)  NOT NULL  -- GZIP: DECOMPRESS(Data)
        )
        """,
        """
        IF INDEXPROPERTY(OBJECT_ID('dbo.Objects'), 'UX_Objects_Sha', 'IndexID') IS NULL
        CREATE UNIQUE NONCLUSTERED INDEX UX_Objects_Sha ON dbo.Objects (Sha) INCLUDE (Type, Size)
            WITH (IGNORE_DUP_KEY = ON, FILLFACTOR = 80)
        """,
        // Commits already split into columns: history is read from here, without unpacking the objects.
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
            CommittedAt datetimeoffset(0) NOT NULL,
            Message     nvarchar(max)   NOT NULL
        ) WITH (DATA_COMPRESSION = PAGE)
        """,
        """
        IF INDEXPROPERTY(OBJECT_ID('dbo.Commits'), 'UX_Commits_Sha', 'IndexID') IS NULL
        CREATE UNIQUE NONCLUSTERED INDEX UX_Commits_Sha ON dbo.Commits (Sha) INCLUDE (Tree) WITH (IGNORE_DUP_KEY = ON, FILLFACTOR = 80)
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
        // The line index: every line of the main branch, from its first commit to the one that removed it
        // The first version had other column names. The index is rebuilt by itself from the Git objects.
        """
        IF COL_LENGTH('dbo.CodeLines', 'BornIn') IS NOT NULL
        BEGIN
            DROP TABLE dbo.CodeLines, dbo.CodeFiles, dbo.CodeCommits;
            DROP TYPE dbo.LineChanges;
        END
        """,
        """
        IF OBJECT_ID('dbo.CodeCommits') IS NULL
        CREATE TABLE dbo.CodeCommits
        (
            CorrelationId int        NOT NULL CONSTRAINT PK_CodeCommits PRIMARY KEY CLUSTERED, -- 1, 2, 3... along the main branch
            Sha           binary(20) NOT NULL CONSTRAINT UX_CodeCommits_Sha UNIQUE
        )
        """,
        """
        IF OBJECT_ID('dbo.CodeFiles') IS NULL
        CREATE TABLE dbo.CodeFiles
        (
            Id   int           NOT NULL CONSTRAINT PK_CodeFiles PRIMARY KEY CLUSTERED,
            Path nvarchar(800) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT UX_CodeFiles_Path UNIQUE
        )
        """,
        """
        IF OBJECT_ID('dbo.CodeLines') IS NULL
        CREATE TABLE dbo.CodeLines
        (
            FileId    int            NOT NULL CONSTRAINT FK_CodeLines_FileId REFERENCES dbo.CodeFiles,
            Id        bigint         NOT NULL,
            SortKey   bigint         NOT NULL, -- order of the lines, not the line number
            CorrelationId       int  NOT NULL CONSTRAINT FK_CodeLines_CorrelationId REFERENCES dbo.CodeCommits,       -- the commit that added the line
            CancelCorrelationId int  NULL     CONSTRAINT FK_CodeLines_CancelCorrelationId REFERENCES dbo.CodeCommits, -- the commit that removed it; NULL: still there
            WrittenIn binary(20)     NOT NULL, -- who really wrote it: differs from CorrelationId after merges and renames
            Text      nvarchar(4000) COLLATE Latin1_General_100_CI_AS NOT NULL,
            CONSTRAINT PK_CodeLines PRIMARY KEY CLUSTERED (FileId, Id)
        ) WITH (DATA_COMPRESSION = PAGE)
        """,
        """
        IF INDEXPROPERTY(OBJECT_ID('dbo.CodeLines'), 'IX_CodeLines_Alive', 'IndexID') IS NULL
        CREATE NONCLUSTERED INDEX IX_CodeLines_Alive ON dbo.CodeLines (FileId, SortKey) INCLUDE (WrittenIn, CorrelationId) WHERE CancelCorrelationId IS NULL
        """,
        """
        IF INDEXPROPERTY(OBJECT_ID('dbo.CodeLines'), 'IX_CodeLines_WrittenIn', 'IndexID') IS NULL
        CREATE NONCLUSTERED INDEX IX_CodeLines_WrittenIn ON dbo.CodeLines (WrittenIn, CorrelationId) INCLUDE (CancelCorrelationId) WITH (DATA_COMPRESSION = PAGE)
        """,
        """
        IF INDEXPROPERTY(OBJECT_ID('dbo.CodeLines'), 'IX_CodeLines_CorrelationId', 'IndexID') IS NULL
        CREATE NONCLUSTERED INDEX IX_CodeLines_CorrelationId ON dbo.CodeLines (CorrelationId) WITH (DATA_COMPRESSION = PAGE)
        """,
        """
        IF INDEXPROPERTY(OBJECT_ID('dbo.CodeLines'), 'IX_CodeLines_CancelCorrelationId', 'IndexID') IS NULL
        CREATE NONCLUSTERED INDEX IX_CodeLines_CancelCorrelationId ON dbo.CodeLines (CancelCorrelationId) WHERE CancelCorrelationId IS NOT NULL WITH (DATA_COMPRESSION = PAGE)
        """,
        """
        IF TYPE_ID('dbo.LineChanges') IS NULL
        CREATE TYPE dbo.LineChanges AS TABLE (FileId int NOT NULL, Id bigint NOT NULL, SortKey bigint NOT NULL, CancelCorrelationId int NULL, PRIMARY KEY (FileId, Id))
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
        CREATE OR ALTER PROCEDURE dbo.usp_ReadObjects @Ids dbo.ShaList READONLY AS
        BEGIN
            SET NOCOUNT ON;
            SELECT o.Sha, o.Type, o.Size, o.Data
            FROM @Ids i INNER LOOP JOIN dbo.Objects o ON o.Sha = i.Sha
            OPTION (RECOMPILE);
        END
        """,
        """
        CREATE OR ALTER PROCEDURE dbo.usp_ExistingObjects @Ids dbo.ShaList READONLY AS
        BEGIN
            SET NOCOUNT ON;
            SELECT o.Sha FROM @Ids i JOIN dbo.Objects o ON o.Sha = i.Sha OPTION (RECOMPILE);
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
        -- Who wrote each line of the current version:  SELECT * FROM vw_Blame WHERE Path = 'README.md' ORDER BY LineNumber
        CREATE OR ALTER VIEW dbo.vw_Blame AS
        SELECT f.Path, ROW_NUMBER() OVER (PARTITION BY l.FileId ORDER BY l.SortKey) AS LineNumber, l.Text,
               c.AuthorName, c.AuthorEmail, c.CommittedAt AS WrittenAt, dbo.fn_Hex(l.WrittenIn) AS WrittenIn
        FROM dbo.CodeLines l JOIN dbo.CodeFiles f ON f.Id = l.FileId LEFT JOIN dbo.Commits c ON c.Sha = l.WrittenIn
        WHERE l.CancelCorrelationId IS NULL
        """,
        """
        -- Every line there has ever been, with the commit that added it and the one that removed it
        CREATE OR ALTER VIEW dbo.vw_CodeLines AS
        SELECT f.Path, l.Id, l.SortKey, l.Text, l.CorrelationId, l.CancelCorrelationId,
               dbo.fn_Hex(a.Sha) AS CommitSha, dbo.fn_Hex(d.Sha) AS CancelCommitSha
        FROM dbo.CodeLines l
        JOIN dbo.CodeFiles f ON f.Id = l.FileId
        JOIN dbo.CodeCommits a ON a.CorrelationId = l.CorrelationId
        LEFT JOIN dbo.CodeCommits d ON d.CorrelationId = l.CancelCorrelationId
        """,
        """
        -- Lines added (+) and removed (-) by a commit of the main branch:  EXEC usp_CommitLines 'main'
        CREATE OR ALTER PROCEDURE dbo.usp_CommitLines @Ref nvarchar(400) AS
        BEGIN
            SET NOCOUNT ON;
            DECLARE @Id int = (SELECT CorrelationId FROM dbo.CodeCommits WHERE Sha = dbo.fn_Resolve(@Ref));
            SELECT f.Path, x.Change, x.Text
            FROM (SELECT FileId, SortKey, '+' AS Change, Text FROM dbo.CodeLines WHERE CorrelationId = @Id
                  UNION ALL
                  SELECT FileId, SortKey, '-', Text FROM dbo.CodeLines WHERE CancelCorrelationId = @Id) x
            JOIN dbo.CodeFiles f ON f.Id = x.FileId
            ORDER BY f.Path, x.SortKey, x.Change DESC;
        END
        """,
        """
        -- A file as it was at a commit of the main branch:  SELECT * FROM fn_FileAt('README.md', 'main') ORDER BY LineNumber
        CREATE OR ALTER FUNCTION dbo.fn_FileAt (@Path nvarchar(800), @Ref nvarchar(400)) RETURNS TABLE AS RETURN
            SELECT ROW_NUMBER() OVER (ORDER BY l.SortKey) AS LineNumber, l.Text, dbo.fn_Hex(l.WrittenIn) AS WrittenIn
            FROM dbo.CodeCommits n
            JOIN dbo.CodeFiles f ON f.Path = @Path
            JOIN dbo.CodeLines l ON l.FileId = f.Id AND l.CorrelationId <= n.CorrelationId AND (l.CancelCorrelationId IS NULL OR l.CancelCorrelationId > n.CorrelationId)
            WHERE n.Sha = dbo.fn_Resolve(@Ref)
        """,
        """
        -- Lines that contain a text, now or, with @Deleted = 1, in the past:  EXEC usp_FindLines 'TODO', '%.cs', 1
        CREATE OR ALTER PROCEDURE dbo.usp_FindLines @Text nvarchar(400), @Path nvarchar(400) = N'%', @Deleted bit = 0, @Top int = 200 AS
        BEGIN
            SET NOCOUNT ON;
            SELECT TOP (@Top) f.Path,
                   CASE WHEN l.CancelCorrelationId IS NULL THEN (SELECT COUNT(*) FROM dbo.CodeLines p WHERE p.FileId = l.FileId AND p.CancelCorrelationId IS NULL AND p.SortKey <= l.SortKey) END AS LineNumber,
                   l.Text, w.AuthorName AS WrittenBy, w.CommittedAt AS WrittenAt, dbo.fn_Hex(l.WrittenIn) AS WrittenIn,
                   d.AuthorName AS DeletedBy, d.CommittedAt AS DeletedAt, dbo.fn_Hex(d.Sha) AS DeletedIn
            FROM dbo.CodeLines l
            JOIN dbo.CodeFiles f ON f.Id = l.FileId
            LEFT JOIN dbo.Commits w ON w.Sha = l.WrittenIn
            LEFT JOIN dbo.CodeCommits n ON n.CorrelationId = l.CancelCorrelationId
            LEFT JOIN dbo.Commits d ON d.Sha = n.Sha
            WHERE f.Path LIKE @Path AND CHARINDEX(@Text, l.Text) > 0
              AND ((@Deleted = 0 AND l.CancelCorrelationId IS NULL)
                -- A line that moved because its file was renamed was not deleted
                OR (@Deleted = 1 AND l.CancelCorrelationId IS NOT NULL AND NOT EXISTS
                    (SELECT 1 FROM dbo.CodeLines m WHERE m.WrittenIn = l.WrittenIn AND m.CorrelationId = l.CancelCorrelationId AND m.Text = l.Text)))
            ORDER BY CASE WHEN @Deleted = 1 THEN d.CommittedAt END DESC, f.Path, l.SortKey
            OPTION (RECOMPILE);
        END
        """,
        """
        -- Whose code is in the current version
        CREATE OR ALTER PROCEDURE dbo.usp_CodeOwners @Path nvarchar(400) = N'%' AS
        BEGIN
            SET NOCOUNT ON;
            SELECT c.AuthorEmail, MAX(c.AuthorName) AS AuthorName, COUNT_BIG(*) AS Lines, COUNT(DISTINCT l.FileId) AS Files,
                   CAST(100.0 * COUNT_BIG(*) / SUM(COUNT_BIG(*)) OVER () AS decimal(5, 2)) AS Percentage
            FROM dbo.CodeLines l JOIN dbo.CodeFiles f ON f.Id = l.FileId JOIN dbo.Commits c ON c.Sha = l.WrittenIn
            WHERE l.CancelCorrelationId IS NULL AND f.Path LIKE @Path
            GROUP BY c.AuthorEmail ORDER BY COUNT_BIG(*) DESC;
        END
        """,
        """
        -- The files that get rewritten the most: Removed counts the lines deleted or replaced over time
        CREATE OR ALTER PROCEDURE dbo.usp_HotSpots @Top int = 20, @Path nvarchar(400) = N'%' AS
        BEGIN
            SET NOCOUNT ON;
            SELECT TOP (@Top) f.Path, SUM(CASE WHEN l.CancelCorrelationId IS NULL THEN 1 ELSE 0 END) AS Lines,
                   SUM(CASE WHEN l.CancelCorrelationId IS NOT NULL THEN 1 ELSE 0 END) AS Removed, COUNT(DISTINCT l.CorrelationId) AS Changes
            FROM dbo.CodeLines l JOIN dbo.CodeFiles f ON f.Id = l.FileId
            WHERE f.Path LIKE @Path
            GROUP BY f.Path HAVING SUM(CASE WHEN l.CancelCorrelationId IS NULL THEN 1 ELSE 0 END) > 0
            ORDER BY Removed DESC, f.Path;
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
                   COUNT_BIG(*) AS Objects, SUM(Size) AS Bytes, SUM(DATALENGTH(Data)) AS StoredBytes, MAX(Size) AS Largest
            FROM dbo.Objects o GROUP BY o.Type ORDER BY o.Type;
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

    private static readonly string[] TextFunctions =
    [
        """
        -- Content of a file as text (UTF-8)
        CREATE OR ALTER FUNCTION dbo.fn_Text (@Sha binary(20)) RETURNS nvarchar(max) AS
        BEGIN
            DECLARE @Text TABLE (Value varchar(max) COLLATE Latin1_General_100_CI_AS_SC_UTF8);
            INSERT @Text SELECT DECOMPRESS(Data) FROM dbo.Objects WHERE Sha = @Sha;
            RETURN (SELECT CAST(Value AS nvarchar(max)) FROM @Text);
        END
        """,
        """
        -- Entries of one folder
        CREATE OR ALTER FUNCTION dbo.fn_Tree (@Sha binary(20))
        RETURNS @Items TABLE (Name varchar(1000) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL, Mode varchar(6) NOT NULL, Sha binary(20) NOT NULL) AS
        BEGIN
            DECLARE @Data varbinary(max) = (SELECT DECOMPRESS(Data) FROM dbo.Objects WHERE Sha = @Sha AND Type = 2);
            DECLARE @Position int = 1, @Length int = DATALENGTH(@Data), @Space int, @Zero int;
            WHILE @Position < @Length
            BEGIN
                SET @Space = @Position + 5;
                IF SUBSTRING(@Data, @Space, 1) <> 0x20 SET @Space += 1;
                SET @Zero = @Space + 1;
                WHILE SUBSTRING(@Data, @Zero, 1) <> 0x00 SET @Zero += 1;
                INSERT @Items VALUES (SUBSTRING(@Data, @Space + 1, @Zero - @Space - 1),
                    CAST(SUBSTRING(@Data, @Position, @Space - @Position) AS varchar(6)), SUBSTRING(@Data, @Zero + 1, 20));
                SET @Position = @Zero + 21;
            END;
            RETURN;
        END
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
                INSERT @Files SELECT f.Path + CAST(t.Name AS nvarchar(1000)), o.Size, t.Sha
                FROM @Folders f CROSS APPLY dbo.fn_Tree(f.Sha) t LEFT JOIN dbo.Objects o ON o.Sha = t.Sha
                WHERE f.Level = @Level AND t.Mode NOT IN ('40000', '160000');
                SET @Level += 1;
                INSERT @Folders SELECT f.Path + CAST(t.Name AS nvarchar(1000)) + N'/', t.Sha, @Level
                FROM @Folders f CROSS APPLY dbo.fn_Tree(f.Sha) t WHERE f.Level = @Level - 1 AND t.Mode = '40000';
            END;
            RETURN;
        END
        """,
        """
        -- Files of a branch that contain a text:  EXEC usp_SearchCode 'TODO', 'main', '%.cs'
        CREATE OR ALTER PROCEDURE dbo.usp_SearchCode @Text nvarchar(400), @Ref nvarchar(400) = N'HEAD', @Path nvarchar(400) = N'%' AS
        BEGIN
            SET NOCOUNT ON;
            SELECT f.Path, f.Size, dbo.fn_Hex(f.Sha) AS Sha
            FROM dbo.fn_Files(@Ref) f
            WHERE f.Path LIKE @Path AND f.Size < 1048576
              AND CHARINDEX(@Text COLLATE Latin1_General_100_CI_AS, dbo.fn_Text(f.Sha) COLLATE Latin1_General_100_CI_AS) > 0
            ORDER BY f.Path;
        END
        """
    ];
}
