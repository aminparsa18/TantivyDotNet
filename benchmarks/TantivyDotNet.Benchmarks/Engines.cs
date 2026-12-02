using Lucene.Net.Analysis.Standard;
using Lucene.Net.Analysis.Util;
using Lucene.Net.Documents;
using Lucene.Net.Index;
using Lucene.Net.Store;
using Lucene.Net.Util;
using LuceneDocument = Lucene.Net.Documents.Document;
using LuceneDirectory = Lucene.Net.Store.Directory;
using LuceneIndexWriter = Lucene.Net.Index.IndexWriter;
using Rowles.LeanCorpus.Document;
using LeanInt64Field = Rowles.LeanCorpus.Document.Fields.Int64Field;
using LeanMMapDirectory = Rowles.LeanCorpus.Store.MMapDirectory;
using LeanIndexWriter = Rowles.LeanCorpus.Index.Indexer.IndexWriter;
using LeanIndexWriterConfig = Rowles.LeanCorpus.Index.Indexer.IndexWriterConfig;
using LeanStringField = Rowles.LeanCorpus.Document.Fields.StringField;
using LeanTextField = Rowles.LeanCorpus.Document.Fields.TextField;

namespace TantivyDotNet.Benchmarks;

/// <summary>
/// Builds the same index with each engine. All use: id (exact, stored), title and body (tokenized,
/// stored), links (a column for sorting: a Tantivy fast field / a Lucene NumericDocValues field / a
/// LeanCorpus Int64Field with doc values). Analysis is as close as they allow without custom code:
/// Tantivy's default tokenizer (split on non-alphanumerics, lowercase, drop tokens over 40 bytes),
/// Lucene's StandardAnalyzer with no stop words (Unicode word breaks, lowercase) and LeanCorpus's
/// StandardAnalyser with no stop words. None stems.
/// </summary>
public static class Engines
{
    /// <summary>Indexing memory budget, the same for both: Tantivy's writer heap, Lucene's RAM buffer.</summary>
    public const int IndexingBufferMB = 256;

    public static Schema TantivySchema { get; } = new SchemaBuilder()
        .AddStringField("id", stored: true)
        .AddTextField("title", stored: true)
        .AddTextField("body", stored: true)
        .AddU64Field("links", indexed: false, fast: true)
        .Build();

    /// <summary>Indexes with <paramref name="threads"/> Tantivy indexing threads, fed from one thread (the writer isn't thread-safe).</summary>
    public static void BuildTantivy(string dir, List<Article> articles, int threads)
    {
        using var index = SearchIndex.Create(dir, TantivySchema);
        using var writer = index.CreateWriter(heapBytes: IndexingBufferMB * 1024L * 1024, threadCount: threads);
        foreach (var article in articles)
            writer.AddDocument(article, CorpusJson.Default.Article);
        writer.Commit();
        // Dispose waits for background merges, as Lucene's does.
    }

    public static LuceneVersion Version => LuceneVersion.LUCENE_48;

    public static StandardAnalyzer CreateAnalyzer() => new(Version, CharArraySet.Empty);

    /// <summary>
    /// Indexes from <paramref name="threads"/> threads calling <c>AddDocument</c> concurrently (Lucene
    /// indexes on the calling threads, so this is how it uses several cores).
    /// </summary>
    public static void BuildLucene(string dir, List<Article> articles, int threads)
    {
        using var directory = FSDirectory.Open(dir);
        using var analyzer = CreateAnalyzer();
        var config = new IndexWriterConfig(Version, analyzer)
        {
            OpenMode = OpenMode.CREATE,
            RAMBufferSizeMB = IndexingBufferMB,
        };
        using var writer = new LuceneIndexWriter(directory, config);
        if (threads == 1)
        {
            AddRange(writer, articles, 0, articles.Count);
        }
        else
        {
            var chunk = (articles.Count + threads - 1) / threads;
            Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, t =>
                AddRange(writer, articles, t * chunk, Math.Min(articles.Count, (t + 1) * chunk)));
        }
        writer.Commit();
        // Dispose waits for merges by default.
    }

    private static void AddRange(LuceneIndexWriter writer, List<Article> articles, int start, int end)
    {
        // Reuse one Document and its fields per thread, as the Lucene docs recommend for throughput.
        var id = new StringField("id", "", Field.Store.YES);
        var title = new TextField("title", "", Field.Store.YES);
        var body = new TextField("body", "", Field.Store.YES);
        var links = new NumericDocValuesField("links", 0);
        var doc = new LuceneDocument { id, title, body, links };
        for (var i = start; i < end; i++)
        {
            var a = articles[i];
            id.SetStringValue(a.Id);
            title.SetStringValue(a.Title);
            body.SetStringValue(a.Body);
            links.SetInt64Value((long)a.Links);
            writer.AddDocument(doc);
        }
    }

    public static LuceneDirectory OpenLucene(string dir) => FSDirectory.Open(dir);

    /// <summary>
    /// LeanCorpus settings matched to the other two: the same RAM buffer, its StandardAnalyser with stop
    /// words turned off (it removes 33 English ones by default), and <paramref name="threads"/> indexing
    /// workers. Everything else is the default, including durable (fsynced) commits, as in both others.
    /// </summary>
    public static LeanIndexWriterConfig LeanCorpusConfig(int threads) => new()
    {
        RamBufferSizeMB = IndexingBufferMB,
        IndexingConcurrency = threads,
        StopWords = [],
    };

    /// <summary>
    /// Indexes with LeanCorpus. Its writer isn't documented as thread-safe for concurrent
    /// <c>AddDocument</c> calls, so several threads use its own concurrent path,
    /// <c>AddDocumentsConcurrent</c>, fed in batches from one thread (as Tantivy is fed).
    /// </summary>
    public static void BuildLeanCorpus(string dir, List<Article> articles, int threads)
    {
        using var directory = new LeanMMapDirectory(dir);
        using var writer = new LeanIndexWriter(directory, LeanCorpusConfig(threads));
        if (threads == 1)
        {
            foreach (var a in articles)
                writer.AddDocument(ToLeanDocument(a));
        }
        else
        {
            // Fields are immutable, so each article gets a new document; batching bounds how many are alive.
            const int batch = 4096;
            var docs = new List<LeanDocument>(batch);
            foreach (var a in articles)
            {
                docs.Add(ToLeanDocument(a));
                if (docs.Count == batch)
                {
                    writer.AddDocumentsConcurrent(docs);
                    docs = new List<LeanDocument>(batch);
                }
            }
            if (docs.Count > 0) writer.AddDocumentsConcurrent(docs);
        }
        writer.Commit();
        // LeanCorpus schedules background merges only after a commit, and its Dispose cancels running
        // merges (Lucene.NET's and Tantivy's wait for them). Committing once and disposing would leave
        // the index unmerged: 44 segments on this corpus. ForceMerge waits for the background merges,
        // merges down to the segment count the other two engines reach on their own, and commits.
        writer.ForceMerge(LeanCorpusMergedSegments);
    }

    /// <summary>The segment count Lucene.NET and Tantivy reach on this corpus by themselves.</summary>
    public const int LeanCorpusMergedSegments = 4;

    private static LeanDocument ToLeanDocument(Article a)
    {
        var doc = new LeanDocument();
        doc.Add(new LeanStringField("id", a.Id, stored: true));
        doc.Add(new LeanTextField("title", a.Title, stored: true));
        doc.Add(new LeanTextField("body", a.Body, stored: true));
        // Sort column only, like Lucene's NumericDocValuesField and Tantivy's non-indexed fast field.
        doc.Add(new LeanInt64Field("links", (long)a.Links, stored: false));
        return doc;
    }

    public static LeanMMapDirectory OpenLeanCorpus(string dir) => new(dir);

    /// <summary>Returns a fresh, empty directory under artifacts/bench.</summary>
    public static string NewDir(string name)
    {
        var dir = Path.Combine(Corpus.WorkDir, name);
        DeleteDir(dir);
        System.IO.Directory.CreateDirectory(dir);
        return dir;
    }

    public static void DeleteDir(string dir)
    {
        if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, recursive: true);
    }
}
