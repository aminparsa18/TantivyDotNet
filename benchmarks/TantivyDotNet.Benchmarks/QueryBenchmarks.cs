using BenchmarkDotNet.Attributes;
using Lucene.Net.Index;
using Lucene.Net.Search;
using LeanMMapDirectory = Rowles.LeanCorpus.Store.MMapDirectory;
using LuceneQuery = Lucene.Net.Search.Query;
using LuceneTerm = Lucene.Net.Index.Term;
using LuceneTermQuery = Lucene.Net.Search.TermQuery;
using LuceneBooleanQuery = Lucene.Net.Search.BooleanQuery;
using LucenePhraseQuery = Lucene.Net.Search.PhraseQuery;
using LuceneSortField = Lucene.Net.Search.SortField;
using LuceneIndexSearcher = Lucene.Net.Search.IndexSearcher;
using LeanQuery = Rowles.LeanCorpus.Search.Query;
using LeanTermQuery = Rowles.LeanCorpus.Search.Queries.TermQuery;
using LeanBooleanQuery = Rowles.LeanCorpus.Search.Queries.BooleanQuery;
using LeanPhraseQuery = Rowles.LeanCorpus.Search.Queries.PhraseQuery;
using LeanOccur = Rowles.LeanCorpus.Search.Occur;
using LeanSortField = Rowles.LeanCorpus.Search.Scoring.SortField;
using LeanIndexSearcher = Rowles.LeanCorpus.Search.Searcher.IndexSearcher;

namespace TantivyDotNet.Benchmarks;

public enum QueryKind
{
    /// <summary>One common term.</summary>
    Term,
    /// <summary>Two terms, both required.</summary>
    And,
    /// <summary>Two terms, either one.</summary>
    Or,
    /// <summary>A two-word phrase.</summary>
    Phrase,
    /// <summary>One common term, top 10 by a numeric column (incoming links) instead of relevance.</summary>
    SortedByField,
}

/// <summary>
/// Latency of one search on an already-open index (single-threaded): the top 10 hits, with the total
/// match count and each hit's stored fields loaded. Queries are built in code once; TantivyDotNet
/// still serializes its query to JSON on every call, which is part of what's measured. The indexes are
/// built once by <see cref="SharedIndexes"/> and reused. LeanCorpus runs with its default searcher
/// settings: no query result cache (which would only measure cache lookups here), no Block-Max WAND.
/// </summary>
[MemoryDiagnoser]
public class QueryBenchmarks
{
    private DirectoryReader _luceneReader = null!;
    private LuceneIndexSearcher _luceneSearcher = null!;
    private Lucene.Net.Store.Directory _luceneDir = null!;
    private LuceneQuery _luceneQuery = null!;
    private Sort? _luceneSort;

    private SearchIndex _tantivyIndex = null!;
    private Searcher _tantivySearcher = null!;
    private Query _tantivyQuery = null!;
    private SearchOptions _tantivyOptions = null!;

    private LeanMMapDirectory _leanDir = null!;
    private LeanIndexSearcher _leanSearcher = null!;
    private LeanQuery _leanQuery = null!;
    private LeanSortField? _leanSort;

    [Params(QueryKind.Term, QueryKind.And, QueryKind.Or, QueryKind.Phrase, QueryKind.SortedByField)]
    public QueryKind Kind { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var (tantivyDir, luceneDir, leanDir) = SharedIndexes.Ensure();

        _luceneDir = Engines.OpenLucene(luceneDir);
        _luceneReader = DirectoryReader.Open(_luceneDir);
        _luceneSearcher = new LuceneIndexSearcher(_luceneReader);
        _tantivyIndex = SearchIndex.Open(tantivyDir);
        _tantivySearcher = _tantivyIndex.CreateSearcher();
        _tantivyOptions = new SearchOptions { Limit = 10 };
        _leanDir = Engines.OpenLeanCorpus(leanDir);
        _leanSearcher = new LeanIndexSearcher(_leanDir, new Rowles.LeanCorpus.Search.Searcher.IndexSearcherConfig());

        static LuceneTerm T(string text) => new("body", text);
        static LeanTermQuery L(string text) => new("body", text);
        switch (Kind)
        {
            case QueryKind.Term or QueryKind.SortedByField:
                _luceneQuery = new LuceneTermQuery(T("science"));
                _tantivyQuery = Query.Term("body", "science");
                _leanQuery = L("science");
                if (Kind == QueryKind.SortedByField)
                {
                    _luceneSort = new Sort(new LuceneSortField("links", SortFieldType.INT64, reverse: true));
                    _tantivyOptions = new SearchOptions { Limit = 10, OrderBy = [SortBy.Field("links", descending: true)] };
                    _leanSort = LeanSortField.Int64("links", true);
                }
                break;
            case QueryKind.And:
                _luceneQuery = new LuceneBooleanQuery { { new LuceneTermQuery(T("american")), Occur.MUST }, { new LuceneTermQuery(T("football")), Occur.MUST } };
                _tantivyQuery = Query.Term("body", "american") & Query.Term("body", "football");
                _leanQuery = LeanBool(LeanOccur.Must, L("american"), L("football"));
                break;
            case QueryKind.Or:
                _luceneQuery = new LuceneBooleanQuery { { new LuceneTermQuery(T("american")), Occur.SHOULD }, { new LuceneTermQuery(T("football")), Occur.SHOULD } };
                _tantivyQuery = Query.Term("body", "american") | Query.Term("body", "football");
                _leanQuery = LeanBool(LeanOccur.Should, L("american"), L("football"));
                break;
            case QueryKind.Phrase:
                _luceneQuery = new LucenePhraseQuery { T("united"), T("states") };
                _tantivyQuery = Query.Phrase("body", "united states");
                _leanQuery = new LeanPhraseQuery("body", "united", "states");
                break;
        }

        // Sanity check: the engines should agree on the number of matches.
        var lucene = LuceneSearch().Total;
        var tantivy = TantivySearch().Total;
        var lean = LeanCorpusSearch().Total;
        if (lucene == tantivy && tantivy == lean)
            Console.WriteLine($"// {Kind}: {lucene} matches in all engines");
        else
            Console.WriteLine($"// WARNING {Kind}: Lucene matched {lucene}, Tantivy {tantivy}, LeanCorpus {lean}");
    }

    private static LeanBooleanQuery LeanBool(LeanOccur occur, params LeanQuery[] clauses)
    {
        var builder = new LeanBooleanQuery.Builder();
        foreach (var c in clauses) builder.Add(c, occur);
        return builder.Build();
    }

    /// <summary>Ids of all articles that only one engine matches, against Tantivy (call after <see cref="Setup"/>).</summary>
    public (List<string> OnlyLucene, List<string> OnlyTantivy, List<string> OnlyLeanCorpus, List<string> TantivyNotLeanCorpus) DiffMatches()
    {
        var lucene = _luceneSearcher.Search(_luceneQuery, Math.Max(1, _luceneReader.MaxDoc)).ScoreDocs
            .Select(d => _luceneSearcher.Doc(d.Doc).Get("id")).ToHashSet();
        var tantivy = _tantivySearcher.Search(_tantivyQuery, limit: (int)_tantivySearcher.DocumentCount)
            .Select(h => h.Document.GetString("id")!).ToHashSet();
        var lean = _leanSearcher.Search(_leanQuery, Math.Max(1, (int)_tantivySearcher.DocumentCount)).ScoreDocs
            .Select(d => LeanTitleOrId(d.DocId, "id")).ToHashSet();
        return (lucene.Except(tantivy).ToList(), tantivy.Except(lucene).ToList(),
            lean.Except(tantivy).ToList(), tantivy.Except(lean).ToList());
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _luceneReader.Dispose();
        _luceneDir.Dispose();
        _tantivySearcher.Dispose();
        _tantivyIndex.Dispose();
        _leanSearcher.Dispose();
        _leanDir.Dispose();
    }

    [Benchmark(Baseline = true, Description = "Lucene.NET")]
    public (int Total, int Chars) LuceneSearch()
    {
        var top = _luceneSort is null
            ? _luceneSearcher.Search(_luceneQuery, 10)
            : _luceneSearcher.Search(_luceneQuery, null, 10, _luceneSort);
        var chars = 0;
        foreach (var hit in top.ScoreDocs)
            chars += _luceneSearcher.Doc(hit.Doc).Get("title").Length;
        return (top.TotalHits, chars);
    }

    [Benchmark(Description = "TantivyDotNet")]
    public (int Total, int Chars) TantivySearch()
    {
        var results = _tantivySearcher.Search(_tantivyQuery, _tantivyOptions);
        var chars = 0;
        foreach (var hit in results)
            chars += hit.Document.GetString("title")!.Length;
        return ((int)results.TotalCount, chars);
    }

    [Benchmark(Description = "LeanCorpus")]
    public (int Total, int Chars) LeanCorpusSearch()
    {
        var top = _leanSort is null
            ? _leanSearcher.Search(_leanQuery, 10)
            : _leanSearcher.Search(_leanQuery, 10, _leanSort);
        var chars = 0;
        // All stored fields are loaded, as Lucene's Doc() and Tantivy's default do.
        foreach (var hit in top.ScoreDocs)
            chars += LeanTitleOrId(hit.DocId, "title").Length;
        return (top.TotalHits, chars);
    }

    private string LeanTitleOrId(int docId, string field) => LeanStored(_leanSearcher.GetStoredFields(docId), field);

    private static string LeanStored<T>(IReadOnlyDictionary<string, T> fields, string field) => fields[field] switch
    {
        string s => s,
        IReadOnlyList<string> list => list[0],
        var v => v?.ToString() ?? "",
    };
}

/// <summary>
/// The indexes the query benchmarks search: built once per corpus file with 4 threads, kept under
/// artifacts/bench and rebuilt when the corpus changes.
/// </summary>
public static class SharedIndexes
{
    public static (string Tantivy, string Lucene, string LeanCorpus) Ensure()
    {
        var root = Path.Combine(Corpus.WorkDir, "shared");
        var tantivy = Path.Combine(root, "tantivy");
        var lucene = Path.Combine(root, "lucene");
        var lean = Path.Combine(root, "leancorpus");
        var stamp = Path.Combine(root, "corpus.stamp");
        var corpus = new FileInfo(Corpus.FilePath);
        // The LeanCorpus suffix rebuilds the indexes when its version or merge recipe changes.
        var expected = $"{corpus.FullName}|{corpus.Length}|{corpus.LastWriteTimeUtc:O}|+leancorpus-{LeanCorpusVersion}-merged{Engines.LeanCorpusMergedSegments}";
        if (File.Exists(stamp) && File.ReadAllText(stamp) == expected)
            return (tantivy, lucene, lean);

        Console.WriteLine("// Building the shared indexes...");
        Engines.DeleteDir(root);
        var articles = Corpus.Load();
        Engines.BuildTantivy(tantivy, articles, threads: 4);
        Engines.BuildLucene(lucene, articles, threads: 4);
        Engines.BuildLeanCorpus(lean, articles, threads: 4);
        File.WriteAllText(stamp, expected);
        return (tantivy, lucene, lean);
    }

    /// <summary>The LeanCorpus package version in use, e.g. "4.0.2".</summary>
    public static string LeanCorpusVersion { get; } =
        typeof(LeanIndexSearcher).Assembly.GetName().Version?.ToString(3) ?? "unknown";
}
