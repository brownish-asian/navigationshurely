using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BibleApp.Data;
using navigationshurely.models;

namespace navigationshurely.Services;

/// <summary>
/// Serializes database searches on one background worker. The worker owns a
/// separate BibleDatabase/SQLite connection and FTS sidecar connection; no
/// search query or first-time index build runs on the WPF dispatcher.
/// </summary>
internal sealed class BibleSearchCoordinator : IDisposable
{
    private readonly Channel<SearchWorkItem> _queue;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Action<BibleSearchWorkResult> _publish;

    private CancellationTokenSource? _debounceCancellation;
    private BibleDatabase? _workerDatabase;
    private string? _workerDatabasePath;
    private long _workerDatabaseVersion = long.MinValue;
    private long _latestGeneration;
    private int _disposed;

    public BibleSearchCoordinator(Action<BibleSearchWorkResult> publish)
    {
        _publish = publish ?? throw new ArgumentNullException(nameof(publish));
        _queue = Channel.CreateBounded<SearchWorkItem>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

        // Keep the worker on one dedicated thread so its SQLite connections are
        // created, used serially, and disposed by the same owner thread.
        var workerThread = new Thread(ProcessQueue)
        {
            IsBackground = true,
            Name = "NavigationShurely Bible search worker"
        };
        workerThread.Start();
    }

    public long LatestGeneration => Interlocked.Read(ref _latestGeneration);

    public static bool HasIndexedTerm(string searchText)
    {
        foreach (string word in (searchText ?? string.Empty).Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries))
        {
            if (CountUnicodeCharacters(word) >= 3)
                return true;
        }

        return false;
    }

    public long ScheduleDebounced(
        SearchRequest request,
        string searchQuery,
        string databasePath,
        int displayTranslationId,
        long databaseVersion,
        TimeSpan delay)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return LatestGeneration;

        long generation = Interlocked.Increment(ref _latestGeneration);
        CancelPendingDebounce();

        var item = CreateWorkItem(
            generation,
            request,
            searchQuery,
            databasePath,
            displayTranslationId,
            databaseVersion);

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _debounceCancellation = cancellation;
        _ = EnqueueAfterDelayAsync(item, delay, cancellation);
        return generation;
    }

    public long ScheduleImmediate(
        SearchRequest request,
        string searchQuery,
        string databasePath,
        int displayTranslationId,
        long databaseVersion)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return LatestGeneration;

        long generation = Interlocked.Increment(ref _latestGeneration);
        CancelPendingDebounce();

        SearchWorkItem item = CreateWorkItem(
            generation,
            request,
            searchQuery,
            databasePath,
            displayTranslationId,
            databaseVersion);
        _queue.Writer.TryWrite(item);
        return generation;
    }

    /// <summary>
    /// Invalidates an in-flight result and all queued/debounced requests. SQLite
    /// calls are allowed to finish on their owner thread; their results are
    /// rejected by generation before they can reach the UI.
    /// </summary>
    public void Invalidate()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        Interlocked.Increment(ref _latestGeneration);
        CancelPendingDebounce();
    }

    private static SearchWorkItem CreateWorkItem(
        long generation,
        SearchRequest request,
        string searchQuery,
        string databasePath,
        int displayTranslationId,
        long databaseVersion)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        return new SearchWorkItem(
            generation,
            CloneRequest(request),
            searchQuery ?? string.Empty,
            databasePath,
            displayTranslationId,
            databaseVersion);
    }

    private async Task EnqueueAfterDelayAsync(
        SearchWorkItem item,
        TimeSpan delay,
        CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(delay, cancellation.Token).ConfigureAwait(false);
            if (item.Generation == LatestGeneration &&
                Volatile.Read(ref _disposed) == 0)
            {
                _queue.Writer.TryWrite(item);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // A newer draft or explicit submission superseded this request.
        }
        finally
        {
            Interlocked.CompareExchange(ref _debounceCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private void CancelPendingDebounce()
    {
        CancellationTokenSource? cancellation =
            Interlocked.Exchange(ref _debounceCancellation, null);
        if (cancellation == null)
            return;

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The delay already completed and disposed its own source.
        }
    }

    private void ProcessQueue()
    {
        try
        {
            while (true)
            {
                SearchWorkItem item;
                try
                {
                    // Blocking is intentional on this dedicated worker thread;
                    // it keeps every SQLite operation on one connection owner.
                    item = _queue.Reader.ReadAsync(_shutdown.Token)
                        .AsTask().GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
                {
                    break;
                }
                catch (ChannelClosedException)
                {
                    break;
                }

                if (item.Generation != LatestGeneration)
                    continue;

                try
                {
                    EnsureWorkerDatabase(item);
                    _workerDatabase!.SetSearchWorkerTranslation(item.DisplayTranslationId);

                    // BibleDatabase.Search performs both the SQL search and any
                    // cold FTS index construction on this dedicated worker.
                    List<Verse> results = _workerDatabase.Search(item.Request);
                    if (item.Generation != LatestGeneration)
                        continue;

                    Publish(new BibleSearchWorkResult(
                        item.Generation,
                        item.SearchQuery,
                        item.DisplayTranslationId,
                        item.DatabaseVersion,
                        results,
                        null));
                }
                catch (Exception ex)
                {
                    if (item.Generation == LatestGeneration)
                    {
                        Publish(new BibleSearchWorkResult(
                            item.Generation,
                            item.SearchQuery,
                            item.DisplayTranslationId,
                            item.DatabaseVersion,
                            null,
                            ex));
                    }
                }
            }
        }
        finally
        {
            // The SQLite connection is disposed by the same thread that owns it.
            _workerDatabase?.DisposeSearchWorker();
            _workerDatabase = null;
        }
    }

    private void EnsureWorkerDatabase(SearchWorkItem item)
    {
        if (_workerDatabase != null &&
            string.Equals(_workerDatabasePath, item.DatabasePath, StringComparison.OrdinalIgnoreCase) &&
            _workerDatabaseVersion == item.DatabaseVersion)
        {
            return;
        }

        _workerDatabase?.DisposeSearchWorker();
        _workerDatabase = BibleDatabase.CreateSearchWorker(
            item.DatabasePath,
            item.DisplayTranslationId);
        _workerDatabasePath = item.DatabasePath;
        _workerDatabaseVersion = item.DatabaseVersion;
    }

    private void Publish(BibleSearchWorkResult result)
    {
        try
        {
            _publish(result);
        }
        catch
        {
            // A closing dispatcher may reject a final callback. Search work
            // must not terminate the serialized worker because of that race.
        }
    }

    private static SearchRequest CloneRequest(SearchRequest request) => new()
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Interlocked.Increment(ref _latestGeneration);
        CancelPendingDebounce();
        _queue.Writer.TryComplete();
        _shutdown.Cancel();
    }

    private sealed record SearchWorkItem(
        long Generation,
        SearchRequest Request,
        string SearchQuery,
        string DatabasePath,
        int DisplayTranslationId,
        long DatabaseVersion);
}

internal sealed record BibleSearchWorkResult(
    long Generation,
    string SearchQuery,
    int DisplayTranslationId,
    long DatabaseVersion,
    List<Verse>? Results,
    Exception? Error);
