using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using navigationshurely.models;
using navigationshurely.services;
using System.IO;

namespace BibleApp.Data;

public class BibleDatabase
{
    private const int VerseCacheCapacity = 512;

    private readonly SqliteConnection _connection;
    private int translationNumber;
    private static BibleDatabase? databaseInstance;

    // Verse content is immutable and shared. Verse is only a lightweight,
    // per-consumer wrapper because its Selected property is mutable UI state.
    private readonly Dictionary<VerseKey, LinkedListNode<VerseCacheEntry>> _verseCache = new();
    private readonly LinkedList<VerseCacheEntry> _verseCacheLru = new();

    // Bible structure is read-only for the lifetime of a translation. Load it
    // in one covering-index query and reuse it for navigation and clamping.
    private int _catalogTranslationNumber;
    private List<ChapterInfo>? _chapterCatalog;
    private List<(int BookId, int Chapter)>? _chapters;
    private List<int>? _bookIds;
    private Dictionary<(int BookId, int Chapter), int>? _chapterIndexes;
    private Dictionary<(int BookId, int Chapter), int>? _maxVerses;
    private Dictionary<int, int>? _maxChapters;
    private long _totalVerseCount;
    private long _cacheHits;
    private long _cacheMisses;
    private readonly Queue<string> _recentOperations = new();

    public DiagnosticsService? Diagnostics { get; set; }

    private readonly record struct VerseKey(int BookId, int Chapter, int VerseNumber);

    private sealed record VerseCacheEntry(VerseKey Key, VerseData Data);

    private sealed record ChapterInfo(
        int BookId,
        int Chapter,
        int MaxVerse,
        long FirstVerseIndex);


    private BibleDatabase(string databasePath)
    {
        string connectionString = $"Data Source={databasePath}";
        _connection = new SqliteConnection(connectionString);
        _connection.Open();
    }

    public static BibleDatabase Master(int translationNumber)
    {
        if (databaseInstance == null)
        {
            databaseInstance = new BibleDatabase(Path.Combine(AppContext.BaseDirectory, "data", "bible.db"));
        }

        if (databaseInstance.translationNumber != translationNumber)
            databaseInstance.InvalidateChapterCatalog();

        databaseInstance.translationNumber = translationNumber;
        return databaseInstance;
    }

    public static BibleDatabase Master()
    {
        if (databaseInstance == null)
        {
            databaseInstance = new BibleDatabase("data/bible.db");
            databaseInstance.translationNumber = 1;
        }

        return databaseInstance;
    }

    /// <summary>Reads only already-maintained database state; it performs no SQL.</summary>
    public string DiagnosticsSnapshot()
    {
        string connectionState = _connection.State.ToString();
        string catalogue = _chapterCatalog == null
            ? "not loaded"
            : $"loaded for translation {_catalogTranslationNumber}, {_chapterCatalog.Count} chapters / {_totalVerseCount:N0} verses";
        string recent = _recentOperations.Count == 0
            ? "<none>"
            : string.Join(" | ", _recentOperations);

        return $"Translation={translationNumber} ({TranslationName()}); Connection={connectionState}; " +
            $"VerseCache={_verseCache.Count}/{VerseCacheCapacity}; Hits={_cacheHits}; Misses={_cacheMisses}; " +
            $"ChapterCatalogue={catalogue}; RecentOperations={recent}";
    }

    private void RecordOperation(string operation, string details)
    {
        string record = $"{DateTime.Now:HH:mm:ss.fff} {operation}: {details}";
        _recentOperations.Enqueue(record);
        while (_recentOperations.Count > 24)
            _recentOperations.Dequeue();
        Diagnostics?.Record(nameof(BibleDatabase), "DATABASE", operation, details);
    }

    public string TranslationName()
    {
        if (translationNumber == 1)
            return "ANG DATING BIBLIA";

        if (translationNumber == 2)
            return "KING JAMES VERSION";

        return translationNumber.ToString();
    }

    public int TranslationNumber()
    {
        return translationNumber;
    }

    public void ChangeTranslation()
    {
        int oldTranslation = translationNumber;
        if (translationNumber == 1)
            translationNumber = 2;
        else if (translationNumber == 2)
            translationNumber = 1;

        // Keep the verse-data cache: it contains both translations. Only the
        // structural catalogue is keyed to the active translation.
        InvalidateChapterCatalog();
        RecordOperation("ChangeTranslation", $"{oldTranslation} -> {translationNumber} ({TranslationName()})");
    }

    // ---------------------------------------------------------
    // TRANSLATIONS
    // ---------------------------------------------------------

    public List<(int Id, string Name, string Language)> GetTranslations()
    {
        using var command = _connection.CreateCommand();

        command.CommandText = """
            SELECT Id, Name, Language
            FROM Translations
            ORDER BY Id;
            """;

        using var reader = command.ExecuteReader();

        var translations = new List<(int Id, string Name, string Language)>();

        while (reader.Read())
        {
            translations.Add((
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2)
            ));
        }

        return translations;
    }

    // ---------------------------------------------------------
    // VERSE
    // ---------------------------------------------------------

    public Verse? GetVerse(int bookId, int chapter, int verseNumber)
    {
        try
        {
            bool cacheHit = _verseCache.ContainsKey(new VerseKey(bookId, chapter, verseNumber));
            VerseData? data = GetVerseData(bookId, chapter, verseNumber);
            RecordOperation("GetVerse", $"{bookId}:{chapter}:{verseNumber}; cache={(cacheHit ? "hit" : "miss")}; found={data != null}");
            return data == null ? null : new Verse(data);
        }
        catch (Exception ex)
        {
            RecordOperation("GetVerseError", $"{bookId}:{chapter}:{verseNumber}; {ex}");
            throw;
        }
    }

    private VerseData? GetVerseData(int bookId, int chapter, int verseNumber)
    {
        var key = new VerseKey(bookId, chapter, verseNumber);

        if (_verseCache.TryGetValue(key, out LinkedListNode<VerseCacheEntry>? cached) &&
            cached != null)
        {
            _verseCacheLru.Remove(cached);
            _verseCacheLru.AddFirst(cached);
            _cacheHits++;
            return cached.Value.Data;
        }

        _cacheMisses++;
        RecordOperation("VerseCacheMiss", $"{bookId}:{chapter}:{verseNumber}");

        // TranslationId is part of the table's composite primary key. Naming
        // both IDs allows SQLite to perform two exact primary-key seeks rather
        // than scanning the entire table to aggregate the two matching rows.
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT TranslationId, Text
            FROM Verses
            WHERE TranslationId IN (1, 2)
              AND BookId = $bookId
              AND Chapter = $chapter
              AND Verse = $verse
            ORDER BY TranslationId;
            """;

        command.Parameters.AddWithValue("$bookId", bookId);
        command.Parameters.AddWithValue("$chapter", chapter);
        command.Parameters.AddWithValue("$verse", verseNumber);

        string? tagalogText = null;
        string? englishText = null;

        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                int translationId = reader.GetInt32(0);
                string text = reader.GetString(1);

                if (translationId == 1)
                    tagalogText = text;
                else if (translationId == 2)
                    englishText = text;
            }
        }

        // A location is considered valid when at least one translation exists.
        if (tagalogText == null && englishText == null)
            return null;

        var data = new VerseData(
            bookId,
            chapter,
            verseNumber,
            tagalogText ?? string.Empty,
            englishText ?? string.Empty);

        AddVerseToCache(key, data);
        return data;
    }

    private void AddVerseToCache(VerseKey key, VerseData data)
    {
        var node = new LinkedListNode<VerseCacheEntry>(
            new VerseCacheEntry(key, data));

        _verseCacheLru.AddFirst(node);
        _verseCache[key] = node;

        if (_verseCache.Count <= VerseCacheCapacity)
            return;

        LinkedListNode<VerseCacheEntry>? leastRecentlyUsed = _verseCacheLru.Last;
        if (leastRecentlyUsed == null)
            return;

        _verseCacheLru.RemoveLast();
        _verseCache.Remove(leastRecentlyUsed.Value.Key);
    }

    // ---------------------------------------------------------
    // BOOKS
    // ---------------------------------------------------------

    public IReadOnlyList<int> GetBookIds()
    {
        EnsureChapterCatalog();
        return _bookIds!;
    }

    // ---------------------------------------------------------
    // CHAPTERS
    // ---------------------------------------------------------

    public IReadOnlyList<(int BookId, int Chapter)> GetChapters()
    {
        EnsureChapterCatalog();
        return _chapters!;
    }

    public int GetChapterIndex(int bookId, int chapter)
    {
        EnsureChapterCatalog();
        return _chapterIndexes!.TryGetValue((bookId, chapter), out int index)
            ? index
            : -1;
    }

    public int GetBookIndex(int bookId)
    {
        EnsureChapterCatalog();
        return _bookIds!.IndexOf(bookId);
    }

    // ---------------------------------------------------------
    // VERSE COUNTS / DESTINATION COORDINATES
    // ---------------------------------------------------------

    public int GetMaxVerse(int bookId, int chapter)
    {
        EnsureChapterCatalog();
        return _maxVerses!.TryGetValue((bookId, chapter), out int maxVerse)
            ? maxVerse
            : 0;
    }

    public int GetMaxChapter(int bookId)
    {
        EnsureChapterCatalog();
        return _maxChapters!.TryGetValue(bookId, out int maxChapter)
            ? maxChapter
            : 0;
    }

    /// <summary>
    /// Calculates a verse destination by ordinal position in the Bible. This
    /// preserves chapter/book wrapping without loading every intermediate verse.
    /// </summary>
    public (int BookId, int Chapter, int VerseNumber) MoveVerse(
        int bookId,
        int chapter,
        int verseNumber,
        long offset)
    {
        EnsureChapterCatalog();

        if (_totalVerseCount == 0)
            throw new InvalidOperationException("The Bible database contains no verses.");

        int chapterIndex = GetChapterIndex(bookId, chapter);
        if (chapterIndex < 0)
            throw new InvalidOperationException(
                "Current chapter does not exist in the database.");

        ChapterInfo currentChapter = _chapterCatalog![chapterIndex];
        int clampedVerse = Math.Clamp(verseNumber, 1, currentChapter.MaxVerse);

        long currentOrdinal = currentChapter.FirstVerseIndex + clampedVerse - 1;
        long normalizedOffset = offset % _totalVerseCount;
        long destinationOrdinal = ((currentOrdinal + normalizedOffset) % _totalVerseCount
            + _totalVerseCount) % _totalVerseCount;

        int low = 0;
        int high = _chapterCatalog.Count - 1;

        while (low <= high)
        {
            int middle = low + ((high - low) / 2);
            ChapterInfo candidate = _chapterCatalog[middle];
            long endExclusive = candidate.FirstVerseIndex + candidate.MaxVerse;

            if (destinationOrdinal < candidate.FirstVerseIndex)
                high = middle - 1;
            else if (destinationOrdinal >= endExclusive)
                low = middle + 1;
            else
            {
                int destinationVerse = (int)(
                    destinationOrdinal - candidate.FirstVerseIndex + 1);

                return (
                    candidate.BookId,
                    candidate.Chapter,
                    destinationVerse);
            }
        }

        throw new InvalidOperationException(
            "Could not resolve the destination verse in the chapter catalogue.");
    }

    private void EnsureChapterCatalog()
    {
        if (_chapterCatalog != null &&
            _catalogTranslationNumber == translationNumber)
        {
            return;
        }

        RecordOperation("LoadChapterCatalogue", $"translation={translationNumber}");
        try
        {
            var chapterCatalog = new List<ChapterInfo>(1200);
            var chapters = new List<(int BookId, int Chapter)>(1200);
            var books = new List<int>(66);
            var chapterIndexes = new Dictionary<(int BookId, int Chapter), int>(1200);
            var maxVerses = new Dictionary<(int BookId, int Chapter), int>(1200);
            var maxChapters = new Dictionary<int, int>(66);

            using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT BookId, Chapter, MAX(Verse)
                FROM Verses
                WHERE TranslationId = $translationId
                GROUP BY BookId, Chapter
                ORDER BY BookId, Chapter;
                """;
            command.Parameters.AddWithValue("$translationId", translationNumber);

            long firstVerseIndex = 0;
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    int bookId = reader.GetInt32(0);
                    int chapter = reader.GetInt32(1);
                    int maxVerse = reader.GetInt32(2);
                    int index = chapterCatalog.Count;

                    if (!maxChapters.ContainsKey(bookId))
                        books.Add(bookId);

                    chapters.Add((bookId, chapter));
                    chapterIndexes[(bookId, chapter)] = index;
                    maxVerses[(bookId, chapter)] = maxVerse;
                    maxChapters[bookId] = chapter;
                    chapterCatalog.Add(new ChapterInfo(
                        bookId,
                        chapter,
                        maxVerse,
                        firstVerseIndex));

                    firstVerseIndex += maxVerse;
                }
            }

            _chapterCatalog = chapterCatalog;
            _chapters = chapters;
            _bookIds = books;
            _chapterIndexes = chapterIndexes;
            _maxVerses = maxVerses;
            _maxChapters = maxChapters;
            _totalVerseCount = firstVerseIndex;
            _catalogTranslationNumber = translationNumber;
            RecordOperation("ChapterCatalogueLoaded", $"chapters={_chapterCatalog.Count}; books={_bookIds.Count}; verses={_totalVerseCount}");
        }
        catch (Exception ex)
        {
            RecordOperation("ChapterCatalogueError", ex.ToString());
            throw;
        }
    }

    private void InvalidateChapterCatalog()
    {
        _catalogTranslationNumber = 0;
        _chapterCatalog = null;
        _chapters = null;
        _bookIds = null;
        _chapterIndexes = null;
        _maxVerses = null;
        _maxChapters = null;
        _totalVerseCount = 0;
    }

    // ---------------------------------------------------------
    // SEARCHING
    // ---------------------------------------------------------

    private static Verse CreateSearchLocation(
        int bookId,
        int chapter,
        int verseNumber)
    {
        // Search results only need a location and their own selection state.
        // Full bilingual content is loaded when a result becomes CurrentVerse.
        return new Verse
        {
            BookId = bookId,
            Chapter = chapter,
            VerseNumber = verseNumber
        };
    }

    private static string[] GetSearchWords(string searchText)
    {
        // Split on all whitespace, not just ordinary spaces.
        return (searchText ?? "").Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries
        );
    }

    private int GetSearchTranslationId(SearchRequest request)
    {
        // An explicitly supplied language wins. Otherwise search in the
        // translation currently selected in the application.
        int searchTranslationId = request.LanguageSpecified
            ? request.TranslationId
            : translationNumber;

        if (searchTranslationId != 1 && searchTranslationId != 2)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request.TranslationId),
                searchTranslationId,
                "The search translation must be 1 (Tagalog) or 2 (English)."
            );
        }

        return searchTranslationId;
    }

    private SqliteCommand CreateSearchCommand(
        SearchRequest request,
        string[] words,
        int searchTranslationId,
        bool includeText)
    {
        var command = _connection.CreateCommand();

        var conditions = new List<string>
        {
            "TranslationId = $translationId"
        };

        command.Parameters.AddWithValue("$translationId", searchTranslationId);

        // Search only the requested translation. Every word must occur
        // somewhere in the selected verse text.
        for (int i = 0; i < words.Length; i++)
        {
            string parameterName = $"$word{i}";

            if (request.CaseSensitive)
            {
                conditions.Add($"instr(Text, {parameterName}) > 0");
            }
            else
            {
                conditions.Add(
                    $"instr(LOWER(Text), LOWER({parameterName})) > 0");
            }

            command.Parameters.AddWithValue(parameterName, words[i]);
        }

        AddLocationConditions(command, conditions, request);

        // Search returns only coordinates unless strict ordering needs the
        // matching text for its in-memory positional check. No second join is
        // needed to retrieve both translations for every search hit.
        string selectedColumns = includeText
            ? "BookId, Chapter, Verse, Text"
            : "BookId, Chapter, Verse";

        command.CommandText = $"""
            SELECT {selectedColumns}
            FROM Verses
            WHERE {string.Join(" AND ", conditions)}
            ORDER BY BookId, Chapter, Verse;
            """;

        return command;
    }

    private List<Verse> SearchAnyOrder(
        SearchRequest request,
        string[] words,
        int searchTranslationId)
    {
        using var command = CreateSearchCommand(
            request,
            words,
            searchTranslationId,
            includeText: false);
        using var reader = command.ExecuteReader();

        var results = new List<Verse>();
        while (reader.Read())
        {
            results.Add(CreateSearchLocation(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetInt32(2)));
        }

        return results;
    }

    private List<Verse> SearchStrictOrder(
        SearchRequest request,
        string[] words,
        int searchTranslationId)
    {
        // SQL narrows the result to verses containing every word. Only the
        // selected translation's text is read, one row at a time, for the
        // ordering check. It is not retained in the returned search results.
        using var command = CreateSearchCommand(
            request,
            words,
            searchTranslationId,
            includeText: true);
        using var reader = command.ExecuteReader();

        var results = new List<Verse>();
        while (reader.Read())
        {
            string searchText = reader.GetString(3);
            if (!WordsAppearInOrder(
                searchText,
                words,
                request.CaseSensitive))
            {
                continue;
            }

            results.Add(CreateSearchLocation(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetInt32(2)));
        }

        return results;
    }

    private static bool WordsAppearInOrder(string text, string[] words, bool caseSensitive)
    {
        int position = 0;

        StringComparison comparison = caseSensitive
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        foreach (string word in words)
        {
            position = text.IndexOf(word, position, comparison);

            if (position < 0)
                return false;

            position += word.Length;
        }

        return true;
    }

    private static void AddLocationConditions(SqliteCommand command, List<string> conditions, SearchRequest request)
    {
        if (request.BookId.HasValue)
        {
            conditions.Add("BookId = $bookId");
            command.Parameters.AddWithValue("$bookId", request.BookId.Value);
        }

        if (request.Chapter.HasValue)
        {
            conditions.Add("Chapter = $chapter");
            command.Parameters.AddWithValue("$chapter", request.Chapter.Value);
        }

        if (request.Verse.HasValue)
        {
            conditions.Add("Verse = $verse");
            command.Parameters.AddWithValue("$verse", request.Verse.Value);
        }

        if (request.Testament.HasValue)
        {
            string comparison = request.Testament.Value == Testament.Old
                ? "<= 39"
                : "> 39";

            conditions.Add($"BookId {comparison}");
        }
    }

    public List<Verse> Search(SearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        RecordOperation("Search", $"text=\"{request.SearchText}\"; translation={request.TranslationId}; mode={request.SearchMode}; book={request.BookId}; chapter={request.Chapter}; verse={request.Verse}");

        try
        {
            string[] words = GetSearchWords(request.SearchText);

            if (words.Length == 0)
                return new List<Verse>();

            int searchTranslationId = GetSearchTranslationId(request);

            List<Verse> results = request.SearchMode switch
            {
                SearchMode.AnyOrder => SearchAnyOrder(request, words, searchTranslationId),
                SearchMode.StrictOrder => SearchStrictOrder(request, words, searchTranslationId),
                _ => throw new ArgumentException("Invalid search mode.", nameof(request))
            };
            RecordOperation("SearchCompleted", $"results={results.Count}; translation={searchTranslationId}");
            return results;
        }
        catch (Exception ex)
        {
            RecordOperation("SearchError", ex.ToString());
            throw;
        }
    }
}
