namespace TantivyDotNet.Tests;

/// <summary>
/// Fills a real (small) file system with an index: the add, commit or merge that runs out of space
/// throws <see cref="TantivyErrorCode.DiskFull"/>, the index stays at its last commit, and the
/// writer works again once there's space. The native tests (committing.rs) cover the same with
/// injected errors at every point of a commit; this checks real OS errors take the same path.
/// </summary>
public class DiskFullTests
{
    // NTFS keeps a large, uneven share of a tiny volume for its own metadata (MFT, log): of 8, 12 and 16 MB
    // it leaves about 3.4, 1.2 and 5.4 MB free. 16 MB leaves room for the reserve and a first commit.
    private static readonly int VolumeMegabytes = OperatingSystem.IsWindows() ? 16 : 8;
    private const int ReserveBytes = 2 << 20;

    /// <summary>A document that compresses poorly, so the volume fills in a few thousand documents.</summary>
    private static string Doc(Random random, int n)
    {
        var words = new string[60];
        for (int i = 0; i < words.Length; i++) words[i] = Convert.ToHexString(BitConverter.GetBytes(random.NextInt64()));
        return $$"""{"id": "d{{n}}", "title": "doc {{n}}", "body": "{{string.Join(' ', words)}}", "year": {{n}}}""";
    }

    [Fact]
    public void Running_out_of_space_throws_DiskFull_and_keeps_the_last_commit()
    {
        using var volume = new SmallVolume(VolumeMegabytes);
        string reserve = Path.Combine(volume.Path, "reserve.bin");
        string indexDir = Path.Combine(volume.Path, "index");
        // Space to give back later.
        File.WriteAllBytes(reserve, new byte[ReserveBytes]);

        using var index = SearchIndex.Create(indexDir, Books.Schema());
        using var writer = index.CreateWriter(new IndexWriterOptions { HeapBytes = 15_000_000, ThreadCount = 1, MergePolicy = MergePolicy.None });
        var random = new Random(42);
        long committed = 0;
        int n = 0;
        TantivyException? full = null;
        while (full is null)
        {
            try
            {
                for (int i = 0; i < 1000; i++) writer.AddDocument(Doc(random, n++));
                writer.Commit();
                committed = n;
            }
            catch (TantivyException e)
            {
                full = e;
            }
            Assert.True(n < 1_000_000, "the volume never filled up");
        }

        Assert.Equal(TantivyErrorCode.DiskFull, full.Code);
        Assert.Contains("rolled back", full.Message);
        Assert.True(committed > 0, "nothing was committed before the disk filled up");
        AssertAtLastCommit();

        // A merge needs room for the merged segment: it fails the same way and changes nothing.
        int segments = index.GetStats().Segments.Count;
        Assert.True(segments > 1, $"{segments} segment(s)");
        var mergeError = Assert.Throws<DiskFullException>(() => writer.ForceMerge(1));
        Assert.Equal(TantivyErrorCode.DiskFull, mergeError.Code);
        AssertAtLastCommit();
        Assert.Equal(segments, index.GetStats().Segments.Count);

        // With space again, the same writer carries on.
        File.Delete(reserve);
        writer.GarbageCollectFiles(); // the failed merge's partial files
        writer.AddDocument(Doc(random, n++));
        writer.Commit();
        using (var searcher = index.CreateSearcher()) Assert.Equal(committed + 1, searcher.DocumentCount);
        Assert.True(index.VerifyIntegrity().IsIntact);

        void AssertAtLastCommit()
        {
            using var searcher = index.CreateSearcher();
            Assert.Equal(committed, searcher.DocumentCount);
            Assert.True(index.VerifyIntegrity().IsIntact);
            // Every committed document is readable.
            Assert.Equal((int)Math.Min(committed, 1000), searcher.Search(Query.All, (int)Math.Min(committed, 1000)).Count(h => h.Document.GetString("id") is not null));
        }
    }

    /// <summary>A batch fails as a single add does: DiskFull, rolled back to the last commit.</summary>
    [Fact]
    public void A_batch_that_runs_out_of_space_rolls_back_to_the_last_commit()
    {
        using var volume = new SmallVolume(VolumeMegabytes);
        using var index = SearchIndex.Create(Path.Combine(volume.Path, "index"), Books.Schema());
        using var writer = index.CreateWriter(new IndexWriterOptions { HeapBytes = 15_000_000, ThreadCount = 1, MergePolicy = MergePolicy.None });
        var random = new Random(3);
        long committed = 0;
        int n = 0;
        TantivyException? full = null;
        while (full is null)
        {
            var ndjson = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                string.Concat(Enumerable.Range(0, 1000).Select(_ => Doc(random, n++) + "\n"))));
            try
            {
                Assert.Equal(1000, writer.AddDocumentsFromNdjson(ndjson));
                writer.Commit();
                committed = n;
            }
            catch (TantivyException e)
            {
                full = e;
            }
            Assert.True(n < 1_000_000, "the volume never filled up");
        }

        Assert.Equal(TantivyErrorCode.DiskFull, full.Code);
        Assert.Contains("rolled back", full.Message);
        // Not blamed on a document: the message is the native one.
        Assert.DoesNotContain("wasn't added", full.Message);
        using var searcher = index.CreateSearcher();
        Assert.True(committed > 0);
        Assert.Equal(committed, searcher.DocumentCount);
        Assert.True(index.VerifyIntegrity().IsIntact);
    }

    [Fact]
    public void An_index_reopened_after_the_disk_filled_up_is_at_its_last_commit()
    {
        using var volume = new SmallVolume(VolumeMegabytes);
        string indexDir = Path.Combine(volume.Path, "index");
        long committed = 0;
        var random = new Random(7);
        using (var index = SearchIndex.Create(indexDir, Books.Schema()))
        using (var writer = index.CreateWriter(new IndexWriterOptions { HeapBytes = 15_000_000, ThreadCount = 1 }))
        {
            // The default merge policy: background merges also run into the full disk.
            try
            {
                for (int n = 0; ; )
                {
                    for (int i = 0; i < 1000; i++) writer.AddDocument(Doc(random, n++));
                    writer.Commit();
                    committed = n;
                }
            }
            catch (TantivyException e) when (e.Code == TantivyErrorCode.DiskFull)
            {
            }
        }

        using var reopened = SearchIndex.Open(indexDir);
        Assert.True(reopened.VerifyIntegrity().IsIntact);
        using var searcher = reopened.CreateSearcher();
        Assert.Equal(committed, searcher.DocumentCount);
    }
}
