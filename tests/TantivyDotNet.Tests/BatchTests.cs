using System.Runtime.CompilerServices;
using System.Text;

namespace TantivyDotNet.Tests;

/// <summary>AddDocuments, AddDocumentsAsync and AddDocumentsFromNdjson.</summary>
public class BatchTests
{
    private static string Book(int n) => $$"""{"id": "b{{n}}", "title": "Book {{n}}", "body": "text of book {{n}}", "year": {{1900 + n}}}""";

    private static long Committed(SearchIndex index)
    {
        using var searcher = index.CreateSearcher();
        return searcher.DocumentCount;
    }

    [Fact]
    public void AddDocuments_AddsJsonStrings_InOrder()
    {
        using var index = SearchIndex.CreateInRam(Books.Schema());
        using (var writer = index.CreateWriter())
        {
            Assert.Equal(4, writer.AddDocuments(Books.Json));
            Assert.Equal(0, writer.AddDocuments(Array.Empty<string>()));
            writer.Commit();
        }
        using var searcher = index.CreateSearcher();
        Assert.Equal(["b1", "b2", "b3", "b4"], Books.Ids(searcher.Search(Query.All)));
        Assert.Single(searcher.Search("rabbits"));
    }

    [Fact]
    public void AddDocuments_SerializesTypedAndReflectedDocuments()
    {
        using var index = SearchIndex.CreateInRam(Books.Schema());
        using (var writer = index.CreateWriter())
        {
            // A lazily produced sequence: one buffer is reused for every document.
            var typed = Enumerable.Range(0, 100).Select(i => new BookDto($"t{i}", $"Typed {i} " + new string('x', i * 50), 2000 + i));
            Assert.Equal(100, writer.AddDocuments(typed, TestJsonContext.Default.BookDto));
            // Anonymous objects, and a string taken as JSON.
            Assert.Equal(2, writer.AddDocuments(new object[] { new { id = "r1", title = "Reflected", year = 1 }, Book(9) }));
            writer.Commit();
        }
        using var searcher = index.CreateSearcher();
        Assert.Equal(102, searcher.DocumentCount);
        var hit = Assert.Single(searcher.Search(Query.Term("id", "t42")));
        Assert.Equal(2042UL, hit.Document.GetU64("year"));
        Assert.StartsWith("Typed 42 xxx", hit.Document.GetString("title"));
        Assert.Single(searcher.Search(Query.Term("id", "r1")));
        Assert.Single(searcher.Search(Query.Term("id", "b9")));
    }

    [Fact]
    public void AnInvalidDocument_StopsTheBatch_AndKeepsTheDocumentsBeforeIt()
    {
        using var index = SearchIndex.CreateInRam(Books.Schema());
        using var writer = index.CreateWriter();
        string[] docs = [Book(0), Book(1), """{"id": "b2", "author": "unknown field"}""", Book(3)];

        var e = Assert.Throws<TantivyException>(() => writer.AddDocuments(docs));
        Assert.Equal(TantivyErrorCode.InvalidArgument, e.Code);
        Assert.Contains("position 2", e.Message);
        Assert.Contains("'author'", e.Message);

        writer.Commit();
        Assert.Equal(2, Committed(index));
    }

    [Fact]
    public void ANullDocument_StopsTheBatch()
    {
        using var index = SearchIndex.CreateInRam(Books.Schema());
        using var writer = index.CreateWriter();
        var e = Assert.Throws<ArgumentException>(() => writer.AddDocuments([Book(0), null!, Book(2)]));
        Assert.Contains("position 1", e.Message);
        Assert.Throws<ArgumentException>(() => writer.AddDocuments(new BookDto?[] { null }!, TestJsonContext.Default.BookDto!));
        Assert.Throws<ArgumentNullException>(() => writer.AddDocuments((IEnumerable<string>)null!));
        Assert.Throws<ArgumentNullException>(() => writer.AddDocumentsFromNdjson(null!));
        writer.Commit();
        Assert.Equal(1, Committed(index));
    }

    private static async IAsyncEnumerable<T> Slowly<T>(IEnumerable<T> items, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var item in items)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return item;
        }
    }

    [Fact]
    public async Task AddDocumentsAsync_AddsEveryKindOfDocument()
    {
        using var index = SearchIndex.CreateInRam(Books.Schema());
        using (var writer = index.CreateWriter())
        {
            var ct = TestContext.Current.CancellationToken;
            Assert.Equal(10, await writer.AddDocumentsAsync(Slowly(Enumerable.Range(0, 10).Select(Book)), ct));
            Assert.Equal(5, await writer.AddDocumentsAsync(
                Slowly(Enumerable.Range(0, 5).Select(i => new BookDto($"t{i}", "Typed", i))), TestJsonContext.Default.BookDto, ct));
            Assert.Equal(1, await writer.AddDocumentsAsync(Slowly<object>([new { id = "r1", title = "Reflected" }]), ct));
            writer.Commit();
        }
        Assert.Equal(16, Committed(index));
    }

    [Fact]
    public async Task AddDocumentsAsync_StopsWhenCanceled_AndKeepsWhatWasAdded()
    {
        using var index = SearchIndex.CreateInRam(Books.Schema());
        using var writer = index.CreateWriter();
        using var cts = new CancellationTokenSource();
        int produced = 0;
        IEnumerable<string> Docs()
        {
            for (int i = 0; ; i++)
            {
                if (++produced == 5) cts.Cancel();
                yield return Book(i);
            }
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.AddDocumentsAsync(Slowly(Docs()), cts.Token));
        writer.Commit();
        Assert.Equal(4, Committed(index));

        // An already canceled token adds nothing.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writer.AddDocumentsAsync(Slowly(new[] { Book(99) }), cts.Token));
        writer.Commit();
        Assert.Equal(4, Committed(index));
    }

    [Fact]
    public async Task AddDocumentsAsync_ReportsAnInvalidDocument()
    {
        using var index = SearchIndex.CreateInRam(Books.Schema());
        using var writer = index.CreateWriter();
        var e = await Assert.ThrowsAsync<TantivyException>(() =>
            writer.AddDocumentsAsync(Slowly([Book(0), "not json"]), TestContext.Current.CancellationToken));
        Assert.Equal(TantivyErrorCode.InvalidArgument, e.Code);
        Assert.Contains("position 1", e.Message);
        // Argument checks happen before the task starts.
        Assert.Throws<ArgumentNullException>(() => { _ = writer.AddDocumentsAsync((IAsyncEnumerable<string>)null!); });
    }

    /// <summary>A stream that returns at most <c>chunk</c> bytes per read, to split lines across reads.</summary>
    private sealed class TrickleStream(byte[] data, int chunk) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, chunk));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, chunk)]);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunk)], cancellationToken);
    }

    private static byte[] Ndjson(string text) => Encoding.UTF8.GetBytes(text);

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(1 << 20)]
    public async Task Ndjson_HandlesLineEndings_BlankLines_ABom_AndLongLines(int chunk)
    {
        string longBody = string.Concat(Enumerable.Repeat("lorem ipsum ", 30_000)); // 360 KB: longer than the buffer
        string text = "﻿" + Book(0) + "\r\n"
            + "\n"
            + "   \t \r\n"
            + Book(1) + "\n"
            + $$"""{"id": "long", "title": "Long", "body": "{{longBody}} needle"}""" + "\n"
            + """{"id": "ü", "title": "Grüße aus Köln"}""" + "\r\n"
            + Book(2); // no final newline
        byte[] bytes = Ndjson(text);

        using var index = SearchIndex.CreateInRam(Books.Schema());
        using (var writer = index.CreateWriter())
        {
            Assert.Equal(5, writer.AddDocumentsFromNdjson(new TrickleStream(bytes, chunk)));
            writer.Commit();
        }
        Assert.Equal(5, Committed(index));
        using (var searcher = index.CreateSearcher())
        {
            Assert.Single(searcher.Search("needle"));
            Assert.Equal("Grüße aus Köln", Assert.Single(searcher.Search(Query.Term("id", "ü"))).Document.GetString("title"));
        }

        using var async = SearchIndex.CreateInRam(Books.Schema());
        using (var writer = async.CreateWriter())
        {
            Assert.Equal(5, await writer.AddDocumentsFromNdjsonAsync(new TrickleStream(bytes, chunk), TestContext.Current.CancellationToken));
            writer.Commit();
        }
        Assert.Equal(5, Committed(async));
    }

    [Fact]
    public void Ndjson_EmptyStreams_AddNothing()
    {
        using var index = SearchIndex.CreateInRam(Books.Schema());
        using var writer = index.CreateWriter();
        Assert.Equal(0, writer.AddDocumentsFromNdjson(new MemoryStream()));
        Assert.Equal(0, writer.AddDocumentsFromNdjson(new MemoryStream(Ndjson("﻿"))));
        Assert.Equal(0, writer.AddDocumentsFromNdjson(new MemoryStream(Ndjson("\n\r\n  \n"))));
        // A stream shorter than a byte order mark.
        Assert.Equal(1, writer.AddDocumentsFromNdjson(new TrickleStream(Ndjson("{}"), 1)));
    }

    [Fact]
    public async Task Ndjson_AnInvalidLine_IsReportedByLineNumber()
    {
        string text = Book(0) + "\n\n" + Book(1) + "\n" + """{"id": "b2", "year": "not a number"}""" + "\n" + Book(3) + "\n";
        using var index = SearchIndex.CreateInRam(Books.Schema());
        using var writer = index.CreateWriter();

        var e = Assert.Throws<TantivyException>(() => writer.AddDocumentsFromNdjson(new MemoryStream(Ndjson(text))));
        Assert.Equal(TantivyErrorCode.InvalidArgument, e.Code);
        Assert.Contains("line 4", e.Message);
        writer.Commit();
        Assert.Equal(2, Committed(index));

        var asyncError = await Assert.ThrowsAsync<TantivyException>(() =>
            writer.AddDocumentsFromNdjsonAsync(new TrickleStream(Ndjson(text), 3), TestContext.Current.CancellationToken));
        Assert.Contains("line 4", asyncError.Message);
    }

    [Fact]
    public async Task Ndjson_Async_StopsWhenCanceled()
    {
        var text = new StringBuilder();
        for (int i = 0; i < 1000; i++) text.Append(Book(i)).Append('\n');
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        using var index = SearchIndex.CreateInRam(Books.Schema());
        using var writer = index.CreateWriter();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            writer.AddDocumentsFromNdjsonAsync(new MemoryStream(Ndjson(text.ToString())), cts.Token));
        writer.Commit();
        Assert.Equal(0, Committed(index));
    }

    [Fact]
    public void Ndjson_StreamIsNotDisposed_AndIsReadFromItsPosition()
    {
        byte[] bytes = Ndjson("garbage that is skipped\n" + Book(0) + "\n");
        using var stream = new MemoryStream(bytes);
        stream.Position = "garbage that is skipped\n".Length;
        using var index = SearchIndex.CreateInRam(Books.Schema());
        using var writer = index.CreateWriter();
        Assert.Equal(1, writer.AddDocumentsFromNdjson(stream));
        Assert.True(stream.CanRead);
        Assert.Equal(bytes.Length, stream.Position);
    }

    [Fact]
    public void ADisposedWriter_Throws()
    {
        using var index = SearchIndex.CreateInRam(Books.Schema());
        var writer = index.CreateWriter();
        writer.Dispose();
        Assert.Throws<ObjectDisposedException>(() => writer.AddDocuments([Book(0)]));
        Assert.Throws<ObjectDisposedException>(() => writer.AddDocumentsFromNdjson(new MemoryStream(Ndjson(Book(0)))));
    }
}
