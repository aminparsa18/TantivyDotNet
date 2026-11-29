namespace TantivyDotNet.Tests;

/// <summary>
/// Kills a child process (tests/TantivyDotNet.CrashHelper) in the middle of indexing, then checks
/// that the index opens at its last complete commit and that the writer lock was released.
/// </summary>
public class CrashTests(CrashTests.SegmentedIndex segmented) : IClassFixture<CrashTests.SegmentedIndex>
{
    private const int BatchSize = 2000; // must match CrashHelper

    /// <summary>An index of <see cref="Documents"/> documents in 10 segments, built once and copied per test.</summary>
    public sealed class SegmentedIndex : IDisposable
    {
        public const int Documents = 10 * BatchSize;
        private readonly TempDirectory _dir = new("-segmented");

        public SegmentedIndex()
        {
            var schema = new SchemaBuilder().AddStringField("id", stored: true).AddTextField("body", stored: true).Build();
            using var index = SearchIndex.Create(_dir.Path, schema);
            using var writer = index.CreateWriter(new IndexWriterOptions { MergePolicy = MergePolicy.None });
            for (int n = 0; n < Documents; n++)
            {
                writer.AddDocument($$"""{"id": "d{{n}}", "body": "document {{n}}: lorem ipsum dolor sit amet {{n % 97}} {{n % 89}}"}""");
                if (n % BatchSize == BatchSize - 1) writer.Commit();
            }
        }

        internal TempDirectory Copy()
        {
            var copy = new TempDirectory();
            Directory.CreateDirectory(copy.Path);
            foreach (string file in Directory.EnumerateFiles(_dir.Path)) File.Copy(file, Path.Combine(copy.Path, Path.GetFileName(file)));
            return copy;
        }

        public void Dispose() => _dir.Dispose();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(25)]
    [InlineData(80)]
    public void An_index_survives_a_process_killed_during_commits(int delayMs)
    {
        using var dir = new TempDirectory();
        long lastReported;
        using (var helper = new ChildProcess("commit-loop", dir.Path))
        {
            helper.ReadLine();
            lastReported = long.Parse(helper.ReadLine().Split(' ')[1]);
            // The helper is now adding the next batch or committing it.
            Thread.Sleep(delayMs);
            helper.Kill();
        }

        using var index = SearchIndex.Open(dir.Path);
        long count;
        using (var searcher = index.CreateSearcher()) count = searcher.DocumentCount;
        // Commits are all-or-nothing: a whole number of batches, at least the last one reported.
        Assert.Equal(0, count % BatchSize);
        Assert.True(count >= lastReported, $"{count} < {lastReported}");
        // And the commit's files are complete: a crash never damages them.
        var report = index.VerifyIntegrity();
        Assert.True(report.IsIntact, report.ToString());

        // The killed process held the writer lock; the OS released it with the process.
        using (var writer = index.CreateWriter())
        {
            writer.AddDocument("""{"id": "after", "body": "after the crash"}""");
            writer.Commit();
            // Files the crashed process left behind (an unfinished segment) are unused, and can be deleted.
            writer.GarbageCollectFiles();
        }
        using var after = index.CreateSearcher();
        Assert.Equal(count + 1, after.DocumentCount);
        Assert.Equal(1, after.Count(Query.Term("id", "after")));
    }

    /// <summary>
    /// The child force-merges an index of many segments, splits it back into segments (updates,
    /// one commit per batch), and merges again, until it's killed: in the middle of a merge, of
    /// writing a merged segment, or of the commit that publishes it.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(40)]
    [InlineData(120)]
    [InlineData(400)]
    public void An_index_survives_a_process_killed_during_merges(int delayMs)
    {
        const int Documents = SegmentedIndex.Documents;
        using var dir = segmented.Copy();

        using (var helper = new ChildProcess("merge-loop", dir.Path))
        {
            Assert.Equal("merging", helper.ReadLine());
            Thread.Sleep(delayMs);
            helper.Kill();
        }

        using var index = SearchIndex.Open(dir.Path);
        var report = index.VerifyIntegrity();
        Assert.True(report.IsIntact, report.ToString());
        using (var searcher = index.CreateSearcher())
        {
            // Merges and updates never change the documents: each one is there exactly once.
            Assert.Equal(Documents, searcher.DocumentCount);
            foreach (int n in new[] { 0, 1, BatchSize - 1, BatchSize, Documents / 2, Documents - 1 })
            {
                Assert.Equal(1, searcher.Count(Query.Term("id", $"d{n}")));
            }
        }

        // The lock is free, the files the merge left behind can be collected, and merging works.
        using (var writer = index.CreateWriter())
        {
            writer.GarbageCollectFiles();
            writer.ForceMerge(1);
        }
        using var merged = index.CreateSearcher();
        Assert.Equal(Documents, merged.DocumentCount);
        Assert.Equal(1, index.GetStats().SegmentCount);
    }

    [Fact]
    public void A_killed_process_releases_the_writer_lock_and_loses_uncommitted_documents()
    {
        using var dir = new TempDirectory();
        using (var created = SearchIndex.Create(dir.Path, new SchemaBuilder().AddStringField("id", stored: true).AddTextField("body", stored: true).Build()))
        using (var writer = created.CreateWriter())
        {
            writer.AddDocument("""{"id": "committed", "body": "before"}""");
            writer.Commit();
        }

        using var index = SearchIndex.Open(dir.Path);
        using (var helper = new ChildProcess("hold-writer", dir.Path))
        {
            Assert.Equal("ready", helper.ReadLine());
            var busy = Assert.Throws<IndexLockedException>(() => index.CreateWriter().Dispose());
            Assert.Equal(TantivyErrorCode.LockBusy, busy.Code);
            helper.Kill();
        }

        using (var writer = index.CreateWriter()) { }
        using var searcher = index.CreateSearcher();
        Assert.Equal(1, searcher.DocumentCount);
    }
}
