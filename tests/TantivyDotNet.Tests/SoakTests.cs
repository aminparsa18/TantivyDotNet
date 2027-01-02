using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace TantivyDotNet.Tests;

/// <summary>
/// Indexes, deletes, merges, searches, refreshes and reopens one index for a long time, sampling
/// memory, open index files and threads, and checks that none of them trends upward once warmed
/// up. <see cref="LeakTests"/> covers whole lifecycles repeated for seconds; this covers objects
/// that live for hours, the way a service uses them.
/// <para>
/// Skipped unless <c>TDN_SOAK_MINUTES</c> is set (the Soak workflow, run on demand, runs it for hours).
/// <c>TDN_SOAK_REPORT</c> names a CSV file to write the samples to.
/// </para>
/// </summary>
[Collection(nameof(SoakTests))]
public class SoakTests
{
    // The index holds a rolling window of ids [next - Window, next): each round adds a batch and
    // deletes the oldest one, so its size, and what the process should hold, stays flat.
    private const int Batch = 500;
    private const int Window = 20_000;
    private const int RoundsPerWriter = 500;

    private static Schema Schema() => new SchemaBuilder()
        .AddU64Field("id", stored: true, fast: true)
        .AddTextField("body", stored: true)
        .AddFacetField("cat")
        .Build();

    private static string Body(ulong id) => $"w{id % 7} common text number {id}";

    private static string Doc(ulong id) => $$"""{"id": {{id}}, "body": "{{Body(id)}}", "cat": "/c{{id % 5}}"}""";

    private sealed record Sample(TimeSpan Elapsed, ProcessUsage Usage, long Commits, long Snapshots, long Writers);

    /// <summary>
    /// Checks one snapshot against what every commit guarantees: a whole number of batches, at most
    /// a window, and contiguous ids. Returns its document count.
    /// </summary>
    private static long CheckSnapshot(Searcher searcher)
    {
        long count = searcher.DocumentCount;
        Assert.True(count % Batch == 0 && count <= Window, $"snapshot has {count} documents, which no commit had");
        Assert.Equal(count, searcher.Count(Query.All));

        var r = searcher.Search("common", new SearchOptions
        {
            Limit = 10,
            OrderBy = [SortBy.Field("id", descending: true)],
            Snippets = new SnippetOptions("body"),
            Facets = [new FacetRequest("cat")],
            Aggregations = """{"ids": {"stats": {"field": "id"}}}""",
        });
        Assert.Equal(count, r.TotalCount);
        Assert.Equal(count, r.Facets["cat"].Sum(f => f.Count));
        if (count == 0) return 0;

        var stats = r.Aggregations!.Value.GetProperty("ids");
        ulong min = (ulong)stats.GetProperty("min").GetDouble(), max = (ulong)stats.GetProperty("max").GetDouble();
        Assert.Equal((ulong)count, max - min + 1);
        ulong top = r[0].Document.GetU64("id")!.Value;
        Assert.Equal(max, top);
        Assert.Equal(Body(top), r[0].Document.GetString("body"));
        Assert.Contains("common", r[0].Snippets["body"].ToHtml());
        return count;
    }

    /// <summary>Pages through a whole snapshot with SearchAfter, checking the ids run without gaps.</summary>
    private static void PageThrough(Searcher searcher)
    {
        long count = searcher.DocumentCount, seen = 0;
        ulong? previous = null;
        string? after = null;
        while (true)
        {
            var page = searcher.Search(Query.All, new SearchOptions
            {
                Limit = 1000,
                OrderBy = [SortBy.Field("id")],
                Fields = ["id"],
                SearchAfter = after,
            });
            if (page.Count == 0) break;
            foreach (var hit in page)
            {
                ulong id = hit.Document.GetU64("id")!.Value;
                Assert.True(previous is null || id == previous + 1, $"id {id} after {previous}");
                previous = id;
                seen++;
            }
            after = page[page.Count - 1].Cursor;
        }
        Assert.Equal(count, seen);
    }

    [Fact]
    public void Long_running_indexing_and_searching_stays_flat()
    {
        Assert.SkipUnless(
            double.TryParse(Environment.GetEnvironmentVariable("TDN_SOAK_MINUTES"), CultureInfo.InvariantCulture, out double minutes) && minutes > 0,
            "Set TDN_SOAK_MINUTES to run the soak test.");
        var duration = TimeSpan.FromMinutes(minutes);
        // About 100 samples over the run, between 5 seconds and a minute apart.
        var interval = TimeSpan.FromSeconds(Math.Clamp(duration.TotalSeconds / 100, 5, 60));
        using var csv = Environment.GetEnvironmentVariable("TDN_SOAK_REPORT") is { Length: > 0 } path
            ? new StreamWriter(path) { AutoFlush = true }
            : null;
        csv?.WriteLine("elapsed_s,resident_mb,index_files,threads,commits,snapshots,writers");

        var start = ProcessUsage.Now();
        var samples = new List<Sample>();
        long commits = 0, snapshots = 0, writers = 0;

        using (var dir = new TempDirectory())
        {
            using (var index = SearchIndex.Create(dir.Path, Schema()))
            {
                using var manager = index.CreateSearcherManager(new SearcherManagerOptions { RefreshOnCommit = true });

                void Writer(CancellationToken stop)
                {
                    var random = new Random(1);
                    ulong next = 0;
                    // A new writer every RoundsPerWriter rounds: its lock, arena and threads must go
                    // away with it.
                    while (!stop.IsCancellationRequested)
                    {
                        using var writer = index.CreateWriter(new IndexWriterOptions
                        {
                            HeapBytes = 40_000_000,
                            ThreadCount = 2,
                            MergePolicy = new LogMergePolicy { MinSegments = 4 },
                        });
                        Interlocked.Increment(ref writers);
                        for (int round = 0; round < RoundsPerWriter && !stop.IsCancellationRequested; round++)
                        {
                            for (int i = 0; i < Batch; i++) writer.AddDocument(Doc(next++));
                            if (next > Window)
                                writer.DeleteDocuments(Query.Range("id", next - Window - Batch, next - Window, includeUpper: false));
                            ulong oldest = next > Window ? next - Window : 0;
                            ulong updated = oldest + (ulong)random.NextInt64((long)(next - oldest));
                            writer.UpdateDocument(Query.Term("id", updated), Doc(updated));
                            writer.Commit();
                            Interlocked.Increment(ref commits);
                            if (round % 25 == 24) writer.ForceMerge(2);
                            if (round % 10 == 9) writer.GarbageCollectFiles();
                        }
                    }
                }

                void FreshSearchers(CancellationToken stop)
                {
                    while (!stop.IsCancellationRequested)
                    {
                        using var searcher = index.CreateSearcher();
                        CheckSnapshot(searcher);
                        Interlocked.Increment(ref snapshots);
                    }
                }

                void Managed(CancellationToken stop)
                {
                    for (int i = 0; !stop.IsCancellationRequested; i++)
                    {
                        using (var lease = manager.Acquire())
                        {
                            CheckSnapshot(lease.Searcher);
                            if (i % 50 == 0) PageThrough(lease.Searcher);
                        }
                        if (i % 4 == 0) manager.Refresh();
                        Interlocked.Increment(ref snapshots);
                    }
                }

                // Another SearchIndex on the same directory, with its own searchers and manager,
                // opened and closed over and over; plus the in-RAM path.
                void Reopen(CancellationToken stop)
                {
                    for (int i = 0; !stop.IsCancellationRequested; i++)
                    {
                        using (var other = SearchIndex.Open(dir.Path))
                        {
                            using (var searcher = other.CreateSearcher())
                            {
                                CheckSnapshot(searcher);
                                if (i % 10 == 0) PageThrough(searcher);
                            }
                            using (var otherManager = other.CreateSearcherManager())
                            using (var lease = otherManager.Acquire())
                                CheckSnapshot(lease.Searcher);
                            _ = other.GetStats();
                        }
                        using (var ram = Books.InRam())
                        using (var searcher = ram.CreateSearcher())
                            Assert.Equal(2, searcher.Count("mice"));
                        Interlocked.Increment(ref snapshots);
                    }
                }

                using var stop = new CancellationTokenSource(duration);
                var errors = new ConcurrentQueue<Exception>();
                Action<CancellationToken>[] workers = [Writer, FreshSearchers, FreshSearchers, Managed, Reopen];
                var threads = workers.Select(work => new Thread(() =>
                {
                    try { work(stop.Token); }
                    catch (Exception e) { errors.Enqueue(e); stop.Cancel(); }
                }) { IsBackground = true }).ToArray();
                foreach (var t in threads) t.Start();

                var clock = Stopwatch.StartNew();
                while (!stop.Token.WaitHandle.WaitOne(interval))
                {
                    var sample = new Sample(clock.Elapsed, ProcessUsage.Now(),
                        Interlocked.Read(ref commits), Interlocked.Read(ref snapshots), Interlocked.Read(ref writers));
                    samples.Add(sample);
                    csv?.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"{sample.Elapsed.TotalSeconds:F0},{sample.Usage.ResidentBytes / 1_048_576.0:F1},{sample.Usage.IndexFiles},{sample.Usage.Threads},{sample.Commits},{sample.Snapshots},{sample.Writers}"));
                }
                foreach (var t in threads) Assert.True(t.Join(TimeSpan.FromMinutes(5)), "a worker hung");
                if (!errors.IsEmpty) throw new AggregateException(errors);
                Assert.True(commits > 0 && snapshots > 0, $"{commits} commits, {snapshots} snapshots");

                // With the writer gone, the files on disk are whole and the last commit is what
                // everyone sees.
                var integrity = index.VerifyIntegrity();
                Assert.True(integrity.IsIntact, integrity.ToString());
                using var final = index.CreateSearcher();
                long finalCount = CheckSnapshot(final);
                if (commits >= Window / Batch) Assert.Equal(Window, finalCount);
                PageThrough(final);
            }
        }

        AssertNoGrowth(samples);

        // Everything is disposed: no index file may stay open, and Tantivy's threads exit (some
        // asynchronously, so give them a few seconds).
        var end = ProcessUsage.Now();
        int fileMargin = OperatingSystem.IsWindows() ? 30 : 1;
        for (var settle = Stopwatch.StartNew();
             (end.Threads - start.Threads >= 8 || end.IndexFiles - start.IndexFiles >= fileMargin) && settle.Elapsed < TimeSpan.FromSeconds(10);)
        {
            Thread.Sleep(100);
            end = ProcessUsage.Now();
        }
        Assert.True(end.IndexFiles - start.IndexFiles < fileMargin, $"index files stayed open: {start} -> {end}");
        Assert.True(end.Threads - start.Threads < 8, $"threads stayed: {start} -> {end}.{ProcessUsage.ThreadNames()}");
    }

    /// <summary>
    /// Compares the first and last thirds of the run after a warm-up quarter: the lowest late value
    /// must not exceed the highest early value by more than a margin. Noise (a merge in flight, a
    /// burst of mmaps, the allocator holding on to pages) moves single samples; a leak lifts the
    /// whole late third.
    /// </summary>
    private static void AssertNoGrowth(List<Sample> samples)
    {
        var steady = samples.Skip(samples.Count / 4).ToList();
        if (steady.Count < 9) return; // too short a run to see a trend
        int third = steady.Count / 3;
        var early = steady.Take(third).ToList();
        var late = steady.TakeLast(third).ToList();

        var failures = new StringBuilder();
        void Check(string what, Func<ProcessUsage, long> value, long margin)
        {
            long earlyMax = early.Max(s => value(s.Usage)), lateMin = late.Min(s => value(s.Usage));
            if (lateMin - earlyMax >= margin)
                failures.AppendLine(CultureInfo.InvariantCulture,
                    $"{what}: highest from {early[0].Elapsed:hh\\:mm} to {early[^1].Elapsed:hh\\:mm} was {earlyMax}, lowest from {late[0].Elapsed:hh\\:mm} to {late[^1].Elapsed:hh\\:mm} was {lateMin} (margin {margin})");
        }
        Check("resident MB", u => u.ResidentBytes / 1_048_576, 150);
        // Each segment holds several files open and mapped, and the segment count moves with
        // merges; Windows counts every handle the process has.
        Check("index files", u => u.IndexFiles, OperatingSystem.IsWindows() ? 150 : 40);
        Check("threads", u => u.Threads, 8);
        Assert.True(failures.Length == 0,
            $"usage grew over {samples[^1].Elapsed:hh\\:mm\\:ss} ({samples[^1].Commits} commits, {samples[^1].Snapshots} snapshots, {samples[^1].Writers} writers):\n{failures}{ProcessUsage.ThreadNames()}");
    }
}

/// <summary>Runs <see cref="SoakTests"/> alone: other tests' threads, files and allocations would be counted.</summary>
[CollectionDefinition(nameof(SoakTests), DisableParallelization = true)]
public class SoakTestsCollection;
