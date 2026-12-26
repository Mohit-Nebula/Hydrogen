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
    private const string KeyUltraFastMode = "UltraFastMode";
    private const string KeyUltraFastSkipThumbnails = "UltraFastSkipThumbnails";
    private const string KeyShowPreviewPane = "ShowPreviewPane";
    private const string KeyDefaultPdfZoom = "DefaultPdfZoom";
    private const string KeyPdfZoomStep = "PdfZoomStep";
    private const string KeyReadingMode = "ReadingMode";
    private const string KeyLastPath = "LastPath";
    private const string KeyHydrogenUiPhase = "HydrogenUiPhase";
    private const string KeyHydrogenBetaInitialized = "HydrogenBetaInitialized";
    private const string KeyHydrogenRamLimitMb = "HydrogenRamLimitMb";
    private const string KeyPhase2Seeded = "Phase2AutoWatchSeeded";
    private const int CurrentSchemaVersion = 3;

    private readonly string _connectionString;
    private readonly object _writeLock = new();
    private bool _fts5Available = true;
    private bool _pdfFts5Available = true;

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
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();
    }

    public string DatabasePath { get; }

    public string DefaultStudyVaultRoot =>
        Directory.Exists(@"D:\")
            ? @"D:\Hydrogen Study Vault"
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Hydrogen Study Vault");

    public void Initialize()
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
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
                        Path TEXT NOT NULL UNIQUE,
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
                        FolderPath TEXT NOT NULL UNIQUE,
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
                        FilePath TEXT NOT NULL,
                        TagName TEXT NOT NULL,
                        ColorHex TEXT,
                        CreatedUtc TEXT NOT NULL,
                        UNIQUE(FilePath, TagName)
                    );

                    CREATE TABLE IF NOT EXISTS FileNotes (
                        FilePath TEXT PRIMARY KEY NOT NULL,
                        NoteText TEXT NOT NULL,
                        UpdatedUtc TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS PdfReadingState (
                        FilePath TEXT PRIMARY KEY NOT NULL,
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
                        FilePath TEXT NOT NULL,
                        PageIndex INTEGER NOT NULL,
                        Title TEXT NOT NULL,
                        CreatedUtc TEXT NOT NULL,
                        UNIQUE(FilePath, PageIndex)
                    );

                    CREATE TABLE IF NOT EXISTS PdfIndexedFiles (
                        FilePath TEXT PRIMARY KEY NOT NULL,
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
                        FilePath TEXT PRIMARY KEY NOT NULL,
                        Content TEXT NOT NULL,
                        UpdatedUtc TEXT NOT NULL
                    );
                    """;
                cmd.ExecuteNonQuery();
            }

            EnsureAutoWatchRuleColumns(connection);
            EnsureAutoWatchSourceColumns(connection);
            EnsurePdfReadingStateColumns(connection);
            EnsureSpotlightIndexTable(connection);
            EnsurePdfContentIndexTable(connection);
            SeedDefaultsIfNeeded(connection);
        }
    }

    private static void EnsurePdfReadingStateColumns(SqliteConnection connection)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var infoCmd = connection.CreateCommand())
        {
            infoCmd.CommandText = "PRAGMA table_info(PdfReadingState);";
            using var reader = infoCmd.ExecuteReader();
            while (reader.Read())
            {
                cols.Add(reader.GetString(1));
            }
        }

        if (!cols.Contains("ScrollOffsetRatio"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE PdfReadingState ADD COLUMN ScrollOffsetRatio REAL NOT NULL DEFAULT 0;";
            alter.ExecuteNonQuery();
        }
    }

    private static void EnsureAutoWatchRuleColumns(SqliteConnection connection)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var infoCmd = connection.CreateCommand())
        {
            infoCmd.CommandText = "PRAGMA table_info(AutoWatchRules);";
            using var reader = infoCmd.ExecuteReader();
            while (reader.Read())
            {
                cols.Add(reader.GetString(1));
            }
        }

        if (!cols.Contains("RuleName"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE AutoWatchRules ADD COLUMN RuleName TEXT NOT NULL DEFAULT '';";
            alter.ExecuteNonQuery();
        }

        if (!cols.Contains("SortOrder"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE AutoWatchRules ADD COLUMN SortOrder INTEGER NOT NULL DEFAULT 0;";
            alter.ExecuteNonQuery();
        }
    }

    private static void EnsureAutoWatchSourceColumns(SqliteConnection connection)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var infoCmd = connection.CreateCommand())
        {
            infoCmd.CommandText = "PRAGMA table_info(AutoWatchSources);";
            using var reader = infoCmd.ExecuteReader();
            while (reader.Read())
            {
                cols.Add(reader.GetString(1));
            }
        }

        if (!cols.Contains("IncludeSubdirectories"))
        {
            using var alter = connection.CreateCommand();
            alter.CommandText = "ALTER TABLE AutoWatchSources ADD COLUMN IncludeSubdirectories INTEGER NOT NULL DEFAULT 0;";
            alter.ExecuteNonQuery();
        }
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
            _fts5Available = true;
        }
        catch
        {
            _fts5Available = false;
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS SpotlightIndex (
                    FileName TEXT NOT NULL,
                    FullPath TEXT PRIMARY KEY NOT NULL,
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
            _pdfFts5Available = true;
        }
        catch
        {
            _pdfFts5Available = false;
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS PdfContentIndex (
                    FilePath TEXT NOT NULL,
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
                // Chemistry (Chapter-wise: Notes + DPPs together)
                // NOTE: Specific derivatives (Haloalkanes, Alcohols, Aldehydes) MUST precede Hydrocarbon so "alkane" doesn't capture "haloalkane".
                ("Chemistry - Haloalkanes & Haloarenes", "haloalkane | haloarene | haloakl", Path.Combine(vaultRoot, "Chemistry", "Haloalkanes and Haloarenes"), 1),
                ("Chemistry - Alcohols, Phenols & Ethers", "alcohol | phenol | ether", Path.Combine(vaultRoot, "Chemistry", "Alcohols, Phenols and Ethers"), 2),
                ("Chemistry - Aldehydes, Ketones & Acids", "aldehyde | ketone | carboxylic", Path.Combine(vaultRoot, "Chemistry", "Aldehydes, Ketones and Carboxylic Acids"), 3),
                ("Chemistry - Hydrocarbon", "hydrocarbon | hc 0 | hc 1 | hc 2 | hc- | hc_ | wurtz reaction | kolbe electrolysis | ozonolysis | alkene | alkyne", Path.Combine(vaultRoot, "Chemistry", "Hydrocarbon"), 4),
                ("Chemistry - Isomerism", "isomerism | stereoisomer | tautomer", Path.Combine(vaultRoot, "Chemistry", "Isomerism"), 5),
                ("Chemistry - GOC", "general organic chemistry | goc | some basic principles and techniques | hyperconjugation | carbocation | common_names_of_ncert", Path.Combine(vaultRoot, "Chemistry", "General Organic Chemistry (GOC)"), 6),
                ("Chemistry - Periodic Table", "periodic table | eajee notes", Path.Combine(vaultRoot, "Chemistry", "Periodic Table"), 7),
                ("Chemistry - Chemical Bonding", "chemical bonding | chemical_bonding | vsepr | hybridisation | hybridization", Path.Combine(vaultRoot, "Chemistry", "Chemical Bonding"), 8),
                ("Chemistry - Electrochemistry", "electrochemistry | nernst | faraday law", Path.Combine(vaultRoot, "Chemistry", "Electrochemistry"), 9),
                ("Chemistry - Solutions", "solutions - class notes | solutions - practice sheet | solutions+chemistry | solutions+dpp | colligative | raoult", Path.Combine(vaultRoot, "Chemistry", "Solutions"), 10),
                ("Chemistry - Syllabus", "152-chemistry-class-12 | chemistry+syllabus", Path.Combine(vaultRoot, "Chemistry", "Syllabus"), 11),

                // Physics (Chapter-wise: Notes + DPPs/KPPs together)
                ("Physics - Optics", "ray optics | wave optics | wave otpcis | optics | ydse | kpp 20 | kpp-20", Path.Combine(vaultRoot, "Physics", "Optics"), 21),
                ("Physics - EMW", "electromagnetic wave | emw | kpp_18 | kpp-18 | kpp 18", Path.Combine(vaultRoot, "Physics", "Electromagnetic Waves (EMW)"), 22),
                ("Physics - EMI", "electromagnetic induction | emi 0 | emi 1 | emi- | emi_ | kpp-15 | kpp 15 | kpp-16 | kpp 16 | mutual inductance | lenz law", Path.Combine(vaultRoot, "Physics", "EMI"), 23),
                ("Physics - AC", "alternating current | ac circuit | lcr circuit | kpp-19 | kpp 19", Path.Combine(vaultRoot, "Physics", "Alternating Current (AC)"), 24),
                ("Physics - Modern Physics", "modern physics | photoelectric | kpp-21 | kpp 21 | kpp-22 | kpp 22", Path.Combine(vaultRoot, "Physics", "Modern Physics"), 25),
                ("Physics - Capacitance", "capacitance | capatance | capacitor", Path.Combine(vaultRoot, "Physics", "Capacitance"), 26),
                ("Maths - Vectors", "vectors | vectore | vector", Path.Combine(vaultRoot, "Maths", "Vectors"), 40),
                ("Physics - Work, Power & Energy", "work, power and energy | work energy power | wpe", Path.Combine(vaultRoot, "Physics", "Work, Power and Energy"), 28),
                ("Physics - Waves", "wave motion | waves+physics | wave.pdf", Path.Combine(vaultRoot, "Physics", "Waves"), 29),
                ("Physics - Syllabus & Articles", "151-physics-class-12 | physics+syllabus", Path.Combine(vaultRoot, "Physics", "Syllabus & Articles"), 30),

                // Maths (Chapter-wise: Notes + DPPs/PYQs together)
                ("Maths - Definite Integration", "definite integration | ii dpp | king property", Path.Combine(vaultRoot, "Maths", "Definite Integration"), 41),
                ("Maths - Limits, Continuity & Diff.", "limit continuity | limits+continuity | differentiability", Path.Combine(vaultRoot, "Maths", "Limits, Continuity and Differentiability"), 42),
                ("Maths - Application of Integrals", "application of integrals | aoi 0 | aoi 1 | aoi- | area under curve", Path.Combine(vaultRoot, "Maths", "Application of Integrals"), 43),
                ("Maths - 3D Geometry", "3d geometry | 3d 0 | 3d 1 | 3d- | direction cosine", Path.Combine(vaultRoot, "Maths", "3D Geometry"), 44),
                ("Maths - Determinants", "determinant", Path.Combine(vaultRoot, "Maths", "Determinants"), 45),
                ("Maths - Matrices", "matrices | matrix", Path.Combine(vaultRoot, "Maths", "Matrices"), 46),
                ("Maths - Functions", "functions+pyq | functions+notes | functions+dpp | functions+practice", Path.Combine(vaultRoot, "Maths", "Functions"), 47),
                ("Maths - Permutation & Combination", "permutation | pnc | combinatorics", Path.Combine(vaultRoot, "Maths", "Permutation and Combination"), 48),
                ("Maths - Probability", "probability | bayes theorem", Path.Combine(vaultRoot, "Maths", "Probability"), 49),
                ("Maths - Relations", "relations+pyq | relations+notes | relations+dpp | relations+class", Path.Combine(vaultRoot, "Maths", "Relations"), 50),

                // Important Docs
                ("Important Docs - Admit Cards & Forms", "admit card | admitcard | confirmationpage | hall ticket | exam district", Path.Combine(vaultRoot, "Important Docs", "Admit Cards & Exam Forms"), 61),
                ("Important Docs - IDs & Certificates", "aadhar | aadhaar | apaar | income cerficate | income certificate | cast_certificate | caste certificate | voter information", Path.Combine(vaultRoot, "Important Docs", "IDs & Certificates"), 62),
                ("Important Docs - Marksheets & Results", "marksheet | high school result | score card | cuet (ug) | class x-", Path.Combine(vaultRoot, "Important Docs", "Marksheets & Results"), 63),
                ("Important Docs - Scholarship & Reports", "summary report | scholarship | mohit sc", Path.Combine(vaultRoot, "Important Docs", "Scholarship & Reports"), 64),
                ("Important Docs - Invoices & Receipts", "invoice | tax invoice | sb collect | fee receipt", Path.Combine(vaultRoot, "Important Docs", "Invoices & Receipts"), 65),
                ("Important Docs - Electoral Rolls", "erollgen | draftroll | s24_signed_form", Path.Combine(vaultRoot, "Important Docs", "Electoral Rolls & Voter Forms"), 66),

                // Board & PYQs
                ("UP Board - Hindi", "up board+hindi | class 12+hindi | 102-general-hindi | general-hindi", Path.Combine(vaultRoot, "Board", "Hindi"), 71),
                ("UP Board - English", "up board+english | vistas | narration | tiger king | journey to the end", Path.Combine(vaultRoot, "Board", "English"), 72),
                ("UP Board - TimeTable", "timetable_2027 | vigyapti | board+timetable", Path.Combine(vaultRoot, "Board", "TimeTable & Exam"), 73),
                ("PYQs & Mock Tests", "mock test | test 0 | full test | pyq", Path.Combine(vaultRoot, "PYQs & Mock Tests"), 74),

                // Broad subject fallbacks
                ("Physics - General", "physics | electrostatics | kinematics | magnetism", Path.Combine(vaultRoot, "Physics", "General"), 91),
                ("Chemistry - General", "chemistry | organic | inorganic | mole concept", Path.Combine(vaultRoot, "Chemistry", "General"), 92),
                ("Mathematics - General", "maths | mathematics | calculus | integration", Path.Combine(vaultRoot, "Maths", "General"), 93)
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
                case KeyUltraFastMode when bool.TryParse(value, out var uf):
                    settings.UltraFastMode = uf;
                    break;
                case KeyUltraFastSkipThumbnails when bool.TryParse(value, out var ufSkip):
                    settings.UltraFastSkipThumbnails = ufSkip;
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
                case KeyHydrogenUiPhase when !string.IsNullOrWhiteSpace(value):
                    settings.UiPhase = string.Equals(value, "v2-classic", StringComparison.OrdinalIgnoreCase) ? "v2-classic" : "v3-beta";
                    break;
                case KeyHydrogenBetaInitialized when bool.TryParse(value, out var betaInit):
                    settings.BetaInitialized = betaInit;
                    break;
                case KeyHydrogenRamLimitMb when int.TryParse(value, out var ramLimit):
                    settings.RamLimitMb = Math.Clamp(ramLimit, 200, 600);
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
            UpsertSetting(connection, tx, KeyUltraFastMode, settings.UltraFastMode.ToString(), now);
            UpsertSetting(connection, tx, KeyUltraFastSkipThumbnails, settings.UltraFastSkipThumbnails.ToString(), now);
            UpsertSetting(connection, tx, KeyShowPreviewPane, settings.ShowPreviewPane.ToString(), now);
            UpsertSetting(connection, tx, KeyDefaultPdfZoom,
                Math.Clamp(settings.DefaultPdfZoom, AppSettings.MinPdfZoomPercent, AppSettings.MaxPdfZoomPercent).ToString(), now);
            UpsertSetting(connection, tx, KeyPdfZoomStep,
                Math.Clamp(settings.PdfZoomStep, 5, 50).ToString(), now);
            UpsertSetting(connection, tx, KeyReadingMode, settings.ReadingMode.ToString(), now);
            UpsertSetting(connection, tx, KeyLastPath, settings.LastPath, now);
            UpsertSetting(connection, tx, KeyHydrogenUiPhase,
                string.Equals(settings.UiPhase, "v2-classic", StringComparison.OrdinalIgnoreCase) ? "v2-classic" : "v3-beta", now);
            UpsertSetting(connection, tx, KeyHydrogenBetaInitialized, settings.BetaInitialized.ToString(), now);
            UpsertSetting(connection, tx, KeyHydrogenRamLimitMb, Math.Clamp(settings.RamLimitMb, 200, 600).ToString(), now);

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

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM PinnedFolders WHERE Path = $path COLLATE NOCASE;";
            cmd.Parameters.AddWithValue("$path", path);
            cmd.ExecuteNonQuery();
        }
    }

    public void UpdatePinnedFolderPath(string oldPath, string newPath)
    {
        if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath))
        {
            return;
        }

        var normalized = Path.GetFullPath(newPath);
        if (!string.Equals(Path.GetPathRoot(normalized), normalized, StringComparison.OrdinalIgnoreCase))
        {
            normalized = Path.TrimEndingDirectorySeparator(normalized);
        }
        var oldNorm = Path.GetFullPath(oldPath);
        if (!string.Equals(Path.GetPathRoot(oldNorm), oldNorm, StringComparison.OrdinalIgnoreCase))
        {
            oldNorm = Path.TrimEndingDirectorySeparator(oldNorm);
        }
        var name = Path.GetFileName(normalized) is { Length: > 0 } leaf ? leaf : normalized;

        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE PinnedFolders SET Path = $newPath, DisplayName = $name WHERE Path = $oldPath COLLATE NOCASE;";
            cmd.Parameters.AddWithValue("$newPath", normalized);
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$oldPath", oldNorm);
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

    public void SetAutoWatchRuleEnabled(long id, bool isEnabled)
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE AutoWatchRules SET IsEnabled = $enabled WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$enabled", isEnabled ? 1 : 0);
            cmd.ExecuteNonQuery();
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
        cmd.CommandText = "SELECT Id, FolderPath, IsEnabled, CreatedUtc, IncludeSubdirectories FROM AutoWatchSources ORDER BY Id ASC;";

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new AutoWatchSource
            {
                Id = reader.GetInt64(0),
                FolderPath = reader.GetString(1),
                IsEnabled = reader.GetInt32(2) != 0,
                CreatedUtc = reader.GetString(3),
                IncludeSubdirectories = reader.GetInt32(4) != 0
            });
        }
        return list;
    }

    public AutoWatchSource? AddAutoWatchSource(string folderPath, bool includeSubdirectories = false)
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
                INSERT INTO AutoWatchSources (FolderPath, IsEnabled, CreatedUtc, IncludeSubdirectories)
                VALUES ($path, 1, $created, $subdirs)
                ON CONFLICT(FolderPath) DO UPDATE SET IsEnabled = 1, IncludeSubdirectories = excluded.IncludeSubdirectories
                RETURNING Id, FolderPath, IsEnabled, CreatedUtc, IncludeSubdirectories;
                """;
            cmd.Parameters.AddWithValue("$path", normalized);
            cmd.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$subdirs", includeSubdirectories ? 1 : 0);

            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                return new AutoWatchSource
                {
                    Id = reader.GetInt64(0),
                    FolderPath = reader.GetString(1),
                    IsEnabled = reader.GetInt32(2) != 0,
                    CreatedUtc = reader.GetString(3),
                    IncludeSubdirectories = reader.GetInt32(4) != 0
                };
            }
        }
        return null;
    }

    public void SetAutoWatchSourceEnabled(long id, bool isEnabled)
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE AutoWatchSources SET IsEnabled = $enabled WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$enabled", isEnabled ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public void SetAutoWatchSourceSubdirectories(long id, bool includeSubdirectories)
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE AutoWatchSources SET IncludeSubdirectories = $subdirs WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$subdirs", includeSubdirectories ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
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

    public IReadOnlyList<AutoWatchHistoryEntry> GetAutoWatchHistoryPage(
        int limit = 100,
        int offset = 0,
        string? search = null,
        bool includeUndone = true,
        bool onlyUndone = false)
    {
        var list = new List<AutoWatchHistoryEntry>();
        int safeLimit = Math.Clamp(limit, 1, 500);
        int safeOffset = Math.Max(0, offset);
        string? trimmed = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();

        var clauses = new List<string>();
        if (onlyUndone)
        {
            clauses.Add("IsUndone = 1");
        }
        else if (!includeUndone)
        {
            clauses.Add("IsUndone = 0");
        }

        if (trimmed is not null)
        {
            clauses.Add("(OriginalPath LIKE $q COLLATE NOCASE OR DestinationPath LIKE $q COLLATE NOCASE OR RuleName LIKE $q COLLATE NOCASE)");
            cmd.Parameters.AddWithValue("$q", $"%{trimmed}%");
        }

        string whereSql = clauses.Count > 0 ? $"WHERE {string.Join(" AND ", clauses)}" : string.Empty;
        cmd.CommandText = $"""
            SELECT Id, OriginalPath, DestinationPath, RuleName, MovedUtc, IsUndone
            FROM AutoWatchHistory
            {whereSql}
            ORDER BY Id DESC
            LIMIT $limit OFFSET $offset;
            """;
        cmd.Parameters.AddWithValue("$limit", safeLimit);
        cmd.Parameters.AddWithValue("$offset", safeOffset);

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

    public int GetAutoWatchHistoryCount(bool? isUndoneFilter = null, string? search = null)
    {
        string? trimmed = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();

        var clauses = new List<string>();
        if (isUndoneFilter.HasValue)
        {
            clauses.Add(isUndoneFilter.Value ? "IsUndone = 1" : "IsUndone = 0");
        }
        if (trimmed is not null)
        {
            clauses.Add("(OriginalPath LIKE $q COLLATE NOCASE OR DestinationPath LIKE $q COLLATE NOCASE OR RuleName LIKE $q COLLATE NOCASE)");
            cmd.Parameters.AddWithValue("$q", $"%{trimmed}%");
        }

        string whereSql = clauses.Count > 0 ? $"WHERE {string.Join(" AND ", clauses)}" : string.Empty;
        cmd.CommandText = $"SELECT COUNT(*) FROM AutoWatchHistory {whereSql};";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public int ClearUndoneAutoWatchHistory()
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM AutoWatchHistory WHERE IsUndone = 1;";
            return cmd.ExecuteNonQuery();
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
        var wanted = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0)
        {
            return map;
        }

        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        if (wanted.Count <= 250)
        {
            var paramNames = new List<string>(wanted.Count);
            int idx = 0;
            foreach (var p in wanted)
            {
                string pn = $"$p{idx++}";
                paramNames.Add(pn);
                cmd.Parameters.AddWithValue(pn, p);
            }
            cmd.CommandText = $"SELECT Id, FilePath, TagName, ColorHex, CreatedUtc FROM FileTags WHERE FilePath COLLATE NOCASE IN ({string.Join(',', paramNames)});";
        }
        else
        {
            cmd.CommandText = "SELECT Id, FilePath, TagName, ColorHex, CreatedUtc FROM FileTags;";
        }

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var fp = reader.GetString(1);
            if (!wanted.Contains(fp))
            {
                continue;
            }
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
        return map;
    }

    public void ToggleFileTag(string filePath, string tagName, string colorHex)
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var check = connection.CreateCommand();
            check.CommandText = "SELECT Id FROM FileTags WHERE FilePath = $path COLLATE NOCASE AND TagName = $tag COLLATE NOCASE;";
            check.Parameters.AddWithValue("$path", filePath);
            check.Parameters.AddWithValue("$tag", tagName);
            var existing = check.ExecuteScalar();

            if (existing is not null && existing != DBNull.Value)
            {
                using var del = connection.CreateCommand();
                del.CommandText = "DELETE FROM FileTags WHERE Id = $id;";
                del.Parameters.AddWithValue("$id", Convert.ToInt64(existing));
                del.ExecuteNonQuery();
            }
            else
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
        }
    }

    public void UpdateTagAndNotePath(string oldPath, string newPath)
    {
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var tx = connection.BeginTransaction();

            using (var tagCmd = connection.CreateCommand())
            {
                tagCmd.Transaction = tx;
                tagCmd.CommandText = "UPDATE OR IGNORE FileTags SET FilePath = $new WHERE FilePath = $old COLLATE NOCASE;";
                tagCmd.Parameters.AddWithValue("$new", newPath);
                tagCmd.Parameters.AddWithValue("$old", oldPath);
                tagCmd.ExecuteNonQuery();
            }
            using (var tagCleanup = connection.CreateCommand())
            {
                tagCleanup.Transaction = tx;
                tagCleanup.CommandText = "DELETE FROM FileTags WHERE FilePath = $old COLLATE NOCASE;";
                tagCleanup.Parameters.AddWithValue("$old", oldPath);
                tagCleanup.ExecuteNonQuery();
            }

            using (var noteCmd = connection.CreateCommand())
            {
                noteCmd.Transaction = tx;
                noteCmd.CommandText = "UPDATE OR IGNORE FileNotes SET FilePath = $new WHERE FilePath = $old COLLATE NOCASE;";
                noteCmd.Parameters.AddWithValue("$new", newPath);
                noteCmd.Parameters.AddWithValue("$old", oldPath);
                noteCmd.ExecuteNonQuery();
            }
            using (var noteCleanup = connection.CreateCommand())
            {
                noteCleanup.Transaction = tx;
                noteCleanup.CommandText = "DELETE FROM FileNotes WHERE FilePath = $old COLLATE NOCASE;";
                noteCleanup.Parameters.AddWithValue("$old", oldPath);
                noteCleanup.ExecuteNonQuery();
            }

            // Keep PDF reading metadata aligned on move/rename (best-effort)
            string[] pdfTables = { "PdfReadingState", "PdfBookmarks", "PdfNotes", "PdfIndexedFiles" };
            foreach (var tbl in pdfTables)
            {
                using var upd = connection.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = tbl is "PdfReadingState" or "PdfNotes" or "PdfIndexedFiles"
                    ? $"UPDATE OR IGNORE {tbl} SET FilePath = $new WHERE FilePath = $old COLLATE NOCASE;"
                    : $"UPDATE {tbl} SET FilePath = $new WHERE FilePath = $old COLLATE NOCASE;";
                upd.Parameters.AddWithValue("$new", newPath);
                upd.Parameters.AddWithValue("$old", oldPath);
                upd.ExecuteNonQuery();
                if (tbl is "PdfReadingState" or "PdfNotes" or "PdfIndexedFiles")
                {
                    using var delOld = connection.CreateCommand();
                    delOld.Transaction = tx;
                    delOld.CommandText = $"DELETE FROM {tbl} WHERE FilePath = $old COLLATE NOCASE;";
                    delOld.Parameters.AddWithValue("$old", oldPath);
                    delOld.ExecuteNonQuery();
                }
            }

            tx.Commit();
        }
    }

    public void DeleteMetadataForPath(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        lock (_writeLock)
        {
            using var connection = OpenConfiguredConnection();
            using var tx = connection.BeginTransaction();
            foreach (var tbl in new[] { "FileTags", "FileNotes", "PdfContentIndex", "PdfIndexedFiles" })
            {
                using var del = connection.CreateCommand();
                del.Transaction = tx;
                del.CommandText = $"DELETE FROM {tbl} WHERE FilePath = $path COLLATE NOCASE;";
                del.Parameters.AddWithValue("$path", filePath);
                del.ExecuteNonQuery();
            }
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
                ins.CommandText = _fts5Available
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

    public IReadOnlyList<SpotlightSearchResult> QuerySpotlightIndex(string query, int limit = 40)
    {
        var results = new List<SpotlightSearchResult>();
        if (string.IsNullOrWhiteSpace(query))
        {
            return results;
        }

        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();

        if (_fts5Available)
        {
            var tokens = query.Split(new[] { ' ', '\t', '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries);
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
            cmd.Parameters.AddWithValue("$limit", limit);
        }
        else
        {
            cmd.CommandText = """
                SELECT FileName, FullPath, VaultName, Kind, SizeBytes
                FROM SpotlightIndex
                WHERE FileName LIKE $q COLLATE NOCASE
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$q", $"%{query.Trim()}%");
            cmd.Parameters.AddWithValue("$limit", limit);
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
        catch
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
            Enum.TryParse<PdfZoomMode>(reader.GetString(3), true, out var zoomMode);
            return new PdfReadingState
            {
                FilePath = reader.GetString(0),
                LastPageIndex = reader.GetInt32(1),
                ZoomPercent = reader.GetInt32(2),
                ZoomMode = zoomMode,
                ScrollOffsetY = reader.GetDouble(4),
                ScrollOffsetRatio = reader.IsDBNull(5) ? 0.0 : reader.GetDouble(5),
                TotalPages = reader.GetInt32(6),
                LastOpenedUtc = reader.GetString(7)
            };
        }

        return null;
    }

    public void SavePdfReadingState(PdfReadingState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(state.FilePath)) return;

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
            cmd.Parameters.AddWithValue("$scroll", state.ScrollOffsetY);
            cmd.Parameters.AddWithValue("$ratio", Math.Clamp(state.ScrollOffsetRatio, 0.0, 1.0));
            cmd.Parameters.AddWithValue("$total", Math.Max(0, state.TotalPages));
            cmd.Parameters.AddWithValue("$opened", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<PdfReadingState> GetRecentPdfStates(int limit = 20)
    {
        var list = new List<PdfReadingState>();
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT FilePath, LastPageIndex, ZoomPercent, ZoomMode, ScrollOffsetY, ScrollOffsetRatio, TotalPages, LastOpenedUtc
            FROM PdfReadingState
            ORDER BY LastOpenedUtc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var fp = reader.GetString(0);
            if (!File.Exists(fp)) continue;
            Enum.TryParse<PdfZoomMode>(reader.GetString(3), true, out var zoomMode);
            list.Add(new PdfReadingState
            {
                FilePath = fp,
                LastPageIndex = reader.GetInt32(1),
                ZoomPercent = reader.GetInt32(2),
                ZoomMode = zoomMode,
                ScrollOffsetY = reader.GetDouble(4),
                ScrollOffsetRatio = reader.IsDBNull(5) ? 0.0 : reader.GetDouble(5),
                TotalPages = reader.GetInt32(6),
                LastOpenedUtc = reader.GetString(7)
            });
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
                    prefs.AutoHibernateSeconds = Math.Clamp(hib, 0, 86400);
                    break;
                case "UraniumRamLimitMb" when int.TryParse(val, out var ramLimit):
                    prefs.RamLimitMb = Math.Clamp(ramLimit, 200, 600);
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
                    prefs.FsTimerCustomX = double.IsFinite(cx) ? cx : -1;
                    break;
                case "FsTimerCustomY" when double.TryParse(val, System.Globalization.CultureInfo.InvariantCulture, out var cy):
                    prefs.FsTimerCustomY = double.IsFinite(cy) ? cy : -1;
                    break;
                case "FsTimerCompact" when bool.TryParse(val, out var compact):
                    prefs.FsTimerCompact = compact;
                    break;
                case "FsTimerGhost" when bool.TryParse(val, out var ghost):
                    prefs.FsTimerGhost = ghost;
                    break;
                case "UraniumUiPhase" when !string.IsNullOrWhiteSpace(val):
                    prefs.UiPhase = val;
                    break;
                case "UraniumBetaThemeInitialized" when bool.TryParse(val, out var betaInit):
                    prefs.BetaThemeInitialized = betaInit;
                    break;
                case "UraniumAutoReplaceRecycleOnExit" when bool.TryParse(val, out var autoRecycle):
                    prefs.AutoReplaceAndRecycleOnExit = autoRecycle;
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
            UpsertSetting(connection, tx, "UraniumRamLimitMb", Math.Clamp(prefs.RamLimitMb, 200, 600).ToString(), now);
            UpsertSetting(connection, tx, "TileRenderThreshold", Math.Clamp(prefs.TileRenderThreshold, 125, 200).ToString(), now);
            UpsertSetting(connection, tx, "FsTimerAutoShow", prefs.FsTimerAutoShow.ToString(), now);
            UpsertSetting(connection, tx, "FsTimerPosition", prefs.FsTimerPosition, now);
            UpsertSetting(connection, tx, "FsTimerCustomX", prefs.FsTimerCustomX.ToString(System.Globalization.CultureInfo.InvariantCulture), now);
            UpsertSetting(connection, tx, "FsTimerCustomY", prefs.FsTimerCustomY.ToString(System.Globalization.CultureInfo.InvariantCulture), now);
            UpsertSetting(connection, tx, "FsTimerCompact", prefs.FsTimerCompact.ToString(), now);
            UpsertSetting(connection, tx, "FsTimerGhost", prefs.FsTimerGhost.ToString(), now);
            UpsertSetting(connection, tx, "UraniumUiPhase", string.IsNullOrWhiteSpace(prefs.UiPhase) ? "tools-hub" : prefs.UiPhase, now);
            UpsertSetting(connection, tx, "UraniumBetaThemeInitialized", prefs.BetaThemeInitialized.ToString(), now);
            UpsertSetting(connection, tx, "UraniumAutoReplaceRecycleOnExit", prefs.AutoReplaceAndRecycleOnExit.ToString(), now);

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
            using var check = connection.CreateCommand();
            check.CommandText = "SELECT Id FROM PdfBookmarks WHERE FilePath = $path COLLATE NOCASE AND PageIndex = $page;";
            check.Parameters.AddWithValue("$path", filePath);
            check.Parameters.AddWithValue("$page", pageIndex);
            var existing = check.ExecuteScalar();

            if (existing is not null && existing != DBNull.Value)
            {
                using var del = connection.CreateCommand();
                del.CommandText = "DELETE FROM PdfBookmarks WHERE Id = $id;";
                del.Parameters.AddWithValue("$id", Convert.ToInt64(existing));
                del.ExecuteNonQuery();
                return false;
            }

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
            return true;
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

    private bool _walInitialized;

    public int GetSchemaVersion()
    {
        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public void BackupDatabaseTo(string destinationPath)
    {
        if (string.IsNullOrWhiteSpace(destinationPath)) return;
        lock (_writeLock)
        {
            using var src = OpenConfiguredConnection();
            using var dst = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = destinationPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString());
            dst.Open();
            src.BackupDatabase(dst);
        }
    }

    private SqliteConnection OpenConfiguredConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using var pragmaCmd = connection.CreateCommand();
        if (!_walInitialized)
        {
            pragmaCmd.CommandText = $"""
                PRAGMA busy_timeout = 5000;
                PRAGMA journal_mode = WAL;
                PRAGMA cache_size = -4000;
                PRAGMA temp_store = FILE;
                PRAGMA synchronous = NORMAL;
                PRAGMA foreign_keys = ON;
                PRAGMA user_version = {CurrentSchemaVersion};
                """;
            pragmaCmd.ExecuteNonQuery();
            _walInitialized = true;
        }
        else
        {
            pragmaCmd.CommandText = """
                PRAGMA busy_timeout = 5000;
                PRAGMA cache_size = -4000;
                PRAGMA temp_store = FILE;
                PRAGMA synchronous = NORMAL;
                PRAGMA foreign_keys = ON;
                """;
            pragmaCmd.ExecuteNonQuery();
        }

        return connection;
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
                ins.CommandText = _pdfFts5Available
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
            return (reader.GetInt32(0), reader.GetInt32(1));
        }
        return (0, 0);
    }

    public IReadOnlyList<PdfContentSearchResult> QueryPdfContentIndex(string query, int limit = 50)
    {
        var results = new List<PdfContentSearchResult>();
        if (string.IsNullOrWhiteSpace(query)) return results;

        using var connection = OpenConfiguredConnection();
        using var cmd = connection.CreateCommand();

        if (_fts5Available)
        {
            var tokens = query.Split(new[] { ' ', '\t', '-', '_', '.' }, StringSplitOptions.RemoveEmptyEntries);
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
            cmd.Parameters.AddWithValue("$limit", limit);
        }
        else
        {
            cmd.CommandText = """
                SELECT c.FilePath, c.FileName, c.PageIndex,
                       COALESCE(f.PageCount, 0) AS TotalPages,
                       substr(c.PageText, 1, 140) AS MatchSnippet
                FROM PdfContentIndex c
                LEFT JOIN PdfIndexedFiles f ON f.FilePath = c.FilePath COLLATE NOCASE
                WHERE c.PageText LIKE $q COLLATE NOCASE OR c.FileName LIKE $q COLLATE NOCASE
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$q", $"%{query.Trim()}%");
            cmd.Parameters.AddWithValue("$limit", limit);
        }

        try
        {
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string filePath = reader.GetString(0);
                if (!File.Exists(filePath)) continue;

                string snippet = reader.IsDBNull(4) ? string.Empty : reader.GetString(4).Replace('\r', ' ').Replace('\n', ' ').Trim();
                results.Add(new PdfContentSearchResult
                {
                    FilePath = filePath,
                    FileName = reader.GetString(1),
                    PageIndex = reader.GetInt32(2),
                    PageCount = reader.GetInt32(3),
                    Snippet = snippet
                });
            }
        }
        catch
        {
            // Ignore malformed FTS query edge cases
        }

        return results;
    }
}
