using System.Text;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Exporters.Json;
using BenchmarkDotNet.Running;
using TantivyDotNet.Benchmarks;

switch (args.FirstOrDefault())
{
    case "prepare":
        // prepare [count] [maxDownloadMB]: download the corpus (stops at whichever limit comes first).
        await Corpus.PrepareAsync(
            args.Length > 1 ? int.Parse(args[1]) : Corpus.DefaultCount,
            args.Length > 2 ? int.Parse(args[2]) : 4_000);
        return 0;

    case "size":
        // size: the on-disk size of the shared indexes the query benchmarks use.
        IndexSizes.Print(IndexSizes.Measure());
        return 0;

    case "export":
        // export: the latest BenchmarkDotNet results + index sizes -> benchmarks/results/results.json and summary.svg.
        var report = Report.Export();
        File.WriteAllText(Report.ChartSvg, Report.RenderSvg(report));
        Console.WriteLine($"Wrote {Report.ResultsJson}");
        Console.WriteLine($"Wrote {Report.ChartSvg}");
        return 0;

    case "chart":
        // chart [results.json] [summary.svg]: redraw the chart from the committed results.json (no
        // benchmark run needed), or from/to other files, e.g. to check the layout.
        var chartIn = args.Length > 1 ? args[1] : Report.ResultsJson;
        var chartOut = args.Length > 2 ? args[2] : Report.ChartSvg;
        File.WriteAllText(chartOut, Report.RenderSvg(Report.Load(chartIn)));
        Console.WriteLine($"Wrote {chartOut}");
        return 0;

    case "compare":
        // compare: for each benchmark query, the articles only one engine matches (analysis differences).
        foreach (var kind in Enum.GetValues<QueryKind>())
        {
            var bench = new QueryBenchmarks { Kind = kind };
            bench.Setup();
            var (onlyLucene, onlyTantivy, onlyLean, tantivyNotLean) = bench.DiffMatches();
            bench.Cleanup();
            static string Ids(List<string> ids) => $"{ids.Count} [{string.Join(", ", ids.Take(10))}]";
            Console.WriteLine($"{kind}: only Lucene {Ids(onlyLucene)}, only Tantivy {Ids(onlyTantivy)}");
            Console.WriteLine($"{kind}: only LeanCorpus {Ids(onlyLean)}, Tantivy but not LeanCorpus {Ids(tantivyNotLean)}");
        }
        return 0;

    default:
        // Anything else goes to BenchmarkDotNet, e.g. --filter '*Query*'. Results (including the JSON
        // that `export` reads) go to artifacts/BenchmarkDotNet/results.
        var config = DefaultConfig.Instance
            .WithArtifactsPath(Report.BdnArtifacts)
            .AddExporter(JsonExporter.Full);
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
        return 0;
}

namespace TantivyDotNet.Benchmarks
{
    public sealed record EngineSize(string Name, long Bytes, int Segments);

    public sealed record SizeReport(int Articles, long RawBytes, List<EngineSize> Engines);

    public static class IndexSizes
    {
        /// <summary>Sizes of the shared indexes (built if missing) and of the corpus text they hold.</summary>
        public static SizeReport Measure()
        {
            var (tantivy, lucene, lean) = SharedIndexes.Ensure();
            var articles = Corpus.Load();
            var rawBytes = articles.Sum(a => (long)Encoding.UTF8.GetByteCount(a.Id) + Encoding.UTF8.GetByteCount(a.Title) + Encoding.UTF8.GetByteCount(a.Body));

            // Tantivy writes one file per segment component, named <segment uuid>.<ext>; Lucene one .si per segment.
            var tantivySegments = Directory.EnumerateFiles(tantivy).Select(Path.GetFileName)
                .OfType<string>()
                .Where(f => f.Contains('.') && f.Length > 32 && !f.StartsWith('.')).Select(f => f[..f.IndexOf('.')]).Distinct().Count();
            var luceneSegments = Directory.EnumerateFiles(lucene, "*.si").Count();

            var (leanBytes, leanSegments) = LeanCorpusLiveFiles(lean);
            return new SizeReport(articles.Count, rawBytes,
            [
                new("Lucene.NET", Corpus.DirectorySize(lucene), luceneSegments),
                new("TantivyDotNet", Corpus.DirectorySize(tantivy), tantivySegments),
                new("LeanCorpus", leanBytes, leanSegments),
            ]);
        }

        /// <summary>
        /// The size and segment count of LeanCorpus's latest commit. It deletes the files of merged-away
        /// segments only when a writer is next opened, so the directory still holds them after a build;
        /// they aren't part of the index. Its commit file, segments_N, is JSON (plus a checksum line)
        /// listing the live segments, whose files are named &lt;segment&gt;.&lt;ext&gt;.
        /// </summary>
        private static (long Bytes, int Segments) LeanCorpusLiveFiles(string dir)
        {
            static long Generation(string path) => long.Parse(Path.GetFileName(path).Split('_')[1].Split('.')[0]);
            var commit = Directory.GetFiles(dir, "segments_*").MaxBy(Generation)
                ?? throw new InvalidDataException($"No LeanCorpus commit in {dir}.");
            var json = File.ReadAllText(commit).TrimStart('\uFEFF');
            var crc = json.IndexOf("\n#crc32", StringComparison.Ordinal);
            if (crc >= 0) json = json[..crc];
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var segments = doc.RootElement.GetProperty("Segments").EnumerateArray().Select(s => s.GetString()!).ToList();
            var generation = Generation(commit);
            var live = Directory.EnumerateFiles(dir).Where(f =>
            {
                var name = Path.GetFileName(f);
                return f == commit || name == $"stats_{generation}.json"
                    || segments.Any(s => name.StartsWith(s + ".", StringComparison.Ordinal) || name.StartsWith(s + "_", StringComparison.Ordinal));
            });
            return (live.Sum(f => new FileInfo(f).Length), segments.Count);
        }

        public static void Print(SizeReport sizes)
        {
            Console.WriteLine($"Corpus: {sizes.Articles:N0} articles, {sizes.RawBytes / 1048576.0:F1} MiB of text (id + title + body, UTF-8)");
            Console.WriteLine();
            Console.WriteLine("| Engine | Index size | vs. raw text | Segments |");
            Console.WriteLine("| --- | ---: | ---: | ---: |");
            foreach (var e in sizes.Engines)
                Console.WriteLine($"| {e.Name} | {e.Bytes / 1048576.0:F1} MiB | {100.0 * e.Bytes / sizes.RawBytes:F0}% | {e.Segments} |");
        }
    }
}
