using BibleApp.Data;
using Microsoft.Data.Sqlite;
using navigationshurely.models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace navigationshurely.services;

/// <summary>
/// Admin-terminal surface for listing, importing, selecting and removing
/// translations. Imported verse rows are normalised into NavigationShurely's
/// existing SQLite schema so navigation and search do not need format-specific
/// branches after import.
/// </summary>
public sealed class TranslationCommandService
{
    private readonly BibleDatabase _database;

    public event Action? ActiveTranslationChanged;

    public TranslationCommandService(BibleDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    public string Execute(IReadOnlyList<string> args) => ExecuteCore(args, null);

    /// <summary>
    /// Runs a translation command away from the WPF UI thread. Progress is
    /// reported back through the caller-provided progress object so the
    /// terminal can remain responsive during large folder imports.
    /// </summary>
    public Task<string> ExecuteAsync(
        IReadOnlyList<string> args,
        IProgress<string>? progress = null)
    {
        return Task.Run(() => ExecuteCore(args, progress));
    }

    private string ExecuteCore(
        IReadOnlyList<string> args,
        IProgress<string>? progress)
    {
        try
        {
            if (args.Count == 0 || args[0].Equals("help", StringComparison.OrdinalIgnoreCase))
                return HelpText;

            string subcommand = args[0].ToLowerInvariant();
            return subcommand switch
            {
                "list" when args.Count == 1 => ListTranslations(),
                "add" or "import" => AddTranslation(args.Skip(1).ToArray(), progress),
                "add-all" or "addall" or "import-all" => AddAllLegacyTranslations(args.Skip(1).ToArray(), progress),
                "use" when args.Count == 2 => UseTranslation(args[1]),
                "remove" or "rm" when args.Count == 2 => RemoveTranslation(args[1]),
                "info" when args.Count == 2 => TranslationInfo(args[1]),
                _ => HelpText
            };
        }
        catch (Exception ex)
        {
            return $"translate: {ex.Message}";
        }
    }

    private string ListTranslations()
    {
        var lines = new List<string>
        {
            "ID   ACTIVE  LANGUAGE                  NAME",
            "---  ------  ------------------------  ----------------------------------------"
        };

        foreach (var translation in _database.GetTranslations())
        {
            string active = translation.Id == _database.TranslationNumber() ? "*" : string.Empty;
            lines.Add($"{translation.Id,-4} {active,-7} {TrimForColumn(translation.Language, 24),-24}  {translation.Name}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private string AddTranslation(string[] args, IProgress<string>? progress = null)
    {
        if (args.Length == 0)
        {
            return "Usage: translate add <database-path|legacy-folder> [--name <name>] [--language <language>]";
        }

        string sourcePath = Path.GetFullPath(args[0]);
        if (Directory.Exists(sourcePath))
        {
            if (args.Length > 1)
                throw new ArgumentException("Name and language overrides apply to one database file, not a folder. Use translate add-all for a folder import.");

            return AddLegacyDirectory(sourcePath, progress);
        }

        string? nameOverride = null;
        string? languageOverride = null;
        for (int index = 1; index < args.Length; index++)
        {
            string option = args[index];
            if (index + 1 >= args.Length)
                throw new ArgumentException($"Missing value for {option}.");

            string value = args[++index];
            if (option.Equals("--name", StringComparison.OrdinalIgnoreCase))
                nameOverride = value;
            else if (option.Equals("--language", StringComparison.OrdinalIgnoreCase))
                languageOverride = value;
            else
                throw new ArgumentException($"Unknown option: {option}");
        }

        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("The source database file was not found.", sourcePath);

        return AddTranslationFile(sourcePath, nameOverride, languageOverride);
    }

    private string AddAllLegacyTranslations(string[] args, IProgress<string>? progress = null)
    {
        if (args.Length != 1)
            return "Usage: translate add-all <legacy-app-folder|Bibles-folder>";

        string directoryPath = Path.GetFullPath(args[0]);
        if (!Directory.Exists(directoryPath))
            throw new DirectoryNotFoundException($"The legacy Bible folder was not found: {directoryPath}");

        return AddLegacyDirectory(directoryPath, progress);
    }

    private string AddLegacyDirectory(string requestedDirectory, IProgress<string>? progress = null)
    {
        string biblesDirectory = ResolveLegacyBiblesDirectory(requestedDirectory);
        string[] databasePaths = Directory.EnumerateFiles(biblesDirectory)
            .Where(path => Path.GetExtension(path).Equals(".db3", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (databasePaths.Length == 0)
            throw new InvalidDataException($"No .db3 Bible databases were found in '{biblesDirectory}'.");

        progress?.Report($"Found {databasePaths.Length} legacy database(s) in: {biblesDirectory}");
        progress?.Report("Starting translation import. Each database will report its result below.");

        int importedCount = 0;
        int skippedCount = 0;
        int failedCount = 0;
        var imported = new List<string>();
        var failures = new List<string>();

        for (int index = 0; index < databasePaths.Length; index++)
        {
            string databasePath = databasePaths[index];
            string fileName = Path.GetFileName(databasePath);
            int itemNumber = index + 1;

            progress?.Report($"[{itemNumber}/{databasePaths.Length}] PROCESSING  {fileName}");

            try
            {
                string result = AddTranslationFile(databasePath, null, null);
                if (result.StartsWith("This source is already installed", StringComparison.OrdinalIgnoreCase))
                {
                    skippedCount++;
                    progress?.Report($"[{itemNumber}/{databasePaths.Length}] SKIPPED     {fileName} — already installed. {result}");
                    continue;
                }

                if (result.StartsWith("No translations were found", StringComparison.OrdinalIgnoreCase))
                {
                    failedCount++;
                    failures.Add($"{fileName}: {result}");
                    progress?.Report($"[{itemNumber}/{databasePaths.Length}] FAILED      {fileName} — {result}");
                    continue;
                }

                importedCount++;
                string firstLine = result.Split(new[] { Environment.NewLine }, StringSplitOptions.None)[0];
                imported.Add($"{fileName}: {firstLine}");
                progress?.Report($"[{itemNumber}/{databasePaths.Length}] SUCCESS     {fileName} — {firstLine}");
            }
            catch (Exception exception)
            {
                failedCount++;
                string failure = $"{fileName}: {exception.Message}";
                failures.Add(failure);
                progress?.Report($"[{itemNumber}/{databasePaths.Length}] FAILED      {failure}");
            }
        }

        var summary = new List<string>
        {
            string.Empty,
            "Legacy translation import finished.",
            $"Processed: {databasePaths.Length}    Imported: {importedCount}    Already installed: {skippedCount}    Failed: {failedCount}"
        };

        // Without a live progress listener, preserve the original detailed
        // return value for callers that only consume the final response.
        if (progress == null && imported.Count > 0)
        {
            summary.Add(string.Empty);
            summary.AddRange(imported);
        }

        if (progress == null && failures.Count > 0)
        {
            summary.Add(string.Empty);
            summary.Add("Failures:");
            summary.AddRange(failures);
        }

        return string.Join(Environment.NewLine, summary);
    }

    private static string ResolveLegacyBiblesDirectory(string requestedDirectory)
    {
        string fullPath = Path.GetFullPath(requestedDirectory);
        if (Path.GetFileName(fullPath).Equals("Bibles", StringComparison.OrdinalIgnoreCase))
            return fullPath;

        string childBiblesDirectory = Path.Combine(fullPath, "Bibles");
        if (Directory.Exists(childBiblesDirectory) &&
            Directory.EnumerateFiles(childBiblesDirectory, "*", SearchOption.TopDirectoryOnly)
                .Any(path => Path.GetExtension(path).Equals(".db3", StringComparison.OrdinalIgnoreCase)))
        {
            return childBiblesDirectory;
        }

        return fullPath;
    }

    private string AddTranslationFile(string sourcePath, string? nameOverride, string? languageOverride)
    {
        sourcePath = Path.GetFullPath(sourcePath);
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("The source database file was not found.", sourcePath);

        if (string.Equals(sourcePath, _database.DatabasePath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sourcePath, BibleDatabase.UserDatabasePathForDiagnostics,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The active NavigationShurely database cannot be imported into itself.");
        }

        string fileHash = ComputeSha256(sourcePath);
        LegacyMetadata metadata = ReadLegacyMetadata(sourcePath);

        PlainSqliteResult? plainResult = TryReadPlainSqlite(sourcePath);
        if (plainResult == null && HasPlainSqliteHeader(sourcePath))
        {
            throw new InvalidDataException(
                "This is a readable SQLite database, but it does not contain either supported Bible schema. Expected Translations/Verses or bible (bcv, content, index).");
        }

        if (plainResult?.Format == PlainSqliteFormat.NavigationShurely)
        {
            var imported = new List<string>();
            foreach (var translation in plainResult.Translations)
            {
                string sourceKey = $"navigation-shurely:{translation.Id}";
                int? existingId = _database.FindImportedSource(fileHash, sourceKey);
                if (existingId.HasValue)
                {
                    imported.Add($"Skipped {translation.Name}: already installed as ID {existingId.Value}.");
                    continue;
                }

                var resultOne = _database.ImportTranslation(
                    translation.Name,
                    translation.Language,
                    Path.GetFileName(sourcePath),
                    fileHash,
                    sourceKey,
                    "SQLite (Translations/Verses schema)",
                    ReadCanonicalVerses(sourcePath, translation.Id));
                imported.Add($"{resultOne.TranslationId}: {translation.Name} ({resultOne.VerseCount:N0} verses)");
            }

            return imported.Count == 0
                ? "No translations were found in the source database."
                : "Import results:" + Environment.NewLine + string.Join(Environment.NewLine, imported);
        }

        if (plainResult?.Format == PlainSqliteFormat.LegacyBible)
        {
            string name = nameOverride ?? metadata.Name ?? Path.GetFileNameWithoutExtension(sourcePath);
            IEnumerable<ImportedVerse> plainVerses = plainResult.Verses!;
            string language = ResolveLanguage(
                languageOverride,
                metadata,
                name,
                () => plainVerses.Take(160).Select(verse => verse.Text));
            int? existingId = _database.FindImportedSource(fileHash, "legacy-bible");
            if (existingId.HasValue)
                return $"This source is already installed as translation {existingId.Value}.";

            var resultTwo = _database.ImportTranslation(
                name,
                language,
                Path.GetFileName(sourcePath),
                fileHash,
                "legacy-bible",
                "SQLite (bible table)",
                plainVerses);
            return FormatImported(resultTwo, name, language);
        }

        // The supplied Digital Bible files use the original System.Data.SQLite
        // legacy codec. A regular SQLite connection cannot read them; use the
        // matching x64 provider and sqlite3_key to stream their plaintext rows.
        string encryptedName = nameOverride ?? metadata.Name ?? Path.GetFileNameWithoutExtension(sourcePath);
        string encryptedLanguage = ResolveLanguage(
            languageOverride,
            metadata,
            encryptedName,
            () => LegacyEncryptedDatabaseReader.Open(sourcePath)
                .ReadVerses()
                .Take(160)
                .Select(verse => verse.Text));
        int? existingEncryptedId = _database.FindImportedSource(fileHash, "legacy-bible-codec");
        if (existingEncryptedId.HasValue)
            return $"This source is already installed as translation {existingEncryptedId.Value}.";

        LegacyEncryptedDatabaseReader reader = LegacyEncryptedDatabaseReader.Open(sourcePath);
        var result = _database.ImportTranslation(
            encryptedName,
            encryptedLanguage,
            Path.GetFileName(sourcePath),
            fileHash,
            "legacy-bible-codec",
            "System.Data.SQLite legacy codec encrypted (bible table)",
            reader.ReadVerses());
        return FormatImported(result, encryptedName, encryptedLanguage);
    }

    private static string ResolveLanguage(
        string? languageOverride,
        LegacyMetadata metadata,
        string translationName,
        Func<IEnumerable<string>> sampleProvider)
    {
        if (!string.IsNullOrWhiteSpace(languageOverride))
            return languageOverride.Trim();

        // Some entries in the legacy catalogue have a blank language or an
        // incorrect generic label. Clear translation-name hints are more
        // specific than those broad catalogue values (for example, French Bible).
        string languageNameHint = metadata.Name ?? translationName;
        if (TranslationLanguageDetector.TryInferFromName(
            languageNameHint,
            metadata.Abbreviation,
            out string inferredFromName))
        {
            return inferredFromName;
        }

        if (!string.IsNullOrWhiteSpace(metadata.Language))
            return metadata.Language;

        return TranslationLanguageDetector.Detect(sampleProvider()) ?? "Unknown";
    }

    private string UseTranslation(string selector)
    {
        int id = ResolveTranslation(selector);
        _database.UseTranslation(id);
        ActiveTranslationChanged?.Invoke();
        var translation = _database.GetTranslations().Single(item => item.Id == id);
        return $"Now using translation {id}: {translation.Name} ({translation.Language}).";
    }

    private string RemoveTranslation(string selector)
    {
        int id = ResolveTranslation(selector);
        if (_database.IsBuiltInTranslation(id))
            throw new InvalidOperationException("The built-in Tagalog and English translations are protected.");

        string name = _database.GetTranslations().Single(item => item.Id == id).Name;
        bool wasActive = _database.TranslationNumber() == id;
        _database.RemoveImportedTranslation(id);
        if (wasActive)
            ActiveTranslationChanged?.Invoke();
        return wasActive
            ? $"Removed translation {id}: {name}. Returned to Tagalog."
            : $"Removed translation {id}: {name}.";
    }

    private string TranslationInfo(string selector)
    {
        int id = ResolveTranslation(selector);
        var translation = _database.GetTranslations().Single(item => item.Id == id);
        string active = id == _database.TranslationNumber() ? "Yes" : "No";
        var coverage = _database.GetTranslationCoverage(id);
        return $"ID: {translation.Id}{Environment.NewLine}" +
            $"Name: {translation.Name}{Environment.NewLine}" +
            $"Language: {translation.Language}{Environment.NewLine}" +
            $"Active: {active}{Environment.NewLine}" +
            $"Built-in: {(_database.IsBuiltInTranslation(id) ? "Yes" : "No")}{Environment.NewLine}" +
            $"Coverage: {coverage.BookCount} books, {coverage.ChapterCount:N0} chapters, {coverage.VerseCount:N0} verses";
    }

    private int ResolveTranslation(string selector)
    {
        if (int.TryParse(selector, out int id) && _database.HasTranslation(id))
            return id;

        var matches = _database.GetTranslations()
            .Where(item => item.Name.Equals(selector, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return matches.Count switch
        {
            1 => matches[0].Id,
            0 => throw new ArgumentException($"No installed translation matches '{selector}'. Use `translate list` to see IDs."),
            _ => throw new ArgumentException(
                $"'{selector}' is ambiguous. Use one of these IDs: {string.Join(", ", matches.Select(item => item.Id))}.")
        };
    }

    private static string FormatImported(
        (int TranslationId, int VerseCount, int BookCount, int ChapterCount) result,
        string name,
        string language) =>
        $"Imported translation {result.TranslationId}: {name} ({language})." + Environment.NewLine +
        $"{result.VerseCount:N0} verses across {result.BookCount} books and {result.ChapterCount:N0} chapters." + Environment.NewLine +
        $"It is installed but not selected. Use `translate use {result.TranslationId}` to activate it.";

    private static string TrimForColumn(string value, int width) =>
        value.Length <= width ? value : value[..Math.Max(0, width - 1)] + "…";

    private static string ComputeSha256(string path)
    {
        using SHA256 sha = SHA256.Create();
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    private static LegacyMetadata ReadLegacyMetadata(string sourcePath)
    {
        foreach (string metadataDatabase in FindLegacyMetadataDatabases(sourcePath))
        {
            try
            {
                using var connection = new SqliteConnection(
                    new SqliteConnectionStringBuilder
                    {
                        DataSource = metadataDatabase,
                        Mode = SqliteOpenMode.ReadOnly
                    }.ToString());
                connection.Open();

                using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT control.namedb, language.language, control.verabb
                    FROM tblControl AS control
                    LEFT JOIN tblLanguage AS language ON language.languageid = control.language
                    WHERE control.version = $fileName COLLATE NOCASE
                    LIMIT 1;
                    """;
                command.Parameters.AddWithValue("$fileName", Path.GetFileName(sourcePath));
                using var reader = command.ExecuteReader();
                if (!reader.Read())
                    continue;

                string name = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                string language = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                string abbreviation = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                return new LegacyMetadata(
                    string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
                    string.IsNullOrWhiteSpace(language) || language.Trim() == "--" ? null : language.Trim(),
                    string.IsNullOrWhiteSpace(abbreviation) ? null : abbreviation.Trim());
            }
            catch (SqliteException)
            {
                // A nearby Settings folder is optional and may contain a
                // different database. Try the next supported catalogue file.
            }
        }

        return default;
    }

    private static IEnumerable<string> FindLegacyMetadataDatabases(string sourcePath)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        DirectoryInfo? current = new DirectoryInfo(Path.GetDirectoryName(sourcePath)!);

        // Usual layout: <legacy app>/Bibles/<number>.db3 and
        // <legacy app>/Settings/display.db. Walking a few parents also supports
        // an extra folder around the legacy installation.
        for (int depth = 0; current != null && depth < 4; depth++, current = current.Parent)
        {
            string settingsDirectory = Path.Combine(current.FullName, "Settings");
            foreach (string fileName in new[] { "display.db", "display.db.clean", "display123.db" })
            {
                string candidate = Path.Combine(settingsDirectory, fileName);
                if (File.Exists(candidate) && visited.Add(candidate))
                    yield return candidate;
            }
        }
    }

    private static PlainSqliteResult? TryReadPlainSqlite(string path)
    {
        try
        {
            using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = path,
                    Mode = SqliteOpenMode.ReadOnly
                }.ToString());
            connection.Open();

            bool hasTranslations = HasTable(connection, "Translations");
            bool hasVerses = HasTable(connection, "Verses");
            if (hasTranslations && hasVerses)
            {
                var translations = new List<TranslationSource>();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT Id, Name, Language FROM Translations ORDER BY Id;";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    translations.Add(new TranslationSource(
                        reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
                }

                return translations.Count == 0
                    ? null
                    : new PlainSqliteResult(PlainSqliteFormat.NavigationShurely, translations, null);
            }

            if (HasTable(connection, "bible"))
                return new PlainSqliteResult(
                    PlainSqliteFormat.LegacyBible,
                    new List<TranslationSource>(),
                    ReadLegacyPlainVerses(path));

            return null;
        }
        catch (SqliteException)
        {
            // Encrypted source files are expected to fail here. The original
            // app's matching codec provider is attempted next.
            return null;
        }
    }

    private static bool HasPlainSqliteHeader(string path)
    {
        Span<byte> header = stackalloc byte[16];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Read(header) != header.Length)
            return false;

        return header.SequenceEqual("SQLite format 3\0"u8);
    }

    private static bool HasTable(SqliteConnection connection, string tableName)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name LIMIT 1;";
        command.Parameters.AddWithValue("$name", tableName);
        return command.ExecuteScalar() != null;
    }

    private static IEnumerable<ImportedVerse> ReadCanonicalVerses(string path, int translationId)
    {
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString());
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT BookId, Chapter, Verse, Text
            FROM Verses
            WHERE TranslationId = $translationId
            ORDER BY BookId, Chapter, Verse;
            """;
        command.Parameters.AddWithValue("$translationId", translationId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            yield return new ImportedVerse(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetInt32(2),
                reader.GetString(3));
        }
    }

    private static IEnumerable<ImportedVerse> ReadLegacyPlainVerses(string path)
    {
        using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString());
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT `bcv`, `content` FROM `bible` ORDER BY `index`;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            long reference = reader.GetInt64(0);
            int bookId = (int)(reference / 1_000_000L) - 100;
            int chapter = (int)((reference / 1_000L) % 1_000L);
            int verse = (int)(reference % 1_000L);
            yield return new ImportedVerse(bookId, chapter, verse, reader.GetString(1));
        }
    }

    public static string HelpTextForManual => HelpText;

    private const string HelpText = """
        Translation management (administrator privilege required)
          translate list
              List installed translations and their IDs.
          translate add "<database-path>" [--name "<name>"] [--language "<language>"]
              Import one Bible database. Legacy metadata is read automatically when available.
          translate add "<legacy-app-folder-or-Bibles-folder>"
              Import every .db3 Bible database in that folder.
          translate add-all "<legacy-app-folder-or-Bibles-folder>"
              Same as the folder form of translate add; detects each translation separately.
          translate use <id|name>
              Select an installed translation. This does not change the ;x shortcut.
          translate info <id|name>
              Show translation details.
          translate remove <id|name>
              Remove an imported translation. Built-in Tagalog and English are protected.

        ;x remains the quick Tagalog <-> English toggle. Imported translations are selected explicitly.
        """;

    private enum PlainSqliteFormat
    {
        NavigationShurely,
        LegacyBible
    }

    private sealed record TranslationSource(int Id, string Name, string Language);
    private sealed record PlainSqliteResult(
        PlainSqliteFormat Format,
        List<TranslationSource> Translations,
        IEnumerable<ImportedVerse>? Verses);
    private readonly record struct LegacyMetadata(string? Name, string? Language, string? Abbreviation);
}
