namespace TantivyDotNet.Tests;

/// <summary>
/// Damages index files in every way (deleted, cut short, emptied, bytes flipped in the middle, a
/// garbled footer) and checks that each operation either works or throws
/// <see cref="TantivyErrorCode.Corrupted"/>: never another code, a panic, or a crash. The damaged
/// indexes are probed in a child process (tests/TantivyDotNet.CrashHelper), so a native crash
/// fails the test instead of the test host.
/// </summary>
public class CorruptionTests(CorruptionTests.Template template) : IClassFixture<CorruptionTests.Template>
{
    /// <summary>The index every test damages a copy of, built once.</summary>
    public sealed class Template : IDisposable
    {
        private readonly TempDirectory _dir = new("-corruption-template");

        public Template() => Build(_dir.Path);

        public string Path => _dir.Path;

        public void Dispose() => _dir.Dispose();
    }

    public enum Damage { Delete, Truncate, Empty, FlipMiddle, GarbleFooter }

    /// <summary>The files of a segment, by extension (the delete bitset is <c>uuid.opstamp.del</c>).</summary>
    private static readonly string[] SegmentFiles = ["idx", "pos", "term", "store", "fast", "fieldnorm", "del"];

    /// <summary>One segment with every kind of file: text with positions, stored, fast, and a delete.</summary>
    private static void Build(string path)
    {
        var schema = new SchemaBuilder()
            .AddStringField("id", stored: true)
            .AddStringField("tag")
            .AddTextField("body", stored: true)
            .AddU64Field("n", stored: true, fast: true)
            .Build();
        using var index = SearchIndex.Create(path, schema);
        using var writer = index.CreateWriter(new IndexWriterOptions { HeapBytes = 15_000_000, ThreadCount = 1, MergePolicy = MergePolicy.None });
        for (int i = 0; i < 3000; i++)
        {
            writer.AddDocument($$"""{"id": "d{{i}}", "tag": "{{(i % 2 == 0 ? "even" : "odd")}}", "body": "lorem ipsum dolor {{i % 97}} sit amet {{i}}", "n": {{i}}}""");
        }
        writer.Commit();
        writer.DeleteTerm("id", "d7");
        writer.Commit();
    }

    /// <summary>A copy of the template index; deleted with the returned directory.</summary>
    private TempDirectory CopyOfTemplate()
    {
        var dir = new TempDirectory();
        Directory.CreateDirectory(dir.Path);
        foreach (string file in Directory.EnumerateFiles(template.Path))
        {
            File.Copy(file, Path.Combine(dir.Path, Path.GetFileName(file)));
        }
        return dir;
    }

    private static string SegmentFile(string dir, string extension) =>
        Directory.EnumerateFiles(dir).Single(f => f.EndsWith("." + extension, StringComparison.Ordinal));

    private static void Apply(string file, Damage damage)
    {
        byte[] bytes = File.ReadAllBytes(file);
        switch (damage)
        {
            case Damage.Delete:
                File.Delete(file);
                return;
            case Damage.Truncate:
                bytes = bytes[..(bytes.Length / 2)];
                break;
            case Damage.Empty:
                bytes = [];
                break;
            case Damage.FlipMiddle:
                for (int i = bytes.Length / 2; i < Math.Min(bytes.Length, bytes.Length / 2 + 64); i++) bytes[i] ^= 0x5a;
                break;
            case Damage.GarbleFooter:
                for (int i = Math.Max(0, bytes.Length - 8); i < bytes.Length; i++) bytes[i] ^= 0x5a;
                break;
        }
        File.WriteAllBytes(file, bytes);
    }

    /// <summary>The probe's output, one block of lines per directory.</summary>
    private static Dictionary<string, string[]> Probe(IReadOnlyCollection<string> dirs)
    {
        var blocks = new Dictionary<string, string[]>();
        string? current = null;
        var lines = new List<string>();
        foreach (string line in ChildProcess.Run("probe", dirs, TimeSpan.FromMinutes(5)))
        {
            if (line.StartsWith("== ", StringComparison.Ordinal))
            {
                if (current is not null) blocks[current] = [.. lines];
                current = line[3..];
                lines.Clear();
            }
            else
            {
                lines.Add(line);
            }
        }
        if (current is not null) blocks[current] = [.. lines];
        Assert.Equal(dirs.Count, blocks.Count);
        return blocks;
    }

    [Fact]
    public void Damaged_segment_files_report_Corrupted_and_VerifyIntegrity_finds_them()
    {
        var cases = new List<(string Extension, Damage Damage, TempDirectory Dir)>();
        try
        {
            foreach (string extension in SegmentFiles)
            {
                foreach (Damage damage in Enum.GetValues<Damage>())
                {
                    var dir = CopyOfTemplate();
                    cases.Add((extension, damage, dir));
                    Apply(SegmentFile(dir.Path, extension), damage);
                }
            }

            var output = Probe([.. cases.Select(c => c.Dir.Path)]);
            var failures = new List<string>();
            foreach (var (extension, damage, dir) in cases)
            {
                string[] lines = output[dir.Path];
                string name = $"{extension} {damage}";
                // Every step either works or reports the damage.
                foreach (string line in lines.Where(l => !l.StartsWith("integrity ", StringComparison.Ordinal)))
                {
                    if (!line.EndsWith(" ok", StringComparison.Ordinal) && !line.Contains(" IndexCorruptedException Corrupted: the index is damaged", StringComparison.Ordinal))
                        failures.Add($"{name}: {line}");
                }
                // Damage Tantivy doesn't notice when opening (bytes flipped in the middle, a
                // deleted positions file) is found by VerifyIntegrity.
                if (lines[0] == "open ok")
                {
                    string expected = $".{extension} ({(damage == Damage.Delete ? "Missing" : "Damaged")})";
                    string? report = lines.SingleOrDefault(l => l.StartsWith("integrity ", StringComparison.Ordinal));
                    if (report is null || !report.Contains("1 problem(s)") || !report.Contains(expected, StringComparison.Ordinal))
                        failures.Add($"{name}: expected VerifyIntegrity to report {expected}, got: {report ?? "nothing"}");
                }
                // A deleted file the commit lists is damage, not a plain IO error.
                if (damage == Damage.Delete && lines[0] != "open ok" && !lines[0].Contains($".{extension} (Missing)", StringComparison.Ordinal))
                    failures.Add($"{name}: expected the missing file to be named: {lines[0]}");
            }
            Assert.True(failures.Count == 0, string.Join("\n", failures));
        }
        finally
        {
            foreach (var c in cases) c.Dir.Dispose();
        }
    }

    [Theory]
    [InlineData(Damage.Truncate)]
    [InlineData(Damage.Empty)]
    [InlineData(Damage.FlipMiddle)]
    [InlineData(Damage.GarbleFooter)]
    public void A_damaged_meta_json_reports_Corrupted(Damage damage)
    {
        using var dir = CopyOfTemplate();
        Apply(Path.Combine(dir.Path, "meta.json"), damage);
        var e = Assert.Throws<IndexCorruptedException>(() => SearchIndex.Open(dir.Path));
        Assert.Equal(TantivyErrorCode.Corrupted, e.Code);
        Assert.Contains("meta.json", e.Message);
    }

    [Fact]
    public void A_missing_meta_json_means_there_is_no_index()
    {
        using var dir = CopyOfTemplate();
        File.Delete(Path.Combine(dir.Path, "meta.json"));
        var e = Assert.Throws<TantivyException>(() => SearchIndex.Open(dir.Path));
        Assert.Equal(TantivyErrorCode.Io, e.Code);
    }

    [Fact]
    public void Deleting_a_damaged_managed_json_recovers_the_index()
    {
        using var dir = CopyOfTemplate();
        string managed = Path.Combine(dir.Path, ".managed.json");
        Apply(managed, Damage.Truncate);
        var e = Assert.Throws<IndexCorruptedException>(() => SearchIndex.Open(dir.Path));
        Assert.Equal(TantivyErrorCode.Corrupted, e.Code);
        Assert.Contains("delete .managed.json", e.Message);

        // The recovery the message describes.
        File.Delete(managed);
        string[] before = [.. Directory.EnumerateFiles(dir.Path).Select(Path.GetFileName).Where(f => !f!.StartsWith('.') && f != "meta.json")!];
        using var index = SearchIndex.Open(dir.Path);
        Assert.True(index.VerifyIntegrity().IsIntact);
        using (var searcher = index.CreateSearcher()) Assert.Equal(2999, searcher.DocumentCount);
        using (var writer = index.CreateWriter())
        {
            writer.AddDocument("""{"id": "new", "tag": "even", "body": "after recovery", "n": 5000}""");
            writer.Commit();
            writer.ForceMerge(1);
            writer.GarbageCollectFiles();
        }
        using (var searcher = index.CreateSearcher()) Assert.Equal(3000, searcher.DocumentCount);
        // As the message says: the files from before aren't cleaned up, even though the merge replaced them.
        Assert.All(before, f => Assert.True(File.Exists(Path.Combine(dir.Path, f)), $"{f} was deleted"));
    }

    [Fact]
    public void An_intact_index_passes_VerifyIntegrity()
    {
        using var dir = CopyOfTemplate();
        using var index = SearchIndex.Open(dir.Path);
        var report = index.VerifyIntegrity();
        Assert.True(report.IsIntact, report.ToString());
        Assert.Empty(report.Problems);
        Assert.Equal("intact", report.ToString());

        using var inRam = Books.InRam();
        Assert.True(inRam.VerifyIntegrity().IsIntact);
        using var empty = SearchIndex.CreateInRam(Books.Schema());
        Assert.True(empty.VerifyIntegrity().IsIntact);
    }

    [Fact]
    public void VerifyIntegrity_reports_each_damaged_file()
    {
        using var dir = CopyOfTemplate();
        Apply(SegmentFile(dir.Path, "store"), Damage.FlipMiddle);
        Apply(SegmentFile(dir.Path, "pos"), Damage.Delete);
        using var index = SearchIndex.Open(dir.Path);
        var report = index.VerifyIntegrity();
        Assert.False(report.IsIntact);
        var problems = report.Problems.OrderBy(p => p.Kind).ToList();
        Assert.Equal(2, problems.Count);
        Assert.Equal(IndexFileProblemKind.Missing, problems[0].Kind);
        Assert.EndsWith(".pos", problems[0].FileName);
        Assert.Equal(IndexFileProblemKind.Damaged, problems[1].Kind);
        Assert.EndsWith(".store", problems[1].FileName);
        Assert.Contains("checksum", problems[1].Message);
        Assert.False(Path.IsPathRooted(problems[1].FileName));
        Assert.StartsWith("2 problem(s): ", report.ToString());
    }

    /// <summary>
    /// A merge replaces the commit being verified: its files may be reported missing, but never
    /// damaged, and VerifyIntegrity doesn't throw.
    /// </summary>
    [Fact]
    public async Task VerifyIntegrity_runs_while_commits_and_merges_replace_files()
    {
        using var dir = new TempDirectory();
        using var index = SearchIndex.Create(dir.Path, Books.Schema());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var writing = Task.Run(() =>
        {
            using var writer = index.CreateWriter(new IndexWriterOptions { HeapBytes = 15_000_000, ThreadCount = 1 });
            for (int round = 0; !stop.IsCancellationRequested; round++)
            {
                for (int i = 0; i < 50; i++) writer.AddDocument($$"""{"id": "r{{round}}-{{i}}", "title": "round {{round}}", "body": "text {{i}}", "year": {{i}}}""");
                writer.Commit();
                if (round % 5 == 4) writer.ForceMerge(1);
            }
        });
        int reports = 0;
        while (!writing.IsCompleted)
        {
            var report = index.VerifyIntegrity();
            Assert.All(report.Problems, p => Assert.Equal(IndexFileProblemKind.Missing, p.Kind));
            reports++;
        }
        await writing;
        Assert.True(reports > 10, $"only {reports} checks ran");
        Assert.True(index.VerifyIntegrity().IsIntact);
    }
}
