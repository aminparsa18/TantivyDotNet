// Usage: TantivyDotNet.CrashHelper <mode> <index directory>
//   commit-loop  creates the index if needed, then commits batches of BatchSize documents forever,
//                printing "committed <total>" after each commit. The test kills it at some point.
//   merge-loop   opens an index with many segments, prints "merging" and force-merges it down to
//                one segment, then rebuilds segments and merges again, forever. The test kills it
//                in the middle of a merge.
//   hold-writer  opens the index, takes the writer, adds uncommitted documents, prints "ready" and
//                waits to be killed.
//   probe        takes one or more index directories (which may be damaged). For each, prints
//                "== <dir>", then runs every kind of operation on it, printing one "<step> ok" or
//                "<step> <exception type> <code>: <message>" line per step. Runs in a child process
//                so that a native crash fails the test instead of killing the test host.
using TantivyDotNet;

const int BatchSize = 2000;

if (args is ["probe", .. var probed] && probed.Length > 0)
{
    // One process for many directories: starting one per directory dominates the test's time.
    foreach (string probedDir in probed)
    {
        Console.WriteLine($"== {probedDir}");
        Probe(probedDir);
    }
    return 0;
}

if (args.Length != 2)
{
    Console.Error.WriteLine("usage: TantivyDotNet.CrashHelper commit-loop|merge-loop|hold-writer <dir> | probe <dir>...");
    return 2;
}

string mode = args[0], dir = args[1];

using var index = Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any()
    ? SearchIndex.Open(dir)
    : SearchIndex.Create(dir, new SchemaBuilder().AddStringField("id", stored: true).AddTextField("body", stored: true).Build());
// commit-loop keeps the default policy, so background merges are running when it's killed.
var writer = index.CreateWriter(new IndexWriterOptions
{
    HeapBytes = 30_000_000,
    ThreadCount = 1,
    MergePolicy = mode == "merge-loop" ? MergePolicy.None : MergePolicy.Default,
});

switch (mode)
{
    case "commit-loop":
        long total = index.CreateSearcher().DocumentCount;
        for (int batch = 0; ; batch++)
        {
            for (int i = 0; i < BatchSize; i++)
            {
                long n = total + i;
                writer.AddDocument($$"""{"id": "d{{n}}", "body": "document {{n}} of batch {{batch}} with some text to make the commit take a while: lorem ipsum dolor sit amet {{n % 97}} {{n % 89}}"}""");
            }
            writer.Commit();
            total += BatchSize;
            Console.WriteLine($"committed {total}");
        }

    case "merge-loop":
        for (int round = 0; ; round++)
        {
            // A merge replaces many segments with one: meta.json changes only at its very end.
            Console.WriteLine("merging");
            long started = Environment.TickCount64;
            writer.ForceMerge(1);
            Console.WriteLine($"merged in {Environment.TickCount64 - started} ms");
            // Split the content into segments again, without changing the document count: delete
            // and re-add one batch per commit.
            long count = index.CreateSearcher().DocumentCount;
            for (long start = 0; start < count; start += BatchSize)
            {
                for (long n = start; n < Math.Min(start + BatchSize, count); n++)
                {
                    writer.UpdateDocument(Query.Term("id", $"d{n}"), $$"""{"id": "d{{n}}", "body": "document {{n}} rewritten in round {{round}}: lorem ipsum dolor sit amet {{n % 97}} {{n % 89}}"}""");
                }
                writer.Commit();
            }
        }

    case "hold-writer":
        for (int i = 0; i < 100; i++) writer.AddDocument($$"""{"id": "u{{i}}", "body": "uncommitted"}""");
        Console.WriteLine("ready");
        Thread.Sleep(Timeout.Infinite);
        return 0;

    default:
        Console.Error.WriteLine($"unknown mode {mode}");
        return 2;
}

static int Probe(string dir)
{
    SearchIndex? index = null;
    Searcher? searcher = null;
    try
    {
        if (!Step("open", () => index = SearchIndex.Open(dir))) return 0;
        if (Step("searcher", () => searcher = index!.CreateSearcher()))
        {
            // Every file of a segment is read by one of these: postings and term dictionary (term
            // query), positions (phrase), fieldnorms (scoring), fast fields (sort), doc store (hits).
            Step("count", () => searcher!.Count(Query.Term("tag", "even")));
            Step("phrase", () => searcher!.Count(Query.Phrase("body", "lorem ipsum")));
            Step("search", () => searcher!.Search("body:lorem", 1000).Sum(h => h.Document.GetString("id")!.Length));
            Step("sort", () => _ = searcher!.Search(Query.All, new SearchOptions { Limit = 1000, OrderBy = [SortBy.Field("n", descending: true)] }).Count);
        }
        // "verify ok" means no exception; the report follows as "integrity <report>".
        Step("verify", () => Console.WriteLine($"integrity {index!.VerifyIntegrity()}"));
        Step("write", () =>
        {
            using var writer = index!.CreateWriter(new IndexWriterOptions { HeapBytes = 15_000_000, ThreadCount = 1, MergePolicy = MergePolicy.None });
            writer.AddDocument("""{"id": "probe", "tag": "even", "body": "lorem ipsum probe", "n": 1}""");
            writer.Commit();
            writer.ForceMerge(1);
        });
        return 0;
    }
    finally
    {
        searcher?.Dispose();
        index?.Dispose();
    }

    static bool Step(string name, Action action)
    {
        try
        {
            action();
            Console.WriteLine($"{name} ok");
            return true;
        }
        catch (TantivyException e)
        {
            Console.WriteLine($"{name} {e.GetType().Name} {e.Code}: {OneLine(e.Message)}");
        }
        catch (Exception e)
        {
            Console.WriteLine($"{name} {e.GetType().Name}: {OneLine(e.Message)}");
        }
        return false;
    }

    static string OneLine(string s) => s.ReplaceLineEndings(" ");
}
