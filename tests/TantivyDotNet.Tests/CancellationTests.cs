using System.Diagnostics;

namespace TantivyDotNet.Tests;

public class CancellationTests
{
    private static readonly SearchOptions All = new() { Limit = 10 };

    [Fact]
    public void A_token_that_is_not_canceled_changes_nothing()
    {
        using var index = Books.InRam();
        using var searcher = index.CreateSearcher();
        using var cts = new CancellationTokenSource();

        var plain = searcher.Search(Query.All, All);
        var withToken = searcher.Search(Query.All, All, cts.Token);
        Assert.Equal(Books.Ids(plain), Books.Ids(withToken));
        Assert.Equal(plain.TotalCount, withToken.TotalCount);
        Assert.Equal(searcher.Count(Query.All), searcher.Count(Query.All, cts.Token));
        Assert.Equal(plain.TotalCount, searcher.Search("*", All, CancellationToken.None).TotalCount);
    }

    [Fact]
    public void A_canceled_token_stops_search_and_count()
    {
        using var index = Books.InRam();
        using var searcher = index.CreateSearcher();
        var token = new CancellationToken(canceled: true);

        var e = Assert.Throws<OperationCanceledException>(() => searcher.Search(Query.All, All, token));
        Assert.Equal(token, e.CancellationToken);
        Assert.Throws<OperationCanceledException>(() => searcher.Search("mice", All, token));
        Assert.Throws<OperationCanceledException>(() => searcher.Count(Query.All, token));
        // The searcher is still usable.
        Assert.Equal(searcher.DocumentCount, searcher.Count(Query.All));
    }

    [Fact]
    public void A_canceled_token_stops_force_merge_before_it_merges()
    {
        using var index = SearchIndex.CreateInRam(Books.Schema());
        using var writer = index.CreateWriter(new IndexWriterOptions { MergePolicy = MergePolicy.None });
        for (int i = 0; i < 3; i++)
        {
            writer.AddDocument($$"""{"id": "d{{i}}", "title": "t", "body": "b", "year": 2000}""");
            writer.Commit();
        }

        var token = new CancellationToken(canceled: true);
        var e = Assert.Throws<OperationCanceledException>(() => writer.ForceMerge(1, token));
        Assert.Equal(token, e.CancellationToken);
        Assert.Equal(3, index.GetStats().Segments.Count);

        // The writer is still usable, and a later forced merge does the work.
        writer.ForceMerge(1, CancellationToken.None);
        Assert.Single(index.GetStats().Segments);
        using var searcher = index.CreateSearcher();
        Assert.Equal(3, searcher.DocumentCount);
    }

    [Fact]
    public void Canceling_during_a_search_stops_it()
    {
        // Many segments with stored documents: a search loading every hit takes long enough to be
        // canceled while it runs.
        using var index = SearchIndex.CreateInRam(Books.Schema());
        using (var writer = index.CreateWriter(new IndexWriterOptions { MergePolicy = MergePolicy.None }))
        {
            int n = 0;
            for (int segment = 0; segment < 40; segment++)
            {
                for (int i = 0; i < 1000; i++, n++)
                    writer.AddDocument($$"""{"id": "d{{n}}", "title": "title {{n}}", "body": "{{new string('x', 200)}}", "year": 2000}""");
                writer.Commit();
            }
        }
        using var searcher = index.CreateSearcher();
        var everything = new SearchOptions { Limit = 40_000 };

        var timer = Stopwatch.StartNew();
        Assert.Equal(40_000, searcher.Search(Query.All, everything).Count);
        var full = timer.Elapsed;

        // Cancel partway through, from another thread. The time a search takes varies, so retry with
        // shorter delays until one is canceled mid-search.
        bool canceled = false;
        for (var delay = full / 4; !canceled && delay > TimeSpan.Zero; delay /= 2)
        {
            using var cts = new CancellationTokenSource(delay);
            try
            {
                searcher.Search(Query.All, everything, cts.Token);
            }
            catch (OperationCanceledException e)
            {
                Assert.Equal(cts.Token, e.CancellationToken);
                canceled = true;
            }
        }
        Assert.True(canceled, $"no search was canceled (a full search takes {full})");
        Assert.Equal(40_000, searcher.Search(Query.All, everything).Count);
    }
}
