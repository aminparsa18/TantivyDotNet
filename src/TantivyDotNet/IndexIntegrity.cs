using System.Text.Json;

namespace TantivyDotNet;

/// <summary>The result of <see cref="SearchIndex.VerifyIntegrity"/>.</summary>
public sealed class IntegrityReport
{
    internal IntegrityReport(IReadOnlyList<IndexFileProblem> problems) => Problems = problems;

    /// <summary>True if every file of the last commit exists and matches its checksum.</summary>
    public bool IsIntact => Problems.Count == 0;

    /// <summary>The missing and damaged files, in no particular order. Empty if the index is intact.</summary>
    public IReadOnlyList<IndexFileProblem> Problems { get; }

    internal static IntegrityReport Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        IndexFileProblem[] problems =
        [
            .. doc.RootElement.EnumerateArray().Select(p => new IndexFileProblem(
                p.GetProperty("file").GetString()!,
                p.GetProperty("kind").GetString() == "missing" ? IndexFileProblemKind.Missing : IndexFileProblemKind.Damaged,
                p.GetProperty("message").GetString()!)),
        ];
        return new IntegrityReport(problems);
    }

    /// <summary>"intact", or the number of problems and the first few files.</summary>
    public override string ToString() => IsIntact
        ? "intact"
        : $"{Problems.Count} problem(s): {string.Join(", ", Problems.Take(5).Select(p => $"{p.FileName} ({p.Kind})"))}";
}

/// <summary>A file of the index that is missing or damaged.</summary>
public sealed record IndexFileProblem
{
    internal IndexFileProblem(string fileName, IndexFileProblemKind kind, string message)
    {
        FileName = fileName;
        Kind = kind;
        Message = message;
    }

    /// <summary>The file's name, relative to the index directory.</summary>
    public string FileName { get; }

    /// <summary>What is wrong with the file.</summary>
    public IndexFileProblemKind Kind { get; }

    /// <summary>Details, such as why the file couldn't be read.</summary>
    public string Message { get; }
}

/// <summary>What is wrong with an <see cref="IndexFileProblem"/>'s file.</summary>
public enum IndexFileProblemKind
{
    /// <summary>The last commit refers to the file, but it doesn't exist.</summary>
    Missing = 1,
    /// <summary>The file is cut short, or its content doesn't match the checksum written with it.</summary>
    Damaged = 2,
}
