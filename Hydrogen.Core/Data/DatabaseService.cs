using Hydrogen.Core.Models;
using Microsoft.Data.Sqlite;

namespace Hydrogen.Core.Data;

/// <summary>
/// Manages %LocalAppData%\Hydrogen\hydrogen.db with low-RAM WAL PRAGMAs
/// and schema tables for Phase 1 and Phase 2 features.
/// </summary>
public sealed class DatabaseService
{
    private const string KeyTheme = "Theme";
    private const string KeyBackdrop = "Backdrop";
    private const string KeyUiScale = "UiScalePercent";
    private const string KeyThumbSize = "ThumbnailSizePx";
    private const string KeyViewMode = "ViewMode";
    private const string KeyLayoutMode = "LayoutMode";
    private const string KeyAnimationSpeed = "AnimationSpeed";
    private const string KeyCursorEffect = "CursorEffect";
    private const string KeyAutoWatchEnabled = "AutoWatchEnabled";
    private const string KeyShowPreviewPane = "ShowPreviewPane";
    private const string KeyDefaultPdfZoom = "DefaultPdfZoom";
    private const string KeyPdfZoomStep = "PdfZoomStep";
    private const string KeyReadingMode = "ReadingMode";
    private const string KeyLastPath = "LastPath";
    private const string KeyPhase2Seeded = "Phase2AutoWatchSeeded";

    private readonly string _connectionString;
    private readonly object _writeLock = new();
    private volatile bool _spotlightFts5 = true;
    private volatile bool _pdfContentFts5 = true;

    public DatabaseService(string? customDbPath = null)
    {
        if (string.IsNullOrWhiteSpace(customDbPath))
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var appFolder = Path.Combine(localAppData, "Hydrogen");
            Directory.CreateDirectory(appFolder);
            DatabasePath = Path.Combine(appFolder, "hydrogen.db");
        }
        else
        {
            var dir = Path.GetDirectoryName(customDbPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
            DatabasePath = customDbPath;
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString();
    }

    public string DatabasePath { get; }

    public string DefaultStudyVaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Hydrogen Study Vault");

    public void Initialize()
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using (var walCmd = connection.CreateCommand())
            {
                walCmd.CommandText = "PRAGMA journal_mode = WAL;";
                walCmd.ExecuteNonQuery();
            }

            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS Settings (
                        Key TEXT PRIMARY KEY NOT NULL,
                        Value TEXT NOT NULL,
                        UpdatedUtc TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS PinnedFolders (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        DisplayName TEXT NOT NULL,
                        Path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                        SortOrder INTEGER NOT NULL DEFAULT 0,
                        CreatedUtc TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS AutoWatchRules (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        WatchPath TEXT NOT NULL DEFAULT '*',
                        DestinationPath TEXT NOT NULL,
                        Pattern TEXT NOT NULL DEFAULT '*',
                        RuleType TEXT NOT NULL DEFAULT 'Move',
                        IsEnabled INTEGER NOT NULL DEFAULT 1,
                        CreatedUtc TEXT NOT NULL,
                        RuleName TEXT NOT NULL DEFAULT '',
                        SortOrder INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE IF NOT EXISTS AutoWatchSources (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        FolderPath TEXT NOT NULL UNIQUE COLLATE NOCASE,
                        IsEnabled INTEGER NOT NULL DEFAULT 1,
                        CreatedUtc TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS AutoWatchHistory (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        OriginalPath TEXT NOT NULL,
                        DestinationPath TEXT NOT NULL,
                        RuleName TEXT NOT NULL,
                        MovedUtc TEXT NOT NULL,
                        IsUndone INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE IF NOT EXISTS FileTags (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        FilePath TEXT NOT NULL COLLATE NOCASE,
                        TagName TEXT NOT NULL COLLATE NOCASE,
                        ColorHex TEXT,
                        CreatedUtc TEXT NOT NULL,
                        UNIQUE(FilePath, TagName)
                    );

                    CREATE TABLE IF NOT EXISTS FileNotes (
                        FilePath TEXT PRIMARY KEY NOT NULL COLLATE NOCASE,
                        NoteText TEXT NOT NULL,
                        UpdatedUtc TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS PdfReadingState (
                        FilePath TEXT PRIMARY KEY NOT NULL COLLATE NOCASE,
                        LastPageIndex INTEGER NOT NULL DEFAULT 0,
                        ZoomPercent INTEGER NOT NULL DEFAULT 100,
                        ZoomMode TEXT NOT NULL DEFAULT 'FitWidth',
                        ScrollOffsetY REAL NOT NULL DEFAULT 0,
                        ScrollOffsetRatio REAL NOT NULL DEFAULT 0,
                        TotalPages INTEGER NOT NULL DEFAULT 0,
                        LastOpenedUtc TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS PdfBookmarks (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        FilePath TEXT NOT NULL COLLATE NOCASE,
                        PageIndex INTEGER NOT NULL,
                        Title TEXT NOT NULL,
                        CreatedUtc TEXT NOT NULL,
                        UNIQUE(FilePath, PageIndex)
                    );

                    CREATE TABLE IF NOT EXISTS PdfIndexedFiles (
                        FilePath TEXT PRIMARY KEY NOT NULL COLLATE NOCASE,
                        LastWriteUtc TEXT NOT NULL,
                        PageCount INTEGER NOT NULL DEFAULT 0,
                        IndexedUtc TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS PdfChapterFolders (
                        Id TEXT PRIMARY KEY NOT NULL,
                        Name TEXT NOT NULL,
                        FolderPath TEXT NOT NULL,
                        Icon TEXT NOT NULL DEFAULT '📘',
                        IsPinned INTEGER NOT NULL DEFAULT 1,
                        SortOrder INTEGER NOT NULL DEFAULT 0,
                        CreatedUtc TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS PdfNotes (
                        FilePath TEXT PRIMARY KEY NOT NULL COLLATE NOCASE,
                        Content TEXT NOT NULL,
                        UpdatedUtc TEXT NOT NULL
                    );
                    """;
                cmd.ExecuteNonQuery();
            }

            EnsureAutoWatchRuleColumns(connection);
            EnsurePdfReadingStateColumns(connection);
            EnsureSpotlightIndexTable(connection);
            EnsurePdfContentIndexTable(connection);
            SeedDefaultsIfNeeded(connection);
        }
    }

    private static void TryAddColumn(SqliteConnection connection, string table, string column, string definition)
    {
        try
        {
            using var begin = connection.CreateCommand();
            begin.CommandText = "BEGIN IMMEDIATE;";
            begin.ExecuteNonQuery();

            var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var infoCmd = connection.CreateCommand())
            {
                infoCmd.CommandText = $"PRAGMA table_info({table});";
                using var reader = infoCmd.ExecuteReader();
                while (reader.Read())
                {
                    cols.Add(reader.GetString(1));
                }
            }

            if (!cols.Contains(column))
            {
                using var alter = connection.CreateCommand();
                alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
                alter.ExecuteNonQuery();
            }

            using var commit = connection.CreateCommand();
            commit.CommandText = "COMMIT;";
            commit.ExecuteNonQuery();
        }
        catch (SqliteException ex)
        {
            try
            {
                using var rollback = connection.CreateCommand();
                rollback.CommandText = "ROLLBACK;";
                rollback.ExecuteNonQuery();
            }
            catch { }

            // Tolerate concurrent startup adding the same column
            if (!ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))
            {
                throw;
            }
        }
    }

    private static void EnsurePdfReadingStateColumns(SqliteConnection connection)
    {
        TryAddColumn(connection, "PdfReadingState", "ScrollOffsetRatio", "REAL NOT NULL DEFAULT 0");
    }

    private static void EnsureAutoWatchRuleColumns(SqliteConnection connection)
    {
        TryAddColumn(connection, "AutoWatchRules", "RuleName", "TEXT NOT NULL DEFAULT ''");
        TryAddColumn(connection, "AutoWatchRules", "SortOrder", "INTEGER NOT NULL DEFAULT 0");
    }

    private static bool IsTableFts5(SqliteConnection connection, string tableName)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = $name;";
        cmd.Parameters.AddWithValue("$name", tableName);
        var sql = cmd.ExecuteScalar() as string;
        return sql is not null && sql.Contains("USING fts5", StringComparison.OrdinalIgnoreCase);
    }

    private void EnsureSpotlightIndexTable(SqliteConnection connection)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE VIRTUAL TABLE IF NOT EXISTS SpotlightIndex USING fts5(
                    FileName,
                    FullPath UNINDEXED,
                    VaultName UNINDEXED,
                    Kind UNINDEXED,
                    SizeBytes UNINDEXED
                );
                """;
            cmd.ExecuteNonQuery();
            _spotlightFts5 = IsTableFts5(connection, "SpotlightIndex");
        }
        catch (SqliteException ex) when (ex.Message.Contains("fts5", StringComparison.OrdinalIgnoreCase) || ex.SqliteErrorCode == 1)
        {
            _spotlightFts5 = false;
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS SpotlightIndex (
                    FileName TEXT NOT NULL,
                    FullPath TEXT PRIMARY KEY NOT NULL COLLATE NOCASE,
                    VaultName TEXT NOT NULL,
                    Kind TEXT NOT NULL,
                    SizeBytes INTEGER NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();
        }
    }

    private void EnsurePdfContentIndexTable(SqliteConnection connection)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE VIRTUAL TABLE IF NOT EXISTS PdfContentIndex USING fts5(
                    FilePath UNINDEXED,
                    FileName,
                    PageIndex UNINDEXED,
                    PageText
                );
                """;
            cmd.ExecuteNonQuery();
            _pdfContentFts5 = IsTableFts5(connection, "PdfContentIndex");
        }
        catch (SqliteException ex) when (ex.Message.Contains("fts5", StringComparison.OrdinalIgnoreCase) || ex.SqliteErrorCode == 1)
        {
            _pdfContentFts5 = false;
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS PdfContentIndex (
                    FilePath TEXT NOT NULL COLLATE NOCASE,
                    FileName TEXT NOT NULL,
                    PageIndex INTEGER NOT NULL,
                    PageText TEXT NOT NULL,
                    PRIMARY KEY (FilePath, PageIndex)
                );
                """;
            cmd.ExecuteNonQuery();
        }
    }

    private void SeedDefaultsIfNeeded(SqliteConnection connection)
    {
        using var checkCmd = connection.CreateCommand();
        checkCmd.CommandText = "SELECT Value FROM Settings WHERE Key = $key;";
        checkCmd.Parameters.AddWithValue("$key", KeyPhase2Seeded);
        var existing = checkCmd.ExecuteScalar() as string;
        if (string.Equals(existing, "1", StringComparison.Ordinal))
        {
            return;
        }

        var now = DateTime.UtcNow.ToString("O");
        using var tx = connection.BeginTransaction();

        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (Directory.Exists(downloads))
        {
            using var srcCmd = connection.CreateCommand();
            srcCmd.Transaction = tx;
            srcCmd.CommandText = """
                INSERT OR IGNORE INTO AutoWatchSources (FolderPath, IsEnabled, CreatedUtc)
                VALUES ($path, 1, $created);
                """;
            srcCmd.Parameters.AddWithValue("$path", downloads);
            srcCmd.Parameters.AddWithValue("$created", now);
            srcCmd.ExecuteNonQuery();
        }

        using var countCmd = connection.CreateCommand();
        countCmd.Transaction = tx;
        countCmd.CommandText = "SELECT COUNT(*) FROM AutoWatchRules;";
        var ruleCount = Convert.ToInt64(countCmd.ExecuteScalar());

        if (ruleCount == 0)
        {
            var vaultRoot = DefaultStudyVaultRoot;
            var defaults = new (string Name, string Pattern, string SubPath, int Order)[]
            {
                ("Physics - Optics", "physics+optics | ray optics | wave optics | optics", Path.Combine(vaultRoot, "Physics", "Optics"), 1),
                ("Physics - DPP", "physics+dpp | dpp+phy", Path.Combine(vaultRoot, "Physics", "DPP"), 2),
                ("Physics - Notes", "physics | electrostatics | kinematics | magnetism", Path.Combine(vaultRoot, "Physics", "Notes"), 3),
                ("Chemistry", "chemistry | organic | inorganic | mole concept", Path.Combine(vaultRoot, "Chemistry"), 4),
                ("Mathematics", "maths | mathematics | calculus | integration | matrix", Path.Combine(vaultRoot, "Maths"), 5),
                ("UP Board / Class 12 Hindi", "up board+hindi | class 12+hindi | hindi", Path.Combine(vaultRoot, "Board", "Hindi"), 6)
            };

            foreach (var r in defaults)
            {
                using var ins = connection.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO AutoWatchRules (WatchPath, DestinationPath, Pattern, RuleType, IsEnabled, CreatedUtc, RuleName, SortOrder)
                    VALUES ('*', $dest, $pattern, 'Move', 1, $created, $name, $order);
                    """;
                ins.Parameters.AddWithValue("$dest", r.SubPath);
                ins.Parameters.AddWithValue("$pattern", r.Pattern);
                ins.Parameters.AddWithValue("$created", now);
                ins.Parameters.AddWithValue("$name", r.Name);
                ins.Parameters.AddWithValue("$order", r.Order);
                ins.ExecuteNonQuery();
            }
        }

        UpsertSetting(connection, tx, KeyPhase2Seeded, "1", now);
        tx.Commit();
    }

    public AppSettings LoadSettings()
    {
        var settings = new AppSettings();
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Key, Value FROM Settings;";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0);
            var value = reader.GetString(1);

            switch (key)
            {
                case KeyTheme when Enum.TryParse<AppTheme>(value, true, out var theme):
                    settings.Theme = theme;
                    break;
                case KeyBackdrop when Enum.TryParse<BackdropMode>(value, true, out var backdrop):
                    settings.Backdrop = backdrop;
                    break;
                case KeyUiScale when int.TryParse(value, out var scale):
                    settings.UiScalePercent = Math.Clamp(scale, AppSettings.MinUiScalePercent, AppSettings.MaxUiScalePercent);
                    break;
                case KeyThumbSize when int.TryParse(value, out var thumb):
                    settings.ThumbnailSizePx = Math.Clamp(thumb, AppSettings.MinThumbnailSizePx, AppSettings.MaxThumbnailSizePx);
                    break;
                case KeyViewMode when Enum.TryParse<ExplorerViewMode>(value, true, out var mode):
                    settings.ViewMode = mode;
                    break;
                case KeyLayoutMode when Enum.TryParse<AppLayoutMode>(value, true, out var layout):
                    settings.LayoutMode = layout;
                    break;
                case KeyAnimationSpeed when Enum.TryParse<AnimationSpeedMode>(value, true, out var anim):
                    settings.AnimationSpeed = anim;
                    break;
                case KeyCursorEffect when Enum.TryParse<CursorEffectMode>(value, true, out var cursor):
                    settings.CursorEffect = cursor;
                    break;
                case KeyAutoWatchEnabled when bool.TryParse(value, out var aw):
                    settings.AutoWatchEnabled = aw;
                    break;
                case KeyShowPreviewPane when bool.TryParse(value, out var preview):
                    settings.ShowPreviewPane = preview;
                    break;
                case KeyDefaultPdfZoom when int.TryParse(value, out var pdfZoom):
                    settings.DefaultPdfZoom = Math.Clamp(pdfZoom, AppSettings.MinPdfZoomPercent, AppSettings.MaxPdfZoomPercent);
                    break;
                case KeyPdfZoomStep when int.TryParse(value, out var zoomStep):
                    settings.PdfZoomStep = Math.Clamp(zoomStep, 5, 50);
                    break;
                case KeyReadingMode when Enum.TryParse<PdfReadingMode>(value, true, out var readingMode):
                    settings.ReadingMode = readingMode;
                    break;
                case KeyLastPath when !string.IsNullOrWhiteSpace(value):
                    settings.LastPath = value;
                    break;
            }
        }

        return settings;
    }

    public void SaveSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var tx = connection.BeginTransaction();
            var now = DateTime.UtcNow.ToString("O");

            UpsertSetting(connection, tx, KeyTheme, settings.Theme.ToString(), now);
            UpsertSetting(connection, tx, KeyBackdrop, settings.Backdrop.ToString(), now);
            UpsertSetting(connection, tx, KeyUiScale,
                Math.Clamp(settings.UiScalePercent, AppSettings.MinUiScalePercent, AppSettings.MaxUiScalePercent).ToString(), now);
            UpsertSetting(connection, tx, KeyThumbSize,
                Math.Clamp(settings.ThumbnailSizePx, AppSettings.MinThumbnailSizePx, AppSettings.MaxThumbnailSizePx).ToString(), now);
            UpsertSetting(connection, tx, KeyViewMode, settings.ViewMode.ToString(), now);
            UpsertSetting(connection, tx, KeyLayoutMode, settings.LayoutMode.ToString(), now);
            UpsertSetting(connection, tx, KeyAnimationSpeed, settings.AnimationSpeed.ToString(), now);
            UpsertSetting(connection, tx, KeyCursorEffect, settings.CursorEffect.ToString(), now);
            UpsertSetting(connection, tx, KeyAutoWatchEnabled, settings.AutoWatchEnabled.ToString(), now);
            UpsertSetting(connection, tx, KeyShowPreviewPane, settings.ShowPreviewPane.ToString(), now);
            UpsertSetting(connection, tx, KeyDefaultPdfZoom,
                Math.Clamp(settings.DefaultPdfZoom, AppSettings.MinPdfZoomPercent, AppSettings.MaxPdfZoomPercent).ToString(), now);
            UpsertSetting(connection, tx, KeyPdfZoomStep,
                Math.Clamp(settings.PdfZoomStep, 5, 50).ToString(), now);
            UpsertSetting(connection, tx, KeyReadingMode, settings.ReadingMode.ToString(), now);
            UpsertSetting(connection, tx, KeyLastPath, settings.LastPath, now);

            tx.Commit();
        }
    }

    public string? GetSetting(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Value FROM Settings WHERE Key = $key;";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SaveSetting(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var tx = connection.BeginTransaction();
            UpsertSetting(connection, tx, key, value, DateTime.UtcNow.ToString("O"));
            tx.Commit();
        }
    }

    // =========================================================================
    // Pinned Folders
    // =========================================================================

    public IReadOnlyList<PinnedFolder> GetPinnedFolders()
    {
        var list = new List<PinnedFolder>();
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Id, DisplayName, Path, SortOrder, CreatedUtc FROM PinnedFolders ORDER BY SortOrder ASC, Id ASC;";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new PinnedFolder
            {
                Id = reader.GetInt64(0),
                DisplayName = reader.GetString(1),
                Path = reader.GetString(2),
                SortOrder = reader.GetInt32(3),
                CreatedUtc = reader.GetString(4)
            });
        }

        return list;
    }

    public PinnedFolder? AddPinnedFolder(string displayName, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (normalized.Length == 2 && normalized[1] == ':')
        {
            normalized += Path.DirectorySeparatorChar;
        }

        var name = string.IsNullOrWhiteSpace(displayName)
            ? Path.GetFileName(normalized) is { Length: > 0 } leaf ? leaf : normalized
            : displayName.Trim();

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO PinnedFolders (DisplayName, Path, SortOrder, CreatedUtc)
                VALUES ($name, $path, (SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM PinnedFolders), $created)
                ON CONFLICT(Path) DO UPDATE SET DisplayName = excluded.DisplayName
                RETURNING Id, DisplayName, Path, SortOrder, CreatedUtc;
                """;
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$path", normalized);
            cmd.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("O"));

            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                return new PinnedFolder
                {
                    Id = reader.GetInt64(0),
                    DisplayName = reader.GetString(1),
                    Path = reader.GetString(2),
                    SortOrder = reader.GetInt32(3),
                    CreatedUtc = reader.GetString(4)
                };
            }
        }

        return null;
    }

    public void RemovePinnedFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string normalized;
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch
        {
            normalized = path.TrimEnd('\\', '/');
        }

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM PinnedFolders WHERE Path = $path COLLATE NOCASE;";
            cmd.Parameters.AddWithValue("$path", normalized);
            cmd.ExecuteNonQuery();
        }
    }

    public void UpdatePinnedFolderPath(string oldPath, string newPath)
    {
        if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath))
        {
            return;
        }

        string normalized;
        string normalizedOld;
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(newPath));
            normalizedOld = Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldPath));
        }
        catch
        {
            return;
        }

        var name = Path.GetFileName(normalized) is { Length: > 0 } leaf ? leaf : normalized;

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE PinnedFolders SET Path = $newPath, DisplayName = $name WHERE Path = $oldPath COLLATE NOCASE;";
            cmd.Parameters.AddWithValue("$newPath", normalized);
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$oldPath", normalizedOld);
            cmd.ExecuteNonQuery();
        }
    }

    // =========================================================================
    // Auto-Watch Rules, Sources & History
    // =========================================================================

    public IReadOnlyList<AutoWatchRule> GetAutoWatchRules()
    {
        var list = new List<AutoWatchRule>();
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id, RuleName, WatchPath, Pattern, DestinationPath, SortOrder, IsEnabled, CreatedUtc
            FROM AutoWatchRules
            ORDER BY SortOrder ASC, Id ASC;
            """;

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new AutoWatchRule
            {
                Id = reader.GetInt64(0),
                RuleName = reader.GetString(1),
                WatchPath = reader.GetString(2),
                KeywordPattern = reader.GetString(3),
                DestinationPath = reader.GetString(4),
                SortOrder = reader.GetInt32(5),
                IsEnabled = reader.GetInt32(6) != 0,
                CreatedUtc = reader.GetString(7)
            });
        }

        return list;
    }

    public AutoWatchRule SaveAutoWatchRule(AutoWatchRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            var now = DateTime.UtcNow.ToString("O");

            if (rule.Id <= 0)
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO AutoWatchRules (WatchPath, DestinationPath, Pattern, RuleType, IsEnabled, CreatedUtc, RuleName, SortOrder)
                    VALUES ($watch, $dest, $pattern, 'Move', $enabled, $created, $name,
                        COALESCE((SELECT MAX(SortOrder) + 1 FROM AutoWatchRules), 1))
                    RETURNING Id, SortOrder;
                    """;
                cmd.Parameters.AddWithValue("$watch", string.IsNullOrWhiteSpace(rule.WatchPath) ? "*" : rule.WatchPath);
                cmd.Parameters.AddWithValue("$dest", rule.DestinationPath.Trim());
                cmd.Parameters.AddWithValue("$pattern", rule.KeywordPattern.Trim());
                cmd.Parameters.AddWithValue("$enabled", rule.IsEnabled ? 1 : 0);
                cmd.Parameters.AddWithValue("$created", now);
                cmd.Parameters.AddWithValue("$name", rule.RuleName.Trim());

                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    rule.Id = reader.GetInt64(0);
                    rule.SortOrder = reader.GetInt32(1);
                    rule.CreatedUtc = now;
                }
            }
            else
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = """
                    UPDATE AutoWatchRules
                    SET RuleName = $name,
                        WatchPath = $watch,
                        Pattern = $pattern,
                        DestinationPath = $dest,
                        SortOrder = $order,
                        IsEnabled = $enabled
                    WHERE Id = $id;
                    """;
                cmd.Parameters.AddWithValue("$id", rule.Id);
                cmd.Parameters.AddWithValue("$name", rule.RuleName.Trim());
                cmd.Parameters.AddWithValue("$watch", string.IsNullOrWhiteSpace(rule.WatchPath) ? "*" : rule.WatchPath);
                cmd.Parameters.AddWithValue("$pattern", rule.KeywordPattern.Trim());
                cmd.Parameters.AddWithValue("$dest", rule.DestinationPath.Trim());
                cmd.Parameters.AddWithValue("$order", rule.SortOrder);
                cmd.Parameters.AddWithValue("$enabled", rule.IsEnabled ? 1 : 0);
                cmd.ExecuteNonQuery();
            }

            return rule;
        }
    }

    public void UpdateAutoWatchRuleOrder(IReadOnlyList<long> orderedRuleIds)
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var tx = connection.BeginTransaction();
            for (int i = 0; i < orderedRuleIds.Count; i++)
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE AutoWatchRules SET SortOrder = $order WHERE Id = $id;";
                cmd.Parameters.AddWithValue("$order", i + 1);
                cmd.Parameters.AddWithValue("$id", orderedRuleIds[i]);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void DeleteAutoWatchRule(long id)
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM AutoWatchRules WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<AutoWatchSource> GetAutoWatchSources()
    {
        var list = new List<AutoWatchSource>();
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Id, FolderPath, IsEnabled, CreatedUtc FROM AutoWatchSources ORDER BY Id ASC;";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new AutoWatchSource
            {
                Id = reader.GetInt64(0),
                FolderPath = reader.GetString(1),
                IsEnabled = reader.GetInt32(2) != 0,
                CreatedUtc = reader.GetString(3)
            });
        }
        return list;
    }

    public AutoWatchSource? AddAutoWatchSource(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return null;
        }

        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO AutoWatchSources (FolderPath, IsEnabled, CreatedUtc)
                VALUES ($path, 1, $created)
                ON CONFLICT(FolderPath) DO UPDATE SET IsEnabled = 1
                RETURNING Id, FolderPath, IsEnabled, CreatedUtc;
                """;
            cmd.Parameters.AddWithValue("$path", normalized);
            cmd.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("O"));

            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                return new AutoWatchSource
                {
                    Id = reader.GetInt64(0),
                    FolderPath = reader.GetString(1),
                    IsEnabled = reader.GetInt32(2) != 0,
                    CreatedUtc = reader.GetString(3)
                };
            }
        }
        return null;
    }

    public void RemoveAutoWatchSource(long id)
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM AutoWatchSources WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public AutoWatchHistoryEntry AddAutoWatchHistory(string originalPath, string destinationPath, string ruleName)
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            var now = DateTime.UtcNow.ToString("O");
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO AutoWatchHistory (OriginalPath, DestinationPath, RuleName, MovedUtc, IsUndone)
                VALUES ($orig, $dest, $rule, $moved, 0)
                RETURNING Id;
                """;
            cmd.Parameters.AddWithValue("$orig", originalPath);
            cmd.Parameters.AddWithValue("$dest", destinationPath);
            cmd.Parameters.AddWithValue("$rule", ruleName);
            cmd.Parameters.AddWithValue("$moved", now);

            var id = Convert.ToInt64(cmd.ExecuteScalar());
            return new AutoWatchHistoryEntry
            {
                Id = id,
                OriginalPath = originalPath,
                DestinationPath = destinationPath,
                RuleName = ruleName,
                MovedUtc = now,
                IsUndone = false
            };
        }
    }

    public IReadOnlyList<AutoWatchHistoryEntry> GetAutoWatchHistory(int limit = 100)
    {
        var list = new List<AutoWatchHistoryEntry>();
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id, OriginalPath, DestinationPath, RuleName, MovedUtc, IsUndone
            FROM AutoWatchHistory
            ORDER BY Id DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new AutoWatchHistoryEntry
            {
                Id = reader.GetInt64(0),
                OriginalPath = reader.GetString(1),
                DestinationPath = reader.GetString(2),
                RuleName = reader.GetString(3),
                MovedUtc = reader.GetString(4),
                IsUndone = reader.GetInt32(5) != 0
            });
        }
        return list;
    }

    public AutoWatchHistoryEntry? GetAutoWatchHistoryById(long id)
    {
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id, OriginalPath, DestinationPath, RuleName, MovedUtc, IsUndone
            FROM AutoWatchHistory
            WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", id);

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            return new AutoWatchHistoryEntry
            {
                Id = reader.GetInt64(0),
                OriginalPath = reader.GetString(1),
                DestinationPath = reader.GetString(2),
                RuleName = reader.GetString(3),
                MovedUtc = reader.GetString(4),
                IsUndone = reader.GetInt32(5) != 0
            };
        }
        return null;
    }

    public void MarkAutoWatchHistoryUndone(long id)
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE AutoWatchHistory SET IsUndone = 1 WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    // =========================================================================
    // File Tags & File Notes
    // =========================================================================

    public IReadOnlyList<FileTagEntry> GetTagsForFile(string filePath)
    {
        var list = new List<FileTagEntry>();
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Id, FilePath, TagName, ColorHex, CreatedUtc FROM FileTags WHERE FilePath = $path COLLATE NOCASE ORDER BY Id ASC;";
        cmd.Parameters.AddWithValue("$path", filePath);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new FileTagEntry
            {
                Id = reader.GetInt64(0),
                FilePath = reader.GetString(1),
                TagName = reader.GetString(2),
                ColorHex = reader.IsDBNull(3) ? "#60A5FA" : reader.GetString(3),
                CreatedUtc = reader.GetString(4)
            });
        }
        return list;
    }

    public IReadOnlyList<string> GetFilesByTag(string tagName)
    {
        var list = new List<string>();
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT FilePath FROM FileTags WHERE TagName = $tag COLLATE NOCASE ORDER BY CreatedUtc DESC;";
        cmd.Parameters.AddWithValue("$tag", tagName);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(reader.GetString(0));
        }
        return list;
    }

    public Dictionary<string, List<FileTagEntry>> GetTagsMapForPaths(IEnumerable<string> paths)
    {
        var map = new Dictionary<string, List<FileTagEntry>>(StringComparer.OrdinalIgnoreCase);
        var wantedList = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (wantedList.Count == 0)
        {
            return map;
        }

        using var connection = OpenConfiguredConnection();
        const int ChunkSize = 400;
        for (int offset = 0; offset < wantedList.Count; offset += ChunkSize)
        {
            int count = Math.Min(ChunkSize, wantedList.Count - offset);
            using var cmd = connection.CreateCommand();
            var paramNames = new string[count];
            for (int i = 0; i < count; i++)
            {
                string pname = $"$p{i}";
                paramNames[i] = pname;
                cmd.Parameters.AddWithValue(pname, wantedList[offset + i]);
            }

            cmd.CommandText = $"SELECT Id, FilePath, TagName, ColorHex, CreatedUtc FROM FileTags WHERE FilePath COLLATE NOCASE IN ({string.Join(", ", paramNames)});";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var fp = reader.GetString(1);
                if (!map.TryGetValue(fp, out var list))
                {
                    list = new List<FileTagEntry>();
                    map[fp] = list;
                }
                list.Add(new FileTagEntry
                {
                    Id = reader.GetInt64(0),
                    FilePath = fp,
                    TagName = reader.GetString(2),
                    ColorHex = reader.IsDBNull(3) ? "#60A5FA" : reader.GetString(3),
                    CreatedUtc = reader.GetString(4)
                });
            }
        }
        return map;
    }

    public void ToggleFileTag(string filePath, string tagName, string colorHex)
    {
        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(tagName)) return;

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var begin = connection.CreateCommand();
            begin.CommandText = "BEGIN IMMEDIATE;";
            begin.ExecuteNonQuery();

            try
            {
                int deleted;
                using (var del = connection.CreateCommand())
                {
                    del.CommandText = "DELETE FROM FileTags WHERE FilePath = $path COLLATE NOCASE AND TagName = $tag COLLATE NOCASE;";
                    del.Parameters.AddWithValue("$path", filePath);
                    del.Parameters.AddWithValue("$tag", tagName);
                    deleted = del.ExecuteNonQuery();
                }

                if (deleted == 0)
                {
                    using var ins = connection.CreateCommand();
                    ins.CommandText = """
                        INSERT INTO FileTags (FilePath, TagName, ColorHex, CreatedUtc)
                        VALUES ($path, $tag, $color, $created);
                        """;
                    ins.Parameters.AddWithValue("$path", filePath);
                    ins.Parameters.AddWithValue("$tag", tagName);
                    ins.Parameters.AddWithValue("$color", colorHex);
                    ins.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("O"));
                    ins.ExecuteNonQuery();
                }

                using var commit = connection.CreateCommand();
                commit.CommandText = "COMMIT;";
                commit.ExecuteNonQuery();
            }
            catch
            {
                try
                {
                    using var rollback = connection.CreateCommand();
                    rollback.CommandText = "ROLLBACK;";
                    rollback.ExecuteNonQuery();
                }
                catch { }
                throw;
            }
        }
    }

    public void UpdateTagAndNotePath(string oldPath, string newPath)
    {
        if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath)) return;

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var tx = connection.BeginTransaction();

            void Exec(string sql)
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$new", newPath);
                cmd.Parameters.AddWithValue("$old", oldPath);
                cmd.ExecuteNonQuery();
            }

            Exec("UPDATE OR IGNORE FileTags SET FilePath = $new WHERE FilePath = $old COLLATE NOCASE;");
            Exec("DELETE FROM FileTags WHERE FilePath = $old COLLATE NOCASE;");

            Exec("UPDATE OR IGNORE FileNotes SET FilePath = $new WHERE FilePath = $old COLLATE NOCASE;");
            Exec("DELETE FROM FileNotes WHERE FilePath = $old COLLATE NOCASE;");

            Exec("UPDATE OR IGNORE PdfReadingState SET FilePath = $new WHERE FilePath = $old COLLATE NOCASE;");
            Exec("DELETE FROM PdfReadingState WHERE FilePath = $old COLLATE NOCASE;");

            Exec("UPDATE OR IGNORE PdfBookmarks SET FilePath = $new WHERE FilePath = $old COLLATE NOCASE;");
            Exec("DELETE FROM PdfBookmarks WHERE FilePath = $old COLLATE NOCASE;");

            Exec("UPDATE OR IGNORE PdfNotes SET FilePath = $new WHERE FilePath = $old COLLATE NOCASE;");
            Exec("DELETE FROM PdfNotes WHERE FilePath = $old COLLATE NOCASE;");

            Exec("UPDATE OR IGNORE PdfIndexedFiles SET FilePath = $new WHERE FilePath = $old COLLATE NOCASE;");
            Exec("DELETE FROM PdfIndexedFiles WHERE FilePath = $old COLLATE NOCASE;");

            Exec("UPDATE PdfContentIndex SET FilePath = $new WHERE FilePath = $old COLLATE NOCASE;");

            tx.Commit();
        }
    }

    public string GetFileNote(string filePath)
    {
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT NoteText FROM FileNotes WHERE FilePath = $path COLLATE NOCASE;";
        cmd.Parameters.AddWithValue("$path", filePath);
        return cmd.ExecuteScalar() as string ?? string.Empty;
    }

    public void SaveFileNote(string filePath, string noteText)
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            if (string.IsNullOrWhiteSpace(noteText))
            {
                using var del = connection.CreateCommand();
                del.CommandText = "DELETE FROM FileNotes WHERE FilePath = $path COLLATE NOCASE;";
                del.Parameters.AddWithValue("$path", filePath);
                del.ExecuteNonQuery();
                return;
            }

            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO FileNotes (FilePath, NoteText, UpdatedUtc)
                VALUES ($path, $note, $updated)
                ON CONFLICT(FilePath) DO UPDATE SET
                    NoteText = excluded.NoteText,
                    UpdatedUtc = excluded.UpdatedUtc;
                """;
            cmd.Parameters.AddWithValue("$path", filePath);
            cmd.Parameters.AddWithValue("$note", noteText);
            cmd.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    // =========================================================================
    // Spotlight FTS5 Index
    // =========================================================================

    public void ReplaceSpotlightIndex(IEnumerable<SpotlightSearchResult> entries)
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var tx = connection.BeginTransaction();

            using (var clear = connection.CreateCommand())
            {
                clear.Transaction = tx;
                clear.CommandText = "DELETE FROM SpotlightIndex;";
                clear.ExecuteNonQuery();
            }

            foreach (var entry in entries)
            {
                using var ins = connection.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = _spotlightFts5
                    ? "INSERT INTO SpotlightIndex (FileName, FullPath, VaultName, Kind, SizeBytes) VALUES ($fn, $fp, $vn, $kind, $sz);"
                    : "INSERT OR REPLACE INTO SpotlightIndex (FileName, FullPath, VaultName, Kind, SizeBytes) VALUES ($fn, $fp, $vn, $kind, $sz);";
                ins.Parameters.AddWithValue("$fn", entry.FileName);
                ins.Parameters.AddWithValue("$fp", entry.FullPath);
                ins.Parameters.AddWithValue("$vn", entry.VaultName);
                ins.Parameters.AddWithValue("$kind", entry.Kind);
                ins.Parameters.AddWithValue("$sz", entry.SizeBytes);
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    private static string EscapeLikePattern(string input) =>
        input.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    public IReadOnlyList<SpotlightSearchResult> QuerySpotlightIndex(string query, int limit = 40)
    {
        var results = new List<SpotlightSearchResult>();
        if (string.IsNullOrWhiteSpace(query) || limit <= 0)
        {
            return results;
        }
        int safeLimit = Math.Clamp(limit, 1, 200);

        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();

        if (_spotlightFts5)
        {
            var tokens = query.Split(new[] { ' ', '\t', '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries)
                .Take(16)
                .ToArray();
            if (tokens.Length == 0)
            {
                return results;
            }

            var ftsQuery = string.Join(" AND ", tokens.Select(t => $"\"{t.Replace("\"", "\"\"")}\"*"));
            cmd.CommandText = """
                SELECT FileName, FullPath, VaultName, Kind, SizeBytes
                FROM SpotlightIndex
                WHERE SpotlightIndex MATCH $q
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$q", ftsQuery);
            cmd.Parameters.AddWithValue("$limit", safeLimit);
        }
        else
        {
            cmd.CommandText = """
                SELECT FileName, FullPath, VaultName, Kind, SizeBytes
                FROM SpotlightIndex
                WHERE FileName LIKE $q ESCAPE '\' COLLATE NOCASE
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$q", $"%{EscapeLikePattern(query.Trim())}%");
            cmd.Parameters.AddWithValue("$limit", safeLimit);
        }

        try
        {
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                long sz = reader.GetInt64(4);
                results.Add(new SpotlightSearchResult
                {
                    FileName = reader.GetString(0),
                    FullPath = reader.GetString(1),
                    VaultName = reader.GetString(2),
                    Kind = reader.GetString(3),
                    SizeBytes = sz,
                    SizeDisplay = Services.FileSystemService.FormatBytesCompact(sz)
                });
            }
        }
        catch (SqliteException)
        {
            // Ignore malformed FTS token edge cases
        }

        return results;
    }

    // =========================================================================
    // Uranium Docs: PdfReadingState & PdfBookmarks
    // =========================================================================

    public PdfReadingState? GetPdfReadingState(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;

        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT FilePath, LastPageIndex, ZoomPercent, ZoomMode, ScrollOffsetY, ScrollOffsetRatio, TotalPages, LastOpenedUtc
            FROM PdfReadingState
            WHERE FilePath = $path COLLATE NOCASE;
            """;
        cmd.Parameters.AddWithValue("$path", filePath);

        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            if (!Enum.TryParse<PdfZoomMode>(reader.GetString(3), true, out var zoomMode) || !Enum.IsDefined(zoomMode))
            {
                zoomMode = PdfZoomMode.FitWidth;
            }
            double scrollY = reader.IsDBNull(4) ? 0.0 : reader.GetDouble(4);
            double ratio = reader.IsDBNull(5) ? 0.0 : reader.GetDouble(5);
            return new PdfReadingState
            {
                FilePath = reader.GetString(0),
                LastPageIndex = Math.Max(0, reader.GetInt32(1)),
                ZoomPercent = Math.Clamp(reader.GetInt32(2), AppSettings.MinPdfZoomPercent, AppSettings.MaxPdfZoomPercent),
                ZoomMode = zoomMode,
                ScrollOffsetY = double.IsFinite(scrollY) ? scrollY : 0.0,
                ScrollOffsetRatio = double.IsFinite(ratio) ? Math.Clamp(ratio, 0.0, 1.0) : 0.0,
                TotalPages = Math.Max(0, reader.GetInt32(6)),
                LastOpenedUtc = reader.GetString(7)
            };
        }

        return null;
    }

    public void SavePdfReadingState(PdfReadingState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(state.FilePath)) return;

        double safeScroll = double.IsFinite(state.ScrollOffsetY) ? state.ScrollOffsetY : 0.0;
        double safeRatio = double.IsFinite(state.ScrollOffsetRatio) ? Math.Clamp(state.ScrollOffsetRatio, 0.0, 1.0) : 0.0;

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO PdfReadingState (FilePath, LastPageIndex, ZoomPercent, ZoomMode, ScrollOffsetY, ScrollOffsetRatio, TotalPages, LastOpenedUtc)
                VALUES ($path, $page, $zoom, $mode, $scroll, $ratio, $total, $opened)
                ON CONFLICT(FilePath) DO UPDATE SET
                    LastPageIndex = excluded.LastPageIndex,
                    ZoomPercent = excluded.ZoomPercent,
                    ZoomMode = excluded.ZoomMode,
                    ScrollOffsetY = excluded.ScrollOffsetY,
                    ScrollOffsetRatio = excluded.ScrollOffsetRatio,
                    TotalPages = excluded.TotalPages,
                    LastOpenedUtc = excluded.LastOpenedUtc;
                """;
            cmd.Parameters.AddWithValue("$path", state.FilePath);
            cmd.Parameters.AddWithValue("$page", Math.Max(0, state.LastPageIndex));
            cmd.Parameters.AddWithValue("$zoom", Math.Clamp(state.ZoomPercent, AppSettings.MinPdfZoomPercent, AppSettings.MaxPdfZoomPercent));
            cmd.Parameters.AddWithValue("$mode", state.ZoomMode.ToString());
            cmd.Parameters.AddWithValue("$scroll", safeScroll);
            cmd.Parameters.AddWithValue("$ratio", safeRatio);
            cmd.Parameters.AddWithValue("$total", Math.Max(0, state.TotalPages));
            cmd.Parameters.AddWithValue("$opened", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<PdfReadingState> GetRecentPdfStates(int limit = 20)
    {
        if (limit <= 0) return Array.Empty<PdfReadingState>();
        int safeLimit = Math.Clamp(limit, 1, 200);
        var candidates = new List<PdfReadingState>();

        using (var connection = OpenConfiguredConnection())
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT FilePath, LastPageIndex, ZoomPercent, ZoomMode, ScrollOffsetY, ScrollOffsetRatio, TotalPages, LastOpenedUtc
                FROM PdfReadingState
                ORDER BY LastOpenedUtc DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", safeLimit * 3);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!Enum.TryParse<PdfZoomMode>(reader.GetString(3), true, out var zoomMode) || !Enum.IsDefined(zoomMode))
                {
                    zoomMode = PdfZoomMode.FitWidth;
                }
                double scrollY = reader.IsDBNull(4) ? 0.0 : reader.GetDouble(4);
                double ratio = reader.IsDBNull(5) ? 0.0 : reader.GetDouble(5);
                candidates.Add(new PdfReadingState
                {
                    FilePath = reader.GetString(0),
                    LastPageIndex = Math.Max(0, reader.GetInt32(1)),
                    ZoomPercent = Math.Clamp(reader.GetInt32(2), AppSettings.MinPdfZoomPercent, AppSettings.MaxPdfZoomPercent),
                    ZoomMode = zoomMode,
                    ScrollOffsetY = double.IsFinite(scrollY) ? scrollY : 0.0,
                    ScrollOffsetRatio = double.IsFinite(ratio) ? Math.Clamp(ratio, 0.0, 1.0) : 0.0,
                    TotalPages = Math.Max(0, reader.GetInt32(6)),
                    LastOpenedUtc = reader.GetString(7)
                });
            }
        }

        // Perform filesystem existence check after closing SQLite reader
        var list = new List<PdfReadingState>(safeLimit);
        foreach (var state in candidates)
        {
            if (File.Exists(state.FilePath))
            {
                list.Add(state);
                if (list.Count >= safeLimit) break;
            }
        }

        return list;
    }

    public void ClearPdfReadingStates()
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM PdfReadingState;";
            cmd.ExecuteNonQuery();
        }
    }

    // =========================================================================
    // Uranium Docs: Pinned Chapter Folders, Per-PDF Notes & Extended UI Prefs
    // =========================================================================

    public IReadOnlyList<PdfChapterFolder> GetPdfChapterFolders()
    {
        var list = new List<PdfChapterFolder>();
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id, Name, FolderPath, Icon, IsPinned, SortOrder, CreatedUtc
            FROM PdfChapterFolders
            ORDER BY IsPinned DESC, SortOrder ASC, CreatedUtc DESC;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new PdfChapterFolder
            {
                Id = reader.GetString(0),
                Name = reader.GetString(1),
                FolderPath = reader.GetString(2),
                Icon = reader.GetString(3),
                IsPinned = reader.GetInt32(4) != 0,
                SortOrder = reader.GetInt32(5),
                CreatedUtc = reader.GetString(6)
            });
        }
        return list;
    }

    public void UpsertPdfChapterFolder(PdfChapterFolder folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (string.IsNullOrWhiteSpace(folder.Id))
        {
            folder.Id = Guid.NewGuid().ToString("N");
        }

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO PdfChapterFolders (Id, Name, FolderPath, Icon, IsPinned, SortOrder, CreatedUtc)
                VALUES ($id, $name, $path, $icon, $pinned, $order, $created)
                ON CONFLICT(Id) DO UPDATE SET
                    Name = excluded.Name,
                    FolderPath = excluded.FolderPath,
                    Icon = excluded.Icon,
                    IsPinned = excluded.IsPinned,
                    SortOrder = excluded.SortOrder;
                """;
            cmd.Parameters.AddWithValue("$id", folder.Id);
            cmd.Parameters.AddWithValue("$name", folder.Name.Trim());
            cmd.Parameters.AddWithValue("$path", folder.FolderPath.Trim());
            cmd.Parameters.AddWithValue("$icon", string.IsNullOrWhiteSpace(folder.Icon) ? "📘" : folder.Icon.Trim());
            cmd.Parameters.AddWithValue("$pinned", folder.IsPinned ? 1 : 0);
            cmd.Parameters.AddWithValue("$order", folder.SortOrder);
            cmd.Parameters.AddWithValue("$created", string.IsNullOrWhiteSpace(folder.CreatedUtc) ? DateTime.UtcNow.ToString("O") : folder.CreatedUtc);
            cmd.ExecuteNonQuery();
        }
    }

    public void SetPdfChapterFolderPinned(string id, bool isPinned)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE PdfChapterFolders SET IsPinned = $pinned WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$pinned", isPinned ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public void DeletePdfChapterFolder(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM PdfChapterFolders WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public string GetPdfNote(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return string.Empty;
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Content FROM PdfNotes WHERE FilePath = $path COLLATE NOCASE;";
        cmd.Parameters.AddWithValue("$path", filePath);
        return cmd.ExecuteScalar() as string ?? string.Empty;
    }

    public void SavePdfNote(string filePath, string content)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO PdfNotes (FilePath, Content, UpdatedUtc)
                VALUES ($path, $content, $updated)
                ON CONFLICT(FilePath) DO UPDATE SET
                    Content = excluded.Content,
                    UpdatedUtc = excluded.UpdatedUtc;
                """;
            cmd.Parameters.AddWithValue("$path", filePath);
            cmd.Parameters.AddWithValue("$content", content ?? string.Empty);
            cmd.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    public UraniumDocsPreferences LoadUraniumPreferences()
    {
        var prefs = new UraniumDocsPreferences();
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Key, Value FROM Settings;";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0);
            var val = reader.GetString(1);
            switch (key)
            {
                case "ThemeId" when !string.IsNullOrWhiteSpace(val):
                    prefs.ThemeId = val;
                    break;
                case "AccentId" when !string.IsNullOrWhiteSpace(val):
                    prefs.AccentId = val;
                    break;
                case "BackdropMaterial" when !string.IsNullOrWhiteSpace(val):
                    prefs.BackdropMaterial = val;
                    break;
                case "PopupBlurRadius" when int.TryParse(val, out var blur):
                    prefs.PopupBlurRadius = Math.Clamp(blur, 0, 40);
                    break;
                case "GlassOpacity" when int.TryParse(val, out var opacity):
                    prefs.GlassOpacity = Math.Clamp(opacity, 55, 98);
                    break;
                case "PopupGlowEnabled" when bool.TryParse(val, out var glow):
                    prefs.PopupGlowEnabled = glow;
                    break;
                case "AutoHibernateSeconds" when int.TryParse(val, out var hib):
                    prefs.AutoHibernateSeconds = Math.Max(0, hib);
                    break;
                case "TileRenderThreshold" when int.TryParse(val, out var tile):
                    prefs.TileRenderThreshold = Math.Clamp(tile, 125, 200);
                    break;
                case "FsTimerAutoShow" when bool.TryParse(val, out var autoShow):
                    prefs.FsTimerAutoShow = autoShow;
                    break;
                case "FsTimerPosition" when !string.IsNullOrWhiteSpace(val):
                    prefs.FsTimerPosition = val;
                    break;
                case "FsTimerCustomX" when double.TryParse(val, System.Globalization.CultureInfo.InvariantCulture, out var cx):
                    prefs.FsTimerCustomX = cx;
                    break;
                case "FsTimerCustomY" when double.TryParse(val, System.Globalization.CultureInfo.InvariantCulture, out var cy):
                    prefs.FsTimerCustomY = cy;
                    break;
                case "FsTimerCompact" when bool.TryParse(val, out var compact):
                    prefs.FsTimerCompact = compact;
                    break;
                case "FsTimerGhost" when bool.TryParse(val, out var ghost):
                    prefs.FsTimerGhost = ghost;
                    break;
            }
        }
        return prefs;
    }

    public void SaveUraniumPreferences(UraniumDocsPreferences prefs)
    {
        ArgumentNullException.ThrowIfNull(prefs);
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var tx = connection.BeginTransaction();
            var now = DateTime.UtcNow.ToString("O");

            UpsertSetting(connection, tx, "ThemeId", prefs.ThemeId, now);
            UpsertSetting(connection, tx, "AccentId", prefs.AccentId, now);
            UpsertSetting(connection, tx, "BackdropMaterial", prefs.BackdropMaterial, now);
            UpsertSetting(connection, tx, "PopupBlurRadius", Math.Clamp(prefs.PopupBlurRadius, 0, 40).ToString(), now);
            UpsertSetting(connection, tx, "GlassOpacity", Math.Clamp(prefs.GlassOpacity, 55, 98).ToString(), now);
            UpsertSetting(connection, tx, "PopupGlowEnabled", prefs.PopupGlowEnabled.ToString(), now);
            UpsertSetting(connection, tx, "AutoHibernateSeconds", Math.Max(0, prefs.AutoHibernateSeconds).ToString(), now);
            UpsertSetting(connection, tx, "TileRenderThreshold", Math.Clamp(prefs.TileRenderThreshold, 125, 200).ToString(), now);
            UpsertSetting(connection, tx, "FsTimerAutoShow", prefs.FsTimerAutoShow.ToString(), now);
            UpsertSetting(connection, tx, "FsTimerPosition", prefs.FsTimerPosition, now);
            UpsertSetting(connection, tx, "FsTimerCustomX", prefs.FsTimerCustomX.ToString(System.Globalization.CultureInfo.InvariantCulture), now);
            UpsertSetting(connection, tx, "FsTimerCustomY", prefs.FsTimerCustomY.ToString(System.Globalization.CultureInfo.InvariantCulture), now);
            UpsertSetting(connection, tx, "FsTimerCompact", prefs.FsTimerCompact.ToString(), now);
            UpsertSetting(connection, tx, "FsTimerGhost", prefs.FsTimerGhost.ToString(), now);

            tx.Commit();
        }
    }

    public IReadOnlyList<PdfBookmarkEntry> GetPdfBookmarks(string filePath)
    {
        var list = new List<PdfBookmarkEntry>();
        if (string.IsNullOrWhiteSpace(filePath)) return list;

        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id, FilePath, PageIndex, Title, CreatedUtc
            FROM PdfBookmarks
            WHERE FilePath = $path COLLATE NOCASE
            ORDER BY PageIndex ASC;
            """;
        cmd.Parameters.AddWithValue("$path", filePath);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new PdfBookmarkEntry
            {
                Id = reader.GetInt64(0),
                FilePath = reader.GetString(1),
                PageIndex = reader.GetInt32(2),
                Title = reader.GetString(3),
                CreatedUtc = reader.GetString(4)
            });
        }
        return list;
    }

    public bool TogglePdfBookmark(string filePath, int pageIndex, string? title = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || pageIndex < 0) return false;

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var begin = connection.CreateCommand();
            begin.CommandText = "BEGIN IMMEDIATE;";
            begin.ExecuteNonQuery();

            try
            {
                int deleted;
                using (var del = connection.CreateCommand())
                {
                    del.CommandText = "DELETE FROM PdfBookmarks WHERE FilePath = $path COLLATE NOCASE AND PageIndex = $page;";
                    del.Parameters.AddWithValue("$path", filePath);
                    del.Parameters.AddWithValue("$page", pageIndex);
                    deleted = del.ExecuteNonQuery();
                }

                bool added = false;
                if (deleted == 0)
                {
                    using var ins = connection.CreateCommand();
                    ins.CommandText = """
                        INSERT INTO PdfBookmarks (FilePath, PageIndex, Title, CreatedUtc)
                        VALUES ($path, $page, $title, $created);
                        """;
                    ins.Parameters.AddWithValue("$path", filePath);
                    ins.Parameters.AddWithValue("$page", pageIndex);
                    ins.Parameters.AddWithValue("$title", string.IsNullOrWhiteSpace(title) ? $"Page {pageIndex + 1}" : title.Trim());
                    ins.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("O"));
                    ins.ExecuteNonQuery();
                    added = true;
                }

                using var commit = connection.CreateCommand();
                commit.CommandText = "COMMIT;";
                commit.ExecuteNonQuery();
                return added;
            }
            catch
            {
                try
                {
                    using var rollback = connection.CreateCommand();
                    rollback.CommandText = "ROLLBACK;";
                    rollback.ExecuteNonQuery();
                }
                catch { }
                throw;
            }
        }
    }

    public void RemovePdfBookmark(long id)
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM PdfBookmarks WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public static Dictionary<int, int> BuildDeletePageMap(int totalPages, IReadOnlyCollection<int> deletedZeroBasedIndices)
    {
        var map = new Dictionary<int, int>();
        if (totalPages <= 0) return map;

        var deleted = deletedZeroBasedIndices
            .Where(i => i >= 0 && i < totalPages)
            .ToHashSet();

        int newIndex = 0;
        for (int oldIndex = 0; oldIndex < totalPages; oldIndex++)
        {
            if (deleted.Contains(oldIndex)) continue;
            map[oldIndex] = newIndex++;
        }
        return map;
    }

    public static Dictionary<int, int> BuildReorderPageMap(IReadOnlyList<int> newOrderZeroBased)
    {
        var map = new Dictionary<int, int>();
        for (int newIndex = 0; newIndex < newOrderZeroBased.Count; newIndex++)
        {
            int oldIndex = newOrderZeroBased[newIndex];
            if (oldIndex >= 0 && !map.ContainsKey(oldIndex))
            {
                map[oldIndex] = newIndex;
            }
        }
        return map;
    }

    public static Dictionary<int, int> BuildInsertPageMap(int totalPages, int insertAtZeroBased, int insertedCount)
    {
        var map = new Dictionary<int, int>();
        if (totalPages <= 0) return map;

        int insertAt = Math.Clamp(insertAtZeroBased, 0, totalPages);
        int delta = Math.Max(0, insertedCount);
        for (int oldIndex = 0; oldIndex < totalPages; oldIndex++)
        {
            map[oldIndex] = oldIndex >= insertAt ? oldIndex + delta : oldIndex;
        }
        return map;
    }

    /// <summary>
    /// Composes an existing disk-to-current page map with a new current-to-next step map.
    /// When <paramref name="existingMap"/> is null, identity 0..previousPageCount-1 is assumed.
    /// </summary>
    public static Dictionary<int, int> ComposePageMap(
        IReadOnlyDictionary<int, int>? existingMap,
        int previousPageCount,
        IReadOnlyDictionary<int, int> stepMap)
    {
        var composed = new Dictionary<int, int>();
        if (existingMap is null)
        {
            foreach (var (oldPage, newPage) in stepMap)
            {
                if (oldPage >= 0 && oldPage < previousPageCount && newPage >= 0)
                {
                    composed[oldPage] = newPage;
                }
            }
            return composed;
        }

        foreach (var (diskPage, curPage) in existingMap)
        {
            if (curPage >= 0 && stepMap.TryGetValue(curPage, out int nextPage) && nextPage >= 0)
            {
                composed[diskPage] = nextPage;
            }
        }
        return composed;
    }

    /// <summary>
    /// Projects bookmark entries through an old-to-new page index map without mutating the database.
    /// Entries whose old PageIndex is absent from <paramref name="oldToNewPageIndex"/> are omitted.
    /// Auto-generated titles ("Page N") are updated to match the new 1-based page number.
    /// </summary>
    public static List<PdfBookmarkEntry> ProjectBookmarks(
        IEnumerable<PdfBookmarkEntry> bookmarks,
        IReadOnlyDictionary<int, int> oldToNewPageIndex)
    {
        var remapped = new List<PdfBookmarkEntry>();
        var seenNewPages = new HashSet<int>();
        foreach (var row in bookmarks.OrderBy(b => b.PageIndex))
        {
            if (!oldToNewPageIndex.TryGetValue(row.PageIndex, out int newIndex) || newIndex < 0)
            {
                continue;
            }
            if (!seenNewPages.Add(newIndex))
            {
                continue;
            }

            string newTitle = string.Equals(row.Title, $"Page {row.PageIndex + 1}", StringComparison.OrdinalIgnoreCase)
                ? $"Page {newIndex + 1}"
                : row.Title;

            remapped.Add(new PdfBookmarkEntry
            {
                Id = row.Id,
                FilePath = row.FilePath,
                PageIndex = newIndex,
                Title = newTitle,
                CreatedUtc = row.CreatedUtc
            });
        }

        return remapped.OrderBy(r => r.PageIndex).ToList();
    }

    /// <summary>
    /// Atomically remaps or deletes PdfBookmarks rows for a file after page deletion, reordering, or insertion.
    /// Bookmarks whose old PageIndex is absent from <paramref name="oldToNewPageIndex"/> are removed.
    /// Auto-generated titles ("Page N") are updated to match the new 1-based page number.
    /// </summary>
    public int RemapPdfBookmarks(string filePath, IReadOnlyDictionary<int, int> oldToNewPageIndex)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return 0;

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var tx = connection.BeginTransaction();

            var existing = new List<PdfBookmarkEntry>();
            using (var selectCmd = connection.CreateCommand())
            {
                selectCmd.Transaction = tx;
                selectCmd.CommandText = """
                    SELECT Id, FilePath, PageIndex, Title, CreatedUtc
                    FROM PdfBookmarks
                    WHERE FilePath = $path COLLATE NOCASE
                    ORDER BY PageIndex ASC;
                    """;
                selectCmd.Parameters.AddWithValue("$path", filePath);

                using var reader = selectCmd.ExecuteReader();
                while (reader.Read())
                {
                    existing.Add(new PdfBookmarkEntry
                    {
                        Id = reader.GetInt64(0),
                        FilePath = reader.GetString(1),
                        PageIndex = reader.GetInt32(2),
                        Title = reader.GetString(3),
                        CreatedUtc = reader.GetString(4)
                    });
                }
            }

            if (existing.Count == 0)
            {
                tx.Commit();
                return 0;
            }

            var remapped = ProjectBookmarks(existing, oldToNewPageIndex);
            ReplacePdfBookmarksInTransaction(connection, tx, filePath, remapped);
            tx.Commit();
            return remapped.Count;
        }
    }

    /// <summary>
    /// Atomically replaces all PdfBookmarks rows for a file (used when pending in-tab bookmark edits
    /// are committed alongside a successful PDF save).
    /// </summary>
    public int ReplacePdfBookmarks(string filePath, IReadOnlyList<PdfBookmarkEntry> bookmarks)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return 0;

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var tx = connection.BeginTransaction();

            var deduped = new List<PdfBookmarkEntry>();
            var seenPages = new HashSet<int>();
            foreach (var row in bookmarks.OrderBy(b => b.PageIndex))
            {
                if (row.PageIndex < 0 || !seenPages.Add(row.PageIndex))
                {
                    continue;
                }
                deduped.Add(new PdfBookmarkEntry
                {
                    FilePath = filePath,
                    PageIndex = row.PageIndex,
                    Title = string.IsNullOrWhiteSpace(row.Title) ? $"Page {row.PageIndex + 1}" : row.Title.Trim(),
                    CreatedUtc = string.IsNullOrWhiteSpace(row.CreatedUtc) ? DateTime.UtcNow.ToString("O") : row.CreatedUtc
                });
            }

            ReplacePdfBookmarksInTransaction(connection, tx, filePath, deduped);
            tx.Commit();
            return deduped.Count;
        }
    }

    private static void ReplacePdfBookmarksInTransaction(
        SqliteConnection connection,
        SqliteTransaction tx,
        string filePath,
        IReadOnlyList<PdfBookmarkEntry> rows)
    {
        using (var deleteCmd = connection.CreateCommand())
        {
            deleteCmd.Transaction = tx;
            deleteCmd.CommandText = "DELETE FROM PdfBookmarks WHERE FilePath = $path COLLATE NOCASE;";
            deleteCmd.Parameters.AddWithValue("$path", filePath);
            deleteCmd.ExecuteNonQuery();
        }

        foreach (var row in rows.OrderBy(r => r.PageIndex))
        {
            using var insertCmd = connection.CreateCommand();
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO PdfBookmarks (FilePath, PageIndex, Title, CreatedUtc)
                VALUES ($path, $page, $title, $created);
                """;
            insertCmd.Parameters.AddWithValue("$path", filePath);
            insertCmd.Parameters.AddWithValue("$page", row.PageIndex);
            insertCmd.Parameters.AddWithValue("$title", row.Title);
            insertCmd.Parameters.AddWithValue("$created", row.CreatedUtc);
            insertCmd.ExecuteNonQuery();
        }
    }

    private static void UpsertSetting(
        SqliteConnection connection,
        SqliteTransaction tx,
        string key,
        string value,
        string updatedUtc)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO Settings (Key, Value, UpdatedUtc)
            VALUES ($key, $value, $updated)
            ON CONFLICT(Key) DO UPDATE SET
                Value = excluded.Value,
                UpdatedUtc = excluded.UpdatedUtc;
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$value", value);
        cmd.Parameters.AddWithValue("$updated", updatedUtc);
        cmd.ExecuteNonQuery();
    }

    private SqliteConnection OpenConfiguredConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();

            using var pragmaCmd = connection.CreateCommand();
            pragmaCmd.CommandText = """
                PRAGMA busy_timeout = 5000;
                PRAGMA cache_size = -4000;
                PRAGMA temp_store = FILE;
                PRAGMA synchronous = NORMAL;
                PRAGMA foreign_keys = ON;
                """;
            pragmaCmd.ExecuteNonQuery();

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // =========================================================================
    // Phase 5: Offline PDF Content Search (PdfIndexedFiles + PdfContentIndex FTS5)
    // =========================================================================

    public string? GetPdfIndexedFileWriteUtc(string filePath)
    {
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT LastWriteUtc FROM PdfIndexedFiles WHERE FilePath = $path COLLATE NOCASE;";
        cmd.Parameters.AddWithValue("$path", filePath);
        return cmd.ExecuteScalar() as string;
    }

    public void UpsertPdfContentPages(
        string filePath,
        string lastWriteUtc,
        int pageCount,
        IReadOnlyList<(int PageIndex, string PageText)> pages)
    {
        ArgumentNullException.ThrowIfNull(pages);
        string fileName = Path.GetFileName(filePath);
        string nowUtc = DateTime.UtcNow.ToString("O");

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var tx = connection.BeginTransaction();

            using (var del = connection.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM PdfContentIndex WHERE FilePath = $path COLLATE NOCASE;";
                del.Parameters.AddWithValue("$path", filePath);
                del.ExecuteNonQuery();
            }

            foreach (var (pageIndex, pageText) in pages)
            {
                if (string.IsNullOrWhiteSpace(pageText)) continue;
                using var ins = connection.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = _pdfContentFts5
                    ? "INSERT INTO PdfContentIndex (FilePath, FileName, PageIndex, PageText) VALUES ($fp, $fn, $pi, $pt);"
                    : "INSERT OR REPLACE INTO PdfContentIndex (FilePath, FileName, PageIndex, PageText) VALUES ($fp, $fn, $pi, $pt);";
                ins.Parameters.AddWithValue("$fp", filePath);
                ins.Parameters.AddWithValue("$fn", fileName);
                ins.Parameters.AddWithValue("$pi", pageIndex);
                ins.Parameters.AddWithValue("$pt", pageText);
                ins.ExecuteNonQuery();
            }

            using (var meta = connection.CreateCommand())
            {
                meta.Transaction = tx;
                meta.CommandText = """
                    INSERT INTO PdfIndexedFiles (FilePath, LastWriteUtc, PageCount, IndexedUtc)
                    VALUES ($fp, $lw, $pc, $iu)
                    ON CONFLICT(FilePath) DO UPDATE SET
                        LastWriteUtc = excluded.LastWriteUtc,
                        PageCount = excluded.PageCount,
                        IndexedUtc = excluded.IndexedUtc;
                    """;
                meta.Parameters.AddWithValue("$fp", filePath);
                meta.Parameters.AddWithValue("$lw", lastWriteUtc);
                meta.Parameters.AddWithValue("$pc", pageCount);
                meta.Parameters.AddWithValue("$iu", nowUtc);
                meta.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public (int IndexedFileCount, int IndexedPageCount) GetPdfContentIndexStats()
    {
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(PageCount), 0) FROM PdfIndexedFiles;";
        using var reader = cmd.ExecuteReader();
        if (reader.Read())
        {
            long pages = reader.GetInt64(1);
            return (reader.GetInt32(0), pages > int.MaxValue ? int.MaxValue : (int)pages);
        }
        return (0, 0);
    }

    public IReadOnlyList<PdfContentSearchResult> QueryPdfContentIndex(string query, int limit = 50)
    {
        var results = new List<PdfContentSearchResult>();
        if (string.IsNullOrWhiteSpace(query) || limit <= 0) return results;
        int safeLimit = Math.Clamp(limit, 1, 200);
        var candidates = new List<PdfContentSearchResult>();

        using (var connection = OpenConfiguredConnection())
        {
            using var cmd = connection.CreateCommand();

            if (_pdfContentFts5)
            {
                var tokens = query.Split(new[] { ' ', '\t', '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries)
                    .Take(16)
                    .ToArray();
                if (tokens.Length == 0) return results;

                string ftsQuery = string.Join(" AND ", tokens.Select(t => $"\"{t.Replace("\"", "\"\"")}\"*"));
                cmd.CommandText = """
                    SELECT c.FilePath, c.FileName, c.PageIndex,
                           COALESCE(f.PageCount, 0) AS TotalPages,
                           snippet(PdfContentIndex, 3, '', '', '...', 16) AS MatchSnippet
                    FROM PdfContentIndex c
                    LEFT JOIN PdfIndexedFiles f ON f.FilePath = c.FilePath COLLATE NOCASE
                    WHERE PdfContentIndex MATCH $q
                    LIMIT $limit;
                    """;
                cmd.Parameters.AddWithValue("$q", ftsQuery);
                cmd.Parameters.AddWithValue("$limit", safeLimit * 3);
            }
            else
            {
                cmd.CommandText = """
                    SELECT c.FilePath, c.FileName, c.PageIndex,
                           COALESCE(f.PageCount, 0) AS TotalPages,
                           substr(c.PageText, 1, 140) AS MatchSnippet
                    FROM PdfContentIndex c
                    LEFT JOIN PdfIndexedFiles f ON f.FilePath = c.FilePath COLLATE NOCASE
                    WHERE c.PageText LIKE $q ESCAPE '\' COLLATE NOCASE OR c.FileName LIKE $q ESCAPE '\' COLLATE NOCASE
                    LIMIT $limit;
                    """;
                cmd.Parameters.AddWithValue("$q", $"%{EscapeLikePattern(query.Trim())}%");
                cmd.Parameters.AddWithValue("$limit", safeLimit * 3);
            }

            try
            {
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    string filePath = reader.GetString(0);
                    string snippet = reader.IsDBNull(4) ? string.Empty : reader.GetString(4).Replace('\r', ' ').Replace('\n', ' ').Trim();
                    candidates.Add(new PdfContentSearchResult
                    {
                        FilePath = filePath,
                        FileName = reader.GetString(1),
                        PageIndex = reader.GetInt32(2),
                        PageCount = reader.GetInt32(3),
                        Snippet = snippet
                    });
                }
            }
            catch (SqliteException)
            {
                // Ignore malformed FTS query edge cases
            }
        }

        // Check file existence after releasing SQLite reader snapshot
        foreach (var item in candidates)
        {
            if (File.Exists(item.FilePath))
            {
                results.Add(item);
                if (results.Count >= safeLimit) break;
            }
        }

        return results;
    }
}
