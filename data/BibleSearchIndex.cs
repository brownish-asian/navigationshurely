using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using navigationshurely.models;

namespace BibleApp.Data;

/// <summary>
/// Persistent substring index for Bible text. The source Bible database may be
/// packaged read-only, so this index lives in LocalAppData and is rebuilt only
/// when the source database changes. Trigrams narrow terms of three or more
/// Unicode characters; instr() predicates retain the original exact semantics
/// and provide the fallback for one- and two-character terms.
/// </summary>
internal sealed class BibleSearchIndex : IDisposable
{
    private const string IndexSchemaVersion = "3";

    private readonly SqliteConnection _sourceConnection;
    private readonly string _sourceDatabasePath;
    private readonly string _indexDatabasePath;
    private SqliteConnection? _indexConnection;
    private readonly HashSet<int> _indexedTranslations = new();
    private bool _isReady;
    private bool _unavailable;
    private bool _invalidateRequested;

    public BibleSearchIndex(SqliteConnection sourceConnection, string sourceDatabasePath)
    {
        _sourceConnection = sourceConnection ?? throw new ArgumentNullException(nameof(sourceConnection));
        _sourceDatabasePath = Path.GetFullPath(sourceDatabasePath);

        string localDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "navigationshurely");
        _indexDatabasePath = Path.Combine(localDirectory, "bible.search.db");
    }

    public void Invalidate() => _invalidateRequested = true;

    public bool TrySearch(
        SearchRequest request,
        string[] words,
        int translationId,
        out List<SearchIndexHit> results)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(words);
        results = null!;

        if (_unavailable)
            return false;

        bool hasIndexedTerm = false;
        foreach (string word in words)
        {
            if (CountUnicodeCharacters(word) >= 3)
            {
                hasIndexedTerm = true;
                break;
            }
        }

        if (!hasIndexedTerm)
            return false;

        try
        {
            EnsureIndexReady();
            EnsureTranslationIndexed(translationId);

            // The trigram tokenizer is case-insensitive, so it produces a
            // superset of candidates for both search modes. The instr()
            // predicates below apply the exact historical SQLite semantics:
            // ordinal byte/codepoint substring for case-sensitive searches,
            // and SQLite's ASCII-only LOWER() for case-insensitive searches.
            // TranslationKey is itself trigram-indexed. Constraining the
            // translation inside MATCH prevents a common word from first
            // expanding to matches across every imported translation.
            string translationKey = GetTranslationKey(translationId);
            string matchExpression = string.Join(" AND ",
                new[] { $"TranslationKey : \"{translationKey}\"" }
                    .Concat(words
                        .Where(word => CountUnicodeCharacters(word) >= 3)
                        .Select(word => $"Text : \"{EscapeFtsPhrase(word)}\"")));

            bool includeText = request.SearchMode == SearchMode.StrictOrder;
            var conditions = new List<string>
            {
                "TranslationId = $translationId"
            };

            for (int i = 0; i < words.Length; i++)
            {
                string parameterName = $"$word{i}";
                conditions.Add(request.CaseSensitive
                    ? $"instr(Text, {parameterName}) > 0"
                    : $"instr(LOWER(Text), LOWER({parameterName})) > 0");
            }

            AddLocationConditions(conditions, request);

            using var command = _indexConnection!.CreateCommand();
            command.Parameters.AddWithValue("$match", matchExpression);
            command.Parameters.AddWithValue("$translationId", translationId);

            for (int i = 0; i < words.Length; i++)
                command.Parameters.AddWithValue($"$word{i}", words[i]);

            AddLocationParameters(command, request);

            string selectedColumns = includeText
                ? "BookId, Chapter, Verse, Text"
                : "BookId, Chapter, Verse";

            command.CommandText = $"""
                SELECT {selectedColumns}
                FROM SearchTextFts
                WHERE SearchTextFts MATCH $match
                  AND {string.Join(" AND ", conditions)}
                ORDER BY BookId, Chapter, Verse;
                """;

            var indexedResults = new List<SearchIndexHit>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                indexedResults.Add(new SearchIndexHit(
                    reader.GetInt32(0),
                    reader.GetInt32(1),
                    reader.GetInt32(2),
                    includeText ? reader.GetString(3) : null));
            }

            results = indexedResults;
            return true;
        }
        catch (Exception ex) when (
            ex is SqliteException ||
            ex is IOException ||
            ex is UnauthorizedAccessException ||
            ex is System.Security.SecurityException)
        {
            // Search remains available if FTS5 is unavailable, the local
            // index cannot be written, or an index file needs recovery. The
            // caller falls back to the original semantics-preserving SQL scan.
            _unavailable = true;
            DisposeIndexConnection();
            return false;
        }
    }

    private void EnsureIndexReady()
    {
        // Schema and fingerprint validation are startup work, not per-search
        // work. Import/remove operations explicitly invalidate this cache.
        if (_indexConnection != null && _isReady && !_invalidateRequested)
            return;

        if (_indexConnection == null)
        {
            string? directory = Path.GetDirectoryName(_indexDatabasePath);
            if (string.IsNullOrWhiteSpace(directory))
                throw new IOException("The search-index directory could not be resolved.");

            Directory.CreateDirectory(directory);
            var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = _indexDatabasePath,
                    Mode = SqliteOpenMode.ReadWriteCreate
                }.ToString());
            connection.Open();
            _indexConnection = connection;
        }

        using (var schema = _indexConnection.CreateCommand())
        {
            schema.CommandText = """
                CREATE TABLE IF NOT EXISTS SearchIndexMetadata (
                    Key TEXT PRIMARY KEY,
                    Value TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS IndexedTranslations (
                    TranslationId INTEGER PRIMARY KEY
                );
                """;
            schema.ExecuteNonQuery();
        }

        string? storedVersion = ReadMetadata("IndexSchemaVersion");
        if (!string.Equals(storedVersion, IndexSchemaVersion, StringComparison.Ordinal))
        {
            using var migration = _indexConnection.CreateCommand();
            migration.CommandText = """
                DROP TABLE IF EXISTS SearchTextFts;
                CREATE VIRTUAL TABLE SearchTextFts USING fts5(
                    Text,
                    TranslationKey,
                    TranslationId UNINDEXED,
                    BookId UNINDEXED,
                    Chapter UNINDEXED,
                    Verse UNINDEXED,
                    tokenize = 'trigram'
                );
                DELETE FROM IndexedTranslations;
                INSERT OR REPLACE INTO SearchIndexMetadata (Key, Value)
                    VALUES ('IndexSchemaVersion', $version);
                """;
            migration.Parameters.AddWithValue("$version", IndexSchemaVersion);
            migration.ExecuteNonQuery();
        }

        string currentFingerprint = GetSourceFingerprint();
        string? storedFingerprint = ReadMetadata("SourceFingerprint");
        if (_invalidateRequested ||
            !string.Equals(storedFingerprint, currentFingerprint, StringComparison.Ordinal))
        {
            using var reset = _indexConnection.CreateCommand();
            reset.CommandText = """
                DELETE FROM SearchTextFts;
                DELETE FROM IndexedTranslations;
                INSERT OR REPLACE INTO SearchIndexMetadata (Key, Value)
                    VALUES ('SourceFingerprint', $fingerprint);
                """;
            reset.Parameters.AddWithValue("$fingerprint", currentFingerprint);
            reset.ExecuteNonQuery();
            _indexedTranslations.Clear();
            _invalidateRequested = false;
        }

        _isReady = true;
    }

    private string? ReadMetadata(string key)
    {
        using var command = _indexConnection!.CreateCommand();
        command.CommandText = "SELECT Value FROM SearchIndexMetadata WHERE Key = $key LIMIT 1;";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    private string GetSourceFingerprint()
    {
        var source = new FileInfo(_sourceDatabasePath);
        source.Refresh();
        if (!source.Exists)
            throw new FileNotFoundException("The source Bible database could not be found.", _sourceDatabasePath);

        return string.Concat(
            _sourceDatabasePath,
            "|",
            source.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "|",
            source.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private void EnsureTranslationIndexed(int translationId)
    {
        if (_indexedTranslations.Contains(translationId))
            return;

        using (var check = _indexConnection!.CreateCommand())
        {
            check.CommandText = "SELECT 1 FROM IndexedTranslations WHERE TranslationId = $id LIMIT 1;";
            check.Parameters.AddWithValue("$id", translationId);
            if (check.ExecuteScalar() != null)
            {
                _indexedTranslations.Add(translationId);
                return;
            }
        }

        using var transaction = _indexConnection.BeginTransaction();
        using var sourceCommand = _sourceConnection.CreateCommand();
        sourceCommand.CommandText = """
            SELECT BookId, Chapter, Verse, Text
            FROM Verses
            WHERE TranslationId = $translationId
            ORDER BY BookId, Chapter, Verse;
            """;
        sourceCommand.Parameters.AddWithValue("$translationId", translationId);

        using var reader = sourceCommand.ExecuteReader();
        string translationKey = GetTranslationKey(translationId);
        using var insert = _indexConnection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO SearchTextFts
                (Text, TranslationKey, TranslationId, BookId, Chapter, Verse)
            VALUES
                ($text, $translationKey, $translationId, $bookId, $chapter, $verse);
            """;
        insert.Parameters.Add("$text", SqliteType.Text);
        insert.Parameters.Add("$translationKey", SqliteType.Text);
        insert.Parameters.Add("$translationId", SqliteType.Integer);
        insert.Parameters.Add("$bookId", SqliteType.Integer);
        insert.Parameters.Add("$chapter", SqliteType.Integer);
        insert.Parameters.Add("$verse", SqliteType.Integer);
        insert.Prepare();

        while (reader.Read())
        {
            string text = reader.GetString(3);
            insert.Parameters["$text"].Value = text;
            insert.Parameters["$translationKey"].Value = translationKey;
            insert.Parameters["$translationId"].Value = translationId;
            insert.Parameters["$bookId"].Value = reader.GetInt32(0);
            insert.Parameters["$chapter"].Value = reader.GetInt32(1);
            insert.Parameters["$verse"].Value = reader.GetInt32(2);
            insert.ExecuteNonQuery();
        }

        using (var mark = _indexConnection.CreateCommand())
        {
            mark.Transaction = transaction;
            mark.CommandText = "INSERT OR REPLACE INTO IndexedTranslations (TranslationId) VALUES ($id);";
            mark.Parameters.AddWithValue("$id", translationId);
            mark.ExecuteNonQuery();
        }

        transaction.Commit();
        _indexedTranslations.Add(translationId);
    }

    private static void AddLocationConditions(List<string> conditions, SearchRequest request)
    {
        if (request.BookId.HasValue)
            conditions.Add("BookId = $bookId");
        if (request.Chapter.HasValue)
            conditions.Add("Chapter = $chapter");
        if (request.Verse.HasValue)
            conditions.Add("Verse = $verse");
        if (request.Testament.HasValue)
            conditions.Add(request.Testament.Value == Testament.Old ? "BookId <= 39" : "BookId > 39");
    }

    private static void AddLocationParameters(SqliteCommand command, SearchRequest request)
    {
        if (request.BookId.HasValue)
            command.Parameters.AddWithValue("$bookId", request.BookId.Value);
        if (request.Chapter.HasValue)
            command.Parameters.AddWithValue("$chapter", request.Chapter.Value);
        if (request.Verse.HasValue)
            command.Parameters.AddWithValue("$verse", request.Verse.Value);
    }

    private static string GetTranslationKey(int translationId) =>
        "T" + translationId.ToString("D10", System.Globalization.CultureInfo.InvariantCulture);

    private static int CountUnicodeCharacters(string value)
    {
        int count = 0;
        for (int index = 0; index < value.Length; index++, count++)
        {
            if (char.IsHighSurrogate(value[index]) &&
                index + 1 < value.Length &&
                char.IsLowSurrogate(value[index + 1]))
            {
                index++;
            }
        }
        return count;
    }

    private static string EscapeFtsPhrase(string value) => value.Replace("\"", "\"\"", StringComparison.Ordinal);

    private void DisposeIndexConnection()
    {
        _indexConnection?.Dispose();
        _indexConnection = null;
        _isReady = false;
        _indexedTranslations.Clear();
    }

    public void Dispose()
    {
        DisposeIndexConnection();
    }
}

internal readonly record struct SearchIndexHit(
    int BookId,
    int Chapter,
    int VerseNumber,
    string? Text);
