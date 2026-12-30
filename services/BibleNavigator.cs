using navigationshurely.models;
using BibleApp.Data;
using navigationshurely.services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Windows.Media;
using System.DirectoryServices;


namespace navigationshurely.Services;

public class BibleNavigator
{
    private const int PsalmsBookId = 19;
    private const int FirstPsalmsChapter = 100;
    private const int LastPsalmsChapter = 150;

    private const int AdminUnlockBookId = 2; // Exodus
    private const int AdminUnlockChapter = 28;
    private const int AdminUnlockVerse = 17;
    private const int AdminUnlockEnglishTranslationId = 2; // King James Version

    private readonly BibleDatabase _database;
    private readonly record struct VerseKey(int BookId, int Chapter, int VerseNumber);
    private readonly record struct SearchFilterCacheKey(
        int ActiveTranslationId,
        int? BookId,
        int? Chapter,
        int? Verse,
        Testament? Testament,
        bool UseCurrentTranslation,
        int TranslationId,
        SearchMode SearchMode,
        bool CaseSensitive);

    // History stores locations, not full bilingual Verse objects. The active
    // CurrentVerse remains a separate UI wrapper with its own selection state.
    private List<VerseKey> History;
    private int indexVisited;
    private int maxUndos = 100;
    // Search collections are always valid, even before the first search.
    // The original null state made an early Enter in Choice mode crash.
    private List<Verse> locatedVerses = new();
    private List<Verse> filteringListedVerses = new();
    private int choiceVerseIndex = 0;
    private SearchRequest? userRequest;
    private SearchFilterCacheKey? _searchFilterCacheKey;
    private List<string>? _cachedSearchFilters;
    private Verse? _selectedSearchVerse;
    private bool isGlobalUiVisible;
    private string searchQuery = string.Empty;
    private string searchPortion = string.Empty;
    private string _lastFilteredSearchPortion = string.Empty;
    private int _filteredReferenceTranslationId = -1;
    private EntireCommandStatus validityCheck;
    private Dictionary<int, VerseReference> markedVerses;
    private readonly AliasCatalogue _aliasCatalog;

    public DiagnosticsService? Diagnostics { get; set; }

    public event Action? HelpRequested;
    public event Action? CopyVerseText;
    public event Action? CopyVerseName;
    public event Action? CopyBothTitleAndText;
    public event Action? InterfaceChange;
    public event Action<State>? DisplaySearchResults;
    public event Action<SearchRequest, string, string, int, long>? SearchRequested;
    public event Action? FiltersHaveChanged;
    public event Action<bool>? SearchUiVisibilityChanged;
    public event Action? UserScrolledSomewhere;
    public event Action<Direct>? ChangeBackgroundPlease;

    public Verse CurrentVerse { get; private set; }

    public BibleNavigator(
        BibleDatabase database,
        Dictionary<int, VerseReference> markedVerses,
        int defaultBook,
        int defaultChapter,
        int defaultVerse,
        AliasCatalogue aliasCatalog)
    {
        _database = database;
        _aliasCatalog = aliasCatalog;

        Verse? initialVerse = _database.GetVerse(
            defaultBook,
            defaultChapter,
            defaultVerse);

        // An imported translation may cover only part of the canon. If the
        // previously saved location is absent, start at its first real verse.
        if (initialVerse == null)
        {
            var first = _database.GetFirstVerseLocation();
            initialVerse = _database.GetVerse(first.BookId, first.Chapter, first.VerseNumber);
        }

        CurrentVerse = initialVerse
            ?? throw new InvalidOperationException("Could not load the first verse of the active translation.");

        History = [new VerseKey(
            CurrentVerse.BookId,
            CurrentVerse.Chapter,
            CurrentVerse.VerseNumber)];

        validityCheck = EntireCommandStatus.Valid;
        isGlobalUiVisible = true;
        searchQuery = string.Empty;
        this.markedVerses = markedVerses ?? new Dictionary<int, VerseReference>();
    }

    /// <summary>Returns a read-only summary without exposing mutable bookmark or
    /// result collections and without invoking the consuming CommandColor API.</summary>
    public string DiagnosticsSnapshot()
    {
        string request = userRequest == null
            ? "<none>"
            : $"Text=\"{userRequest.SearchText}\", Translation={userRequest.TranslationId}, Mode={userRequest.SearchMode}, " +
              $"Book={userRequest.BookId?.ToString() ?? "*"}, Chapter={userRequest.Chapter?.ToString() ?? "*"}, " +
              $"Verse={userRequest.Verse?.ToString() ?? "*"}, Testament={userRequest.Testament?.ToString() ?? "*"}, " +
              $"CaseSensitive={userRequest.CaseSensitive}";

        string marks = markedVerses.Count == 0
            ? "<none>"
            : string.Join(", ", markedVerses.Take(12).Select(pair =>
                $"{(char)pair.Key}={pair.Value.BookId}:{pair.Value.Chapter}:{pair.Value.VerseNumber}"));

        System.Windows.Media.Color colour = validityCheck switch
        {
            EntireCommandStatus.Incomplete => System.Windows.Media.Color.FromRgb(85, 200, 208),
            EntireCommandStatus.Invalid => System.Windows.Media.Color.FromRgb(255, 107, 120),
            EntireCommandStatus.Valid => System.Windows.Media.Color.FromRgb(142, 214, 165),
            _ => System.Windows.Media.Color.FromRgb(197, 206, 216)
        };

        return $"Verse={CurrentVerse.BookId}:{CurrentVerse.Chapter}:{CurrentVerse.VerseNumber} ({CurrentVerse}); " +
            $"Translation={_database.TranslationNumber()} / {_database.TranslationName()}; " +
            $"SearchQuery=\"{searchQuery}\"; SearchPortion=\"{searchPortion}\"; SearchRequest=[{request}]; " +
            $"Results={locatedVerses.Count}; FilteredResults={filteringListedVerses.Count}; " +
            $"SelectedResultIndex={choiceVerseIndex}; HistoryIndex={indexVisited}; HistorySize={History.Count}; " +
            $"HistoryLimit={maxUndos}; Marks={markedVerses.Count} [{marks}]; " +
            $"GlobalInterfaceVisible={isGlobalUiVisible}; Validity={validityCheck}; CommandColour={colour}";
    }

    private void RecordEvent(string eventName, string? payload = null)
    {
        Diagnostics?.RecordEvent(nameof(BibleNavigator), eventName, payload);
    }

    //==========================================================================================================================
    //                                                 ACTUAL NAVIGATION METHODS!
    //==========================================================================================================================


    // =========================================================
    // COMMAND PROCESSING
    // =========================================================

    public void ProcessCommand(Command command)
    {
        if (Diagnostics?.IsCollecting == true)
        {
            Diagnostics.Record(nameof(BibleNavigator), "COMMAND RECEIVED",
                $"Mode={command.Mode}, Direction={command.Direction}, Quantity={command.Quantity}, SearchText=\"{command.SearchText}\"");
        }
        validityCheck = EntireCommandStatus.Valid;
        switch (command.Mode)
        {
            case State.V:
                ProcessVerseCommand(command);
                break;

            case State.C:
                ProcessChapterCommand(command);
                break;

            case State.B:
                ProcessBookCommand(command);
                break;

            case State.S:
                ProcessSemicolonCommand(command);
                break;

            case State.Choice:
                ProcessChoiceCommand(command);
                break;

            default:
                ProcessSearchCommand(command);
                break;
        }

        if (Diagnostics?.IsCollecting == true)
            Diagnostics.Record(nameof(BibleNavigator), "NAVIGATION STATE", "Command processing completed.", DiagnosticsSnapshot());
    }

    private void ProcessVerseCommand(Command command)
    {
        switch (command.Direction)
        {
            case Direct.Down:
                NextVerse(command.Quantity);
                break;

            case Direct.Up:
                PreviousVerse(command.Quantity);
                break;

            case Direct.Absolute:
                {
                    // Verse-number interpolation is chapter-local: when a user
                    // requests a verse number that does not exist in this
                    // translation, land on the nearest real verse in the same
                    // chapter (ties prefer the lower verse number).
                    var destination = _database.GetClosestVerseInChapter(
                        CurrentVerse.BookId,
                        CurrentVerse.Chapter,
                        command.Quantity);

                    if (!SetCurrentVerseAt(
                        destination.BookId,
                        destination.Chapter,
                        destination.VerseNumber))
                    {
                        throw new InvalidOperationException(
                            "The current chapter does not contain a usable verse.");
                    }
                    break;
                }

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(command.Direction));
        }
    }

    private void ProcessChapterCommand(Command command)
    {
        switch (command.Direction)
        {
            case Direct.Down:
                NextChapter(command.Quantity);
                break;

            case Direct.Up:
                PreviousChapter(command.Quantity);
                break;

            case Direct.Absolute:
                {
                    // Chapters 100 through 150 uniquely identify Psalms in this
                    // Bible database. Treat those absolute chapter requests as a
                    // direct route to Psalms even when another book is selected.
                    int destinationBookId =
                        command.Quantity >= FirstPsalmsChapter &&
                        command.Quantity <= LastPsalmsChapter
                            ? PsalmsBookId
                            : CurrentVerse.BookId;

                    GoTo(
                        destinationBookId,
                        command.Quantity,
                        CurrentVerse.VerseNumber);
                    break;
                }

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(command.Direction));
        }
    }

    private void ProcessBookCommand(Command command)
    {
        switch (command.Direction)
        {
            case Direct.Down:
                NextBook(command.Quantity);
                break;

            case Direct.Up:
                PreviousBook(command.Quantity);
                break;

            case Direct.Absolute:
                GoTo(command.Quantity, CurrentVerse.Chapter, CurrentVerse.VerseNumber);
                break;

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(command.Direction));
        }
    }

    private void ProcessSearchCommand(Command command)
    {
        string search = command.SearchText;
        if (string.IsNullOrWhiteSpace(search))
            return;

        userRequest = ParseSearch(search);
        if (Diagnostics?.IsCollecting == true)
            RecordEvent(nameof(FiltersHaveChanged), $"Search request: {userRequest?.SearchText}");
        FiltersHaveChanged?.Invoke();

        if (command.Quantity == 0)
        {
            AbsoluteSearch(search);
        }
    }

    private void ProcessSemicolonCommand(Command command)
    {
        switch (command.Direction)
        {
            case Direct.Down:
                if (command.Quantity == 0)
                    BackInTime();
                break;

            case Direct.Up:
                if (command.Quantity == 0)
                    ForwardInTime();
                break;

            case Direct.Absolute:
                switch (command.Quantity)
                {
                    case 200:
                        TranslationChange();
                        break;

                    case 300:
                        isGlobalUiVisible = !isGlobalUiVisible;
                        RecordEvent(nameof(SearchUiVisibilityChanged), $"visible={isGlobalUiVisible}");
                        SearchUiVisibilityChanged?.Invoke(isGlobalUiVisible);
                        break;

                    case 400:
                        // KeepCurrentVerse();
                        RecordEvent(nameof(HelpRequested));
                        HelpRequested?.Invoke();
                        break;

                    case 500:
                        RecordEvent(nameof(CopyVerseText), CurrentVerse.ToString());
                        CopyVerseText?.Invoke();
                        break;

                    case 600:
                        RecordEvent(nameof(CopyVerseName), CurrentVerse.ToString());
                        CopyVerseName?.Invoke();
                        break;

                    case 700:
                        RecordEvent(nameof(ChangeBackgroundPlease), "Direction=Up");
                        ChangeBackgroundPlease?.Invoke(Direct.Up);
                        break;
                    case 800:
                        RecordEvent(nameof(ChangeBackgroundPlease), "Direction=Down");
                        ChangeBackgroundPlease?.Invoke(Direct.Down);
                        break;
                    case 900:
                        RecordEvent(nameof(CopyBothTitleAndText), CurrentVerse.ToString());
                        CopyBothTitleAndText?.Invoke();
                        break;
                    case 1000:
                        RecordEvent(nameof(InterfaceChange), "Layout toggle requested");
                        InterfaceChange?.Invoke();
                        break;
                    default:
                        if (command.Quantity > 127)
                            AliasPosition(command.Quantity);
                        else if (command.Quantity > 0)
                            SetMarkVerse(command.Quantity);
                        else if (command.Quantity < 0)
                            TeleportToMarkVerse(command.Quantity);
                        break;
                }
                break;

            default:
                break;
        }
    }

    private void ProcessChoiceCommand(Command command)
    {
        switch (command.Direction)
        {
            case Direct.Absolute:
                if (command.Quantity == 0)
                {
                    ChoiceMade();
                }
                else
                {
                    searchPortion = command.SearchText;
                    UpdateFilteredVerses();
                    if (Diagnostics?.IsCollecting == true)
                        RecordEvent(nameof(DisplaySearchResults), $"mode={command.Mode}; filtered={filteringListedVerses.Count}");
                    DisplaySearchResults?.Invoke(command.Mode);
                    if (Diagnostics?.IsCollecting == true)
                        RecordEvent(nameof(UserScrolledSomewhere), $"selected={choiceVerseIndex}; count={filteringListedVerses.Count}");
                    UserScrolledSomewhere?.Invoke();
                }
                break;
            case Direct.Up:
                if (command.Quantity == 0)
                {
                    GCommand(false);
                    break;
                }
                else
                {
                    PanUpAndDown(command.Direction, command.Quantity);
                    break;
                }
            case Direct.Down:
                if (command.Quantity == 0)
                {
                    GCommand(true);
                    break;
                }
                else
                {
                    PanUpAndDown(command.Direction, command.Quantity);
                    break;
                }
        }
    }

    //==========================================================================================================================
    //                                                 HELPERS
    //==========================================================================================================================

    public int VerseEncodedNumber()
    {
        int bookPart = CurrentVerse.BookId;
        int chapterPart = CurrentVerse.Chapter;
        int versePart = CurrentVerse.VerseNumber;
        return bookPart * 1000000 + chapterPart * 1000 + versePart;
    }

    public Dictionary<int, VerseReference> BookMarks()
    {
        return markedVerses;
    }

    public void SetCurrentVerse(Verse verse)
    {
        // Search results are location-only objects. Resolve full biblical data
        // only when the result becomes the active verse.
        if (!SetCurrentVerseAt(
            verse.BookId,
            verse.Chapter,
            verse.VerseNumber))
        {
            throw new InvalidOperationException(
                "The selected search result no longer exists in the database.");
        }
    }

    private bool SetCurrentVerseAt(int bookId, int chapter, int verseNumber)
    {
        // A command that clamps or wraps back to the current location should
        // not allocate another wrapper or touch SQLite/cache state.
        if (CurrentVerse.BookId == bookId &&
            CurrentVerse.Chapter == chapter &&
            CurrentVerse.VerseNumber == verseNumber)
        {
            return true;
        }

        Verse? destination = _database.GetVerse(bookId, chapter, verseNumber);
        if (destination == null)
            return false;

        CurrentVerse = destination;
        Visit(CurrentVerse);
        return true;
    }

    public bool SetCurrentVerseByAlias(string alias)
    {
        // Resolve the alias into its encoded verse reference.
        if (!_aliasCatalog.TryResolve(alias, out int reference))
            return false;

        // Navigate to the actual verse.
        return AliasPosition(reference);
    }


    // =========================================================
    // SEARCH FUNCTIONALITY
    // =========================================================

    private void AbsoluteSearch(string? search)
    {
        // Only the currently selected row carries selection state; clear that
        // one object instead of walking the entire previous result set.
        SetSelectedSearchVerse(null);

        if (userRequest == null)
            return;

        SearchRequest requestSnapshot = CloneSearchRequest(userRequest);
        Action<SearchRequest, string, string, int, long>? handler = SearchRequested;
        if (handler != null)
        {
            // Snapshot all mutable search inputs before handing work to the
            // serialized worker. The WPF window schedules/publishes the result.
            handler(
                requestSnapshot,
                searchQuery,
                _database.DatabasePath,
                _database.TranslationNumber(),
                _database.SearchDataVersion);
            return;
        }

        // Retain the synchronous path for non-WPF consumers which do not wire
        // the background coordinator.
        CompleteSearch(searchQuery, _database.Search(requestSnapshot));
    }

    /// <summary>Applies only the newest background search result on the UI thread.</summary>
    public void CompleteSearch(string query, List<Verse> results)
    {
        SetSelectedSearchVerse(null);
        searchQuery = query ?? string.Empty;
        locatedVerses = results ?? new List<Verse>();
        filteringListedVerses = locatedVerses;
        searchPortion = string.Empty;
        _lastFilteredSearchPortion = string.Empty;
        _filteredReferenceTranslationId = _database.TranslationNumber();
        choiceVerseIndex = 0;

        if (filteringListedVerses.Count > 0)
            SetSelectedSearchVerse(filteringListedVerses[0]);

        if (Diagnostics?.IsCollecting == true)
        {
            Diagnostics.Record(nameof(BibleNavigator), "SEARCH RESULTS",
                $"Search completed: {locatedVerses.Count} result(s).",
                $"Query=\"{searchQuery}\"; Request={DiagnosticsSnapshot()}");
        }

        if (Diagnostics?.IsCollecting == true)
            RecordEvent(nameof(DisplaySearchResults), $"mode={State.Choice}; results={locatedVerses.Count}");
        DisplaySearchResults?.Invoke(State.Choice);
        if (Diagnostics?.IsCollecting == true)
            RecordEvent(nameof(UserScrolledSomewhere), $"selected={choiceVerseIndex}; count={filteringListedVerses.Count}");
        UserScrolledSomewhere?.Invoke();
    }

    private static SearchRequest CloneSearchRequest(SearchRequest request) => new()
    {
        SearchText = request.SearchText,
        LanguageSpecified = request.LanguageSpecified,
        UseCurrentTranslation = request.UseCurrentTranslation,
        OrderSpecified = request.OrderSpecified,
        CaseSensitive = request.CaseSensitive,
        BookId = request.BookId,
        Chapter = request.Chapter,
        Verse = request.Verse,
        Testament = request.Testament,
        TranslationId = request.TranslationId,
        SearchMode = request.SearchMode
    };

    private void ChoiceMade()
    {
        if (filteringListedVerses.Count == 0)
            return;

        if (choiceVerseIndex < 0 ||
            choiceVerseIndex >= filteringListedVerses.Count)
        {
            return;
        }
        Verse verse = filteringListedVerses[choiceVerseIndex];
        GoTo(verse.BookId, verse.Chapter, verse.VerseNumber);
    }

    private void PanUpAndDown(Direct direction, int amount)
    {
        if (filteringListedVerses.Count == 0)
            return;

        // Keep the old index safe even if a previous filter/search changed
        // the result count between navigation commands.
        choiceVerseIndex = Math.Clamp(
            choiceVerseIndex,
            0,
            filteringListedVerses.Count - 1);

        // Promote before negation/addition: amount can be Int32.MinValue,
        // for which multiplying by -1 would overflow and wrap the direction.
        long signedAmount = direction == Direct.Up ? -(long)amount : amount;
        int newIndex = (int)Math.Clamp(
            (long)choiceVerseIndex + signedAmount,
            0L,
            filteringListedVerses.Count - 1L);

        if (newIndex == choiceVerseIndex)
            return;

        choiceVerseIndex = newIndex;
        SetSelectedSearchVerse(filteringListedVerses[choiceVerseIndex]);
        if (Diagnostics?.IsCollecting == true)
            RecordEvent(nameof(UserScrolledSomewhere), $"selected={choiceVerseIndex}; count={filteringListedVerses.Count}");
        UserScrolledSomewhere?.Invoke();
    }

    private void GCommand(bool isItLast)
    {
        if (filteringListedVerses.Count == 0)
            return;

        choiceVerseIndex = Math.Clamp(
            choiceVerseIndex,
            0,
            filteringListedVerses.Count - 1);

        choiceVerseIndex = isItLast
            ? filteringListedVerses.Count - 1
            : 0;
        SetSelectedSearchVerse(filteringListedVerses[choiceVerseIndex]);
        if (Diagnostics?.IsCollecting == true)
            RecordEvent(nameof(UserScrolledSomewhere), $"selected={choiceVerseIndex}; count={filteringListedVerses.Count}");
        UserScrolledSomewhere?.Invoke();
    }

    private void UpdateFilteredVerses()
    {
        int translationId = _database.TranslationNumber();

        if (string.IsNullOrEmpty(searchPortion))
        {
            filteringListedVerses = locatedVerses;
        }
        else
        {
            // Appending to the current filter can only remove candidates. Reuse
            // that already-matching subset; edits/deletions restart from the
            // original search results so substring semantics remain exact.
            bool canNarrowPreviousSubset =
                _filteredReferenceTranslationId == translationId &&
                searchPortion.Length > _lastFilteredSearchPortion.Length &&
                searchPortion.StartsWith(
                    _lastFilteredSearchPortion,
                    StringComparison.OrdinalIgnoreCase);

            List<Verse> source = canNarrowPreviousSubset
                ? filteringListedVerses
                : locatedVerses;
            var filtered = new List<Verse>(source.Count);

            foreach (Verse verse in source)
            {
                if (verse.SearchReferenceText(translationId).Contains(
                    searchPortion,
                    StringComparison.OrdinalIgnoreCase))
                {
                    filtered.Add(verse);
                }
            }

            // If every candidate still matches, retain the source list object
            // so the WPF ListView does not receive an unnecessary new source.
            filteringListedVerses = filtered.Count == source.Count
                ? source
                : filtered;
        }

        _lastFilteredSearchPortion = searchPortion;
        _filteredReferenceTranslationId = translationId;
        choiceVerseIndex = 0;
        SetSelectedSearchVerse(
            filteringListedVerses.Count > 0
                ? filteringListedVerses[0]
                : null);
    }

    private void SetSelectedSearchVerse(Verse? verse)
    {
        if (ReferenceEquals(_selectedSearchVerse, verse))
            return;

        if (_selectedSearchVerse != null)
            _selectedSearchVerse.Selected = false;

        _selectedSearchVerse = verse;
        if (_selectedSearchVerse != null)
            _selectedSearchVerse.Selected = true;
    }

    public List<Verse> LocatedVerses()
    {
        return filteringListedVerses;
    }

    public string ActualSearchQuery()
    {
        return searchQuery;
    }

    public int SelectedSearchIndex()
    {
        return choiceVerseIndex;
    }

    private SearchRequest ParseSearch(string search)
    {
        string[] parts = search.Split(
            ',',
            StringSplitOptions.None
        );

        if (parts.Length != 8)
            throw new ArgumentException(
                "Invalid search command format."
            );

        searchQuery = parts[0];
        SearchRequest request = new()
        {
            SearchText = searchQuery
        };

        ParseBook(parts[1], request);
        ParseChapter(parts[2], request);
        ParseVerse(parts[3], request);
        ParseTestament(parts[4], request);
        ParseLanguage(parts[5], request);
        ParseOrder(parts[6], request);
        ParseCase(parts[7], request);

        return request;
    }

    private void ParseCase(string value, SearchRequest request)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            request.CaseSensitive = false;
            return;
        }

        switch (value)
        {
            case "mt":
                request.CaseSensitive = true;
                break;

            case "mf":
                request.CaseSensitive = false;
                break;

            default:
                throw new ArgumentException(
                    $"Invalid case-sensitivity filter: {value}"
                );
        }
    }

    private void ParseBook(string value, SearchRequest request)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        if (!value.StartsWith('b'))
            throw new ArgumentException(
                $"Invalid book filter: {value}"
            );

        if (!int.TryParse(value[1..], out int bookId))
            throw new ArgumentException(
                $"Invalid book ID: {value}"
            );

        request.BookId = bookId;
    }

    private void ParseChapter(string value, SearchRequest request)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        if (!value.StartsWith('c'))
            throw new ArgumentException(
                $"Invalid chapter filter: {value}"
            );

        string numberPart = value[1..];

        char direction = '\0';

        if (numberPart.EndsWith('j') ||
            numberPart.EndsWith('k'))
        {
            direction = numberPart[^1];
            numberPart = numberPart[..^1];
        }

        if (!int.TryParse(numberPart, out int amount))
            throw new ArgumentException(
                $"Invalid chapter value: {value}"
            );

        request.Chapter = ResolveRelativeValue(
            amount,
            direction,
            CurrentVerse.Chapter
        );
    }

    private void ParseVerse(string value, SearchRequest request)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        if (!value.StartsWith('v'))
            throw new ArgumentException(
                $"Invalid verse filter: {value}"
            );

        string numberPart = value[1..];

        char direction = '\0';

        if (numberPart.EndsWith('j') ||
            numberPart.EndsWith('k'))
        {
            direction = numberPart[^1];
            numberPart = numberPart[..^1];
        }

        if (!int.TryParse(numberPart, out int amount))
            throw new ArgumentException(
                $"Invalid verse value: {value}"
            );

        request.Verse = ResolveRelativeValue(
            amount,
            direction,
            CurrentVerse.VerseNumber
        );
    }

    private static int ResolveRelativeValue(int amount, char direction, int currentValue)
    {
        return direction switch
        {
            '\0' => amount,
            'j' => currentValue + amount,
            'k' => currentValue - amount,
            _ => throw new ArgumentException(
                $"Invalid direction: {direction}"
            )
        };
    }

    private void ParseLanguage(string value, SearchRequest request)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            request.LanguageSpecified = false;
            return;
        }

        // `lc` is an explicit request to search the currently active display
        // translation. An empty language field retains the historic Tagalog
        // default, while `lt` and `le` remain fixed to the two built-ins.
        if (value == "lc")
        {
            request.LanguageSpecified = false;
            request.UseCurrentTranslation = true;
            return;
        }

        request.LanguageSpecified = true;
        request.TranslationId = value switch
        {
            "le" => 2,
            "lt" => 1,
            _ => throw new ArgumentException(
                $"Invalid language filter: {value}"
            )
        };
    }

    private void ParseTestament(string value, SearchRequest request)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;

        if (value == "to")
        {
            request.Testament = Testament.Old;
            return;
        }

        if (value == "tn")
        {
            request.Testament = Testament.New;
            return;
        }

        throw new ArgumentException(
            $"Invalid testament filter: {value}"
        );
    }

    private void ParseOrder(string value, SearchRequest request)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            request.SearchMode = SearchMode.AnyOrder;
            return;
        }

        request.SearchMode = value switch
        {
            "oa" => SearchMode.AnyOrder,
            "os" => SearchMode.StrictOrder,

            _ => throw new ArgumentException(
                $"Invalid search order: {value}"
            )
        };
    }

    // =========================================================
    // SEARCH FILTER DISPLAYS
    // =========================================================

    public List<string> GetActiveSearchFilters()
    {
        // Search mode opens with its filter strip visible, before the first
        // search has been submitted. The parser's starting draft defaults to
        // Tagalog, strict ordering and case-insensitive matching.
        SearchRequest request = userRequest ?? new SearchRequest
        {
            TranslationId = 1,
            SearchMode = SearchMode.StrictOrder,
            CaseSensitive = false
        };

        int activeTranslationId = _database.TranslationNumber();
        var cacheKey = new SearchFilterCacheKey(
            activeTranslationId,
            request.BookId,
            request.Chapter,
            request.Verse,
            request.Testament,
            request.UseCurrentTranslation,
            request.TranslationId,
            request.SearchMode,
            request.CaseSensitive);

        if (_searchFilterCacheKey == cacheKey && _cachedSearchFilters != null)
            return _cachedSearchFilters;

        List<string> filters = new(7);

        if (request.BookId.HasValue)
        {
            filters.Add(
                $"Book: {Verse.GetBookTitle(
                    request.BookId.Value,
                    _database.TranslationNumber())}"
            );
        }

        if (request.Chapter.HasValue)
        {
            filters.Add(
                $"Chapter: {request.Chapter.Value}"
            );
        }

        if (request.Verse.HasValue)
        {
            filters.Add(
                $"Verse: {request.Verse.Value}"
            );
        }

        if (request.Testament.HasValue)
        {
            filters.Add(
                request.Testament.Value == Testament.Old
                    ? "Testament: Old"
                    : "Testament: New"
            );
        }
        filters.Add(request.UseCurrentTranslation
            ? $"Language: Current ({_database.TranslationName()})"
            : request.TranslationId switch
            {
                1 => "Language: Tagalog",
                2 => "Language: English",
                _ => $"Language: {request.TranslationId}"
            });

        filters.Add(
            request.SearchMode switch
            {
                SearchMode.AnyOrder => "Order: Any",
                SearchMode.StrictOrder => "Order: Strict",
                _ => $"Order: {request.SearchMode}"
            }
        );

        filters.Add(
            request.CaseSensitive
            ? "Match-case: True"
            : "Match-case: False"
            );

        _searchFilterCacheKey = cacheKey;
        _cachedSearchFilters = filters;
        return filters;
    }

    public List<AliasSuggestion> GetAliasSuggestions(string prefix)
    {
        return _aliasCatalog.FindMatches(prefix)
            .Select(pair =>
            {
                int book = pair.Value / 1_000_000;
                int chapter = (pair.Value / 1_000) % 1_000;
                int verseNumber = pair.Value % 1_000;

                string bookTitle = Verse.GetBookTitle(
                    book,
                    _database.TranslationNumber());

                return new AliasSuggestion
                {
                    Alias = pair.Key,

                    VerseTitle = $"{bookTitle} {chapter}:{verseNumber}"
                };
            })
            .ToList();
    }

    public string AliasForCurrentVerse()
    {
        string? alias = _aliasCatalog.FindAlias(VerseEncodedNumber());

        if (alias == null)
            return "S-Mode command: No alias found";

        return "S-Mode command: " + alias;
    }


    // =========================================================
    // VERSE NAVIGATION
    // =========================================================

    private void NextVerse(int amount = 1)
    {
        MoveVerseBy(amount);
    }

    private void PreviousVerse(int amount = 1)
    {
        MoveVerseBy(-(long)amount);
    }

    private void MoveVerseBy(long offset)
    {
        // A zero-distance command is a true no-op: it performs no database
        // retrieval, creates no wrapper, and does not add duplicate history.
        if (offset == 0)
            return;

        (int bookId, int chapter, int verseNumber) = _database.MoveVerse(
            CurrentVerse.BookId,
            CurrentVerse.Chapter,
            CurrentVerse.VerseNumber,
            offset);

        if (!SetCurrentVerseAt(bookId, chapter, verseNumber))
        {
            throw new InvalidOperationException(
                "The calculated destination verse does not exist in the database.");
        }
    }


    // =========================================================
    // CHAPTER NAVIGATION
    // =========================================================

    private void NextChapter(long amount = 1)
    {
        if (amount == 0)
            return;

        if (amount < 0)
        {
            PreviousChapter(-amount);
            return;
        }

        var chapters = _database.GetChapters();

        int index = _database.GetChapterIndex(
            CurrentVerse.BookId,
            CurrentVerse.Chapter);

        if (index == -1)
            throw new InvalidOperationException(
                "Current chapter does not exist in the database.");

        index = WrapIndex(index + amount, chapters.Count);

        var destination = chapters[index];

        var location = _database.GetClosestVerseInChapter(
            destination.BookId,
            destination.Chapter,
            CurrentVerse.VerseNumber);

        if (!SetCurrentVerseAt(location.BookId, location.Chapter, location.VerseNumber))
        {
            throw new InvalidOperationException(
                "The destination chapter does not contain a usable verse.");
        }
    }

    private void PreviousChapter(long amount = 1)
    {
        if (amount == 0)
            return;

        if (amount < 0)
        {
            NextChapter(-amount);
            return;
        }

        var chapters = _database.GetChapters();

        int index = _database.GetChapterIndex(
            CurrentVerse.BookId,
            CurrentVerse.Chapter);

        if (index == -1)
            throw new InvalidOperationException(
                "Current chapter does not exist in the database.");

        index = WrapIndex(index - amount, chapters.Count);

        var destination = chapters[index];

        var location = _database.GetClosestVerseInChapter(
            destination.BookId,
            destination.Chapter,
            CurrentVerse.VerseNumber);

        if (!SetCurrentVerseAt(location.BookId, location.Chapter, location.VerseNumber))
        {
            throw new InvalidOperationException(
                "The destination chapter does not contain a usable verse.");
        }
    }


    // =========================================================
    // BOOK NAVIGATION
    // =========================================================

    private void NextBook(long amount = 1)
    {
        if (amount == 0)
            return;

        if (amount < 0)
        {
            PreviousBook(-amount);
            return;
        }

        var books = _database.GetBookIds();

        int index = _database.GetBookIndex(CurrentVerse.BookId);

        if (index == -1)
            throw new InvalidOperationException(
                "Current book does not exist in the database.");

        index = WrapIndex(index + amount, books.Count);

        int destinationBookId = books[index];

        SetBookPosition(
            destinationBookId,
            CurrentVerse.Chapter,
            CurrentVerse.VerseNumber);
    }

    private void PreviousBook(long amount = 1)
    {
        if (amount == 0)
            return;

        if (amount < 0)
        {
            NextBook(-amount);
            return;
        }

        var books = _database.GetBookIds();

        int index = _database.GetBookIndex(CurrentVerse.BookId);

        if (index == -1)
            throw new InvalidOperationException(
                "Current book does not exist in the database.");

        index = WrapIndex(index - amount, books.Count);

        int destinationBookId = books[index];

        SetBookPosition(
            destinationBookId,
            CurrentVerse.Chapter,
            CurrentVerse.VerseNumber);
    }


    // =========================================================
    // ABSOLUTE NAVIGATION
    // =========================================================

    private void GoTo(int bookId, int chapter, int verse)
    {
        var location = _database.ResolveClosestLocation(bookId, chapter, verse);
        if (!SetCurrentVerseAt(location.BookId, location.Chapter, location.VerseNumber))
        {
            throw new InvalidOperationException(
                "The resolved destination verse does not exist in the database.");
        }
    }

    // =========================================================
    // VISITED VERSES
    // =========================================================

    private void BackInTime()
    {
        if (indexVisited <= 0)
        {
            return;
        }
        indexVisited--;
        VerseKey location = History[indexVisited];
        CurrentVerse = _database.GetVerse(
            location.BookId,
            location.Chapter,
            location.VerseNumber)
            ?? throw new InvalidOperationException(
                "A verse in navigation history no longer exists.");
    }

    private void ForwardInTime()
    {
        if (indexVisited >= History.Count - 1)
        {
            return;
        }
        indexVisited++;
        VerseKey location = History[indexVisited];
        CurrentVerse = _database.GetVerse(
            location.BookId,
            location.Chapter,
            location.VerseNumber)
            ?? throw new InvalidOperationException(
                "A verse in navigation history no longer exists.");
    }

    private void Visit(Verse verse)
    {
        if (Diagnostics?.IsCollecting == true)
        {
            Diagnostics.Record(nameof(BibleNavigator), "HISTORY",
                $"Visit {verse.BookId}:{verse.Chapter}:{verse.VerseNumber}");
        }
        var location = new VerseKey(
            verse.BookId,
            verse.Chapter,
            verse.VerseNumber);

        // Avoid duplicate entries when a command resolves to the current
        // location (for example, clamping an absolute request to this verse).
        if (indexVisited >= 0 &&
            indexVisited < History.Count &&
            History[indexVisited] == location)
        {
            return;
        }

        if (indexVisited < History.Count - 1)
        {
            History.RemoveRange(indexVisited + 1, History.Count - indexVisited - 1);
        }

        History.Add(location);
        while (History.Count > maxUndos)
        {
            History.RemoveAt(0);
            indexVisited--;
        }
        indexVisited++;
    }

    // =========================================================
    // INTERNAL HELPERS
    // =========================================================

    private void SetBookPosition(int bookId, int requestedChapter, int requestedVerse)
    {
        var location = _database.ResolveClosestLocation(
            bookId,
            requestedChapter,
            requestedVerse);

        if (!SetCurrentVerseAt(location.BookId, location.Chapter, location.VerseNumber))
        {
            throw new InvalidOperationException(
                "The resolved destination verse does not exist in the database.");
        }
    }

    private bool AliasPosition(int reference)
    {
        int book = reference / 1_000_000;
        int chapter = (reference / 1_000) % 1_000;
        int verse = reference % 1_000;

        return SetCurrentVerseAt(book, chapter, verse);
    }

    private static int WrapIndex(long index, int count)
    {
        return (int)(((index % count) + count) % count);
    }

    private void SetMarkVerse(int character)
    {
        markedVerses[character] = new VerseReference
        {
            BookId = CurrentVerse.BookId,
            Chapter = CurrentVerse.Chapter,
            VerseNumber = CurrentVerse.VerseNumber
        };
    }

    public Color CommandColor()
    {
        switch (validityCheck)
        {
            case EntireCommandStatus.Incomplete:
                return Color.FromRgb(85, 200, 208);
            case EntireCommandStatus.Invalid:
                return Color.FromRgb(255, 107, 120);
            case EntireCommandStatus.Valid:
                return Color.FromRgb(142, 214, 165);
            default:
                return Color.FromRgb(197, 206, 216);
        }
    }

    private void TeleportToMarkVerse(int character)
    {
        character = character * -1;
        if (markedVerses.TryGetValue(character, out VerseReference? hopefulVerse))
        {
            if (!SetCurrentVerseAt(
                hopefulVerse.BookId,
                hopefulVerse.Chapter,
                hopefulVerse.VerseNumber))
            {
                throw new InvalidOperationException(
                    "The bookmarked verse no longer exists in the database.");
            }
        }
        else
        {
            validityCheck = EntireCommandStatus.Invalid;
        }

    }

    /// <summary>
    /// Rehydrates the current verse after an administrator changes the active
    /// translation. Partial translations may not contain the same location, so
    /// the navigator safely falls back to that translation's first verse.
    /// Search results are refreshed too, especially for the `lc` filter.
    /// </summary>
    public void RefreshCurrentVerseForTranslation()
    {
        int book = CurrentVerse.BookId;
        int chapter = CurrentVerse.Chapter;
        int verse = CurrentVerse.VerseNumber;

        Verse? refreshed = _database.GetVerse(book, chapter, verse);
        if (refreshed == null)
        {
            var first = _database.GetFirstVerseLocation();
            refreshed = _database.GetVerse(first.BookId, first.Chapter, first.VerseNumber);
        }

        CurrentVerse = refreshed ?? throw new InvalidOperationException(
            "The selected translation does not contain any readable verses.");

        History = [new VerseKey(CurrentVerse.BookId, CurrentVerse.Chapter, CurrentVerse.VerseNumber)];
        indexVisited = 0;

        SetSelectedSearchVerse(null);

        locatedVerses = new List<Verse>();
        filteringListedVerses = new List<Verse>();
        searchPortion = string.Empty;
        _lastFilteredSearchPortion = string.Empty;
        _filteredReferenceTranslationId = _database.TranslationNumber();
        choiceVerseIndex = 0;

        if (userRequest != null)
        {
            // If an explicitly selected search translation was removed, fall
            // back to the active translation rather than leaving a broken query.
            if (userRequest.LanguageSpecified &&
                !_database.HasTranslation(userRequest.TranslationId))
            {
                userRequest.LanguageSpecified = false;
            }

            AbsoluteSearch(searchQuery);
        }
        else
        {
            DisplaySearchResults?.Invoke(State.Choice);
        }

        RecordEvent(nameof(RefreshCurrentVerseForTranslation),
            $"active={_database.TranslationNumber()}; verse={CurrentVerse.BookId}:{CurrentVerse.Chapter}:{CurrentVerse.VerseNumber}");
    }

    private void TranslationChange()
    {
        // ;x remains the dedicated English/Tagalog toggle. VerseData carries
        // both built-in strings, so no verse-content reload is required here.
        _database.ChangeTranslation();

        // Search results are constrained to coordinates present in the
        // displayed translation. Refresh that intersection after the toggle,
        // including when the query explicitly searches `lc` (current language).
        if (userRequest != null)
            AbsoluteSearch(searchQuery);
    }

    /// <summary>
    /// Checks the verse/translation half of the one-time admin unlock.
    /// Translation ID 2 is explicitly the English King James Version.
    /// Linguist separately requires the exact submitted query "sudo -i".
    /// </summary>
    public bool IsAdminUnlockContextValid()
    {
        return CurrentVerse.BookId == AdminUnlockBookId &&
            CurrentVerse.Chapter == AdminUnlockChapter &&
            CurrentVerse.VerseNumber == AdminUnlockVerse &&
            _database.TranslationNumber() == AdminUnlockEnglishTranslationId;
    }
}
