using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TantivyDotNet.Interop;

namespace TantivyDotNet;

// Adding many documents: sequences, async sequences and NDJSON streams. Each document is added as
// AddDocument adds it, so the failure semantics are the same (see the IndexWriter remarks).
public sealed partial class IndexWriter
{
    /// <summary>
    /// Adds each document of <paramref name="documents"/>, given as JSON as in
    /// <see cref="AddDocument(string)"/>, in order.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the same as calling <see cref="AddDocument(string)"/> for each document, with less
    /// copying. The documents become visible on <see cref="Commit"/>, as usual; nothing here commits.
    /// </para>
    /// <para>
    /// <b>Failures.</b> An invalid document stops the batch: it throws, and the documents before it
    /// stay added (uncommitted), so the index is as if the batch had been cut short there. Call
    /// <see cref="Rollback"/> to discard them too. A full disk or other IO error rolls the writer
    /// back to the last commit, as for <see cref="AddDocument(string)"/>, which discards the documents
    /// of this batch along with everything else since that commit.
    /// </para>
    /// </remarks>
    /// <returns>The number of documents added.</returns>
    /// <exception cref="ArgumentException">A document is null. The documents before it were added.</exception>
    /// <exception cref="TantivyException">
    /// With <see cref="TantivyErrorCode.InvalidArgument"/> if a document is invalid (see
    /// <see cref="AddDocument(string)"/>); the message gives its 0-based position in the sequence. With
    /// <see cref="TantivyErrorCode.DiskFull"/> or <see cref="TantivyErrorCode.Io"/> if the documents
    /// couldn't be written; the writer was then rolled back to the last commit.
    /// </exception>
    public long AddDocuments(IEnumerable<string> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        using var buffer = new DocumentBuffer();
        long count = 0;
        foreach (string json in documents)
        {
            AddAt(buffer.Encode(json ?? throw NullDocument(count, nameof(documents))), count, 0);
            count++;
        }
        return count;
    }

    /// <summary>
    /// Serializes each document of <paramref name="documents"/> with System.Text.Json source-generated
    /// metadata, as <see cref="AddDocument{T}(T, JsonTypeInfo{T})"/> does, and adds it. Trimming- and
    /// NativeAOT-safe.
    /// </summary>
    /// <remarks><inheritdoc cref="AddDocuments(IEnumerable{string})" path="/remarks"/></remarks>
    /// <param name="documents">The documents, added in order.</param>
    /// <param name="typeInfo">Source-generated metadata for <typeparamref name="T"/>.</param>
    /// <returns>The number of documents added.</returns>
    /// <exception cref="ArgumentException">A document is null. The documents before it were added.</exception>
    /// <exception cref="TantivyException">As for <see cref="AddDocuments(IEnumerable{string})"/>.</exception>
    public long AddDocuments<T>(IEnumerable<T> documents, JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(typeInfo);
        using var buffer = new DocumentBuffer();
        long count = 0;
        foreach (T document in documents)
        {
            if (document is null) throw NullDocument(count, nameof(documents));
            AddAt(buffer.Serialize(document, typeInfo), count, 0);
            count++;
        }
        return count;
    }

    /// <summary>
    /// Serializes each document of <paramref name="documents"/> with reflection-based System.Text.Json,
    /// as <see cref="AddDocument(object)"/> does, and adds it. A string is taken as JSON. For trimmed or
    /// NativeAOT apps, use <see cref="AddDocuments{T}(IEnumerable{T}, JsonTypeInfo{T})"/> instead.
    /// </summary>
    /// <remarks><inheritdoc cref="AddDocuments(IEnumerable{string})" path="/remarks"/></remarks>
    /// <param name="documents">The documents, added in order.</param>
    /// <returns>The number of documents added.</returns>
    /// <exception cref="ArgumentException">A document is null. The documents before it were added.</exception>
    /// <exception cref="TantivyException">As for <see cref="AddDocuments(IEnumerable{string})"/>.</exception>
    [RequiresUnreferencedCode("Reflection-based JSON serialization. Use AddDocuments<T>(IEnumerable<T>, JsonTypeInfo<T>) for trimmed apps.")]
    [RequiresDynamicCode("Reflection-based JSON serialization. Use AddDocuments<T>(IEnumerable<T>, JsonTypeInfo<T>) for NativeAOT apps.")]
    public long AddDocuments(IEnumerable<object> documents)
    {
        ArgumentNullException.ThrowIfNull(documents);
        using var buffer = new DocumentBuffer();
        long count = 0;
        foreach (object document in documents)
        {
            AddAt(buffer.Serialize(document ?? throw NullDocument(count, nameof(documents))), count, 0);
            count++;
        }
        return count;
    }

    /// <summary>
    /// Adds each document of <paramref name="documents"/>, given as JSON as in
    /// <see cref="AddDocument(string)"/>, as it arrives.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only waiting for the next document is asynchronous. Adding one runs on the calling thread,
    /// and can block briefly while Tantivy's indexing threads catch up. Don't use the writer for
    /// anything else until the task completes (the writer isn't thread-safe).
    /// </para>
    /// <para>
    /// <b>Failures</b> are as for <see cref="AddDocuments(IEnumerable{string})"/>. Canceling
    /// <paramref name="cancellationToken"/> stops the batch before its next document, and the documents
    /// before it stay added (uncommitted), as when a document is invalid.
    /// </para>
    /// </remarks>
    /// <param name="documents">The documents, added in order.</param>
    /// <param name="cancellationToken">Stops the batch before its next document. It's also passed to the sequence.</param>
    /// <returns>The number of documents added.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="ArgumentException">A document is null. The documents before it were added.</exception>
    /// <exception cref="TantivyException">As for <see cref="AddDocuments(IEnumerable{string})"/>.</exception>
    public Task<long> AddDocumentsAsync(IAsyncEnumerable<string> documents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        return Core();

        async Task<long> Core()
        {
            using var buffer = new DocumentBuffer();
            long count = 0;
            await foreach (string json in documents.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddAt(buffer.Encode(json ?? throw NullDocument(count, nameof(documents))), count, 0);
                count++;
            }
            return count;
        }
    }

    /// <summary>
    /// Serializes each document of <paramref name="documents"/> with System.Text.Json source-generated
    /// metadata, as <see cref="AddDocument{T}(T, JsonTypeInfo{T})"/> does, and adds it as it arrives.
    /// Trimming- and NativeAOT-safe.
    /// </summary>
    /// <remarks><inheritdoc cref="AddDocumentsAsync(IAsyncEnumerable{string}, CancellationToken)" path="/remarks"/></remarks>
    /// <param name="documents">The documents, added in order.</param>
    /// <param name="typeInfo">Source-generated metadata for <typeparamref name="T"/>.</param>
    /// <param name="cancellationToken">Stops the batch before its next document. It's also passed to the sequence.</param>
    /// <returns>The number of documents added.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="ArgumentException">A document is null. The documents before it were added.</exception>
    /// <exception cref="TantivyException">As for <see cref="AddDocuments(IEnumerable{string})"/>.</exception>
    public Task<long> AddDocumentsAsync<T>(IAsyncEnumerable<T> documents, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(typeInfo);
        return Core();

        async Task<long> Core()
        {
            using var buffer = new DocumentBuffer();
            long count = 0;
            await foreach (T document in documents.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (document is null) throw NullDocument(count, nameof(documents));
                AddAt(buffer.Serialize(document, typeInfo), count, 0);
                count++;
            }
            return count;
        }
    }

    /// <summary>
    /// Serializes each document of <paramref name="documents"/> with reflection-based System.Text.Json,
    /// as <see cref="AddDocument(object)"/> does, and adds it as it arrives. A string is taken as JSON.
    /// For trimmed or NativeAOT apps, use
    /// <see cref="AddDocumentsAsync{T}(IAsyncEnumerable{T}, JsonTypeInfo{T}, CancellationToken)"/> instead.
    /// </summary>
    /// <remarks><inheritdoc cref="AddDocumentsAsync(IAsyncEnumerable{string}, CancellationToken)" path="/remarks"/></remarks>
    /// <param name="documents">The documents, added in order.</param>
    /// <param name="cancellationToken">Stops the batch before its next document. It's also passed to the sequence.</param>
    /// <returns>The number of documents added.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="ArgumentException">A document is null. The documents before it were added.</exception>
    /// <exception cref="TantivyException">As for <see cref="AddDocuments(IEnumerable{string})"/>.</exception>
    [RequiresUnreferencedCode("Reflection-based JSON serialization. Use AddDocumentsAsync<T>(IAsyncEnumerable<T>, JsonTypeInfo<T>, CancellationToken) for trimmed apps.")]
    [RequiresDynamicCode("Reflection-based JSON serialization. Use AddDocumentsAsync<T>(IAsyncEnumerable<T>, JsonTypeInfo<T>, CancellationToken) for NativeAOT apps.")]
    public Task<long> AddDocumentsAsync(IAsyncEnumerable<object> documents, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        return Core();

        async Task<long> Core()
        {
            using var buffer = new DocumentBuffer();
            long count = 0;
            await foreach (object document in documents.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddAt(buffer.Serialize(document ?? throw NullDocument(count, nameof(documents))), count, 0);
                count++;
            }
            return count;
        }
    }

    /// <summary>
    /// Adds the documents of a UTF-8 NDJSON (JSON Lines) stream: one JSON object per line, as in
    /// <see cref="AddDocument(string)"/>, for example an export from another search engine or a
    /// database. Reads to the end of the stream and doesn't dispose it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Lines end with <c>\n</c> or <c>\r\n</c>; the last one doesn't need either. Blank lines are
    /// skipped, as is a UTF-8 byte order mark at the start. Each line is buffered whole and passed to
    /// the native parser as is, without decoding it to a .NET string, so a stream in another encoding
    /// must be converted first.
    /// </para>
    /// <para>
    /// <b>Failures</b> are as for <see cref="AddDocuments(IEnumerable{string})"/>: an invalid line stops
    /// the stream, and the documents of the lines before it stay added (uncommitted). The exception
    /// message gives the line number, so the stream can be fixed or resumed after that line.
    /// </para>
    /// </remarks>
    /// <param name="utf8Ndjson">The stream, read from its current position.</param>
    /// <returns>The number of documents added (blank lines aren't counted).</returns>
    /// <exception cref="TantivyException">
    /// With <see cref="TantivyErrorCode.InvalidArgument"/> if a line isn't a valid document (see
    /// <see cref="AddDocument(string)"/>); the message gives its 1-based line number. With
    /// <see cref="TantivyErrorCode.DiskFull"/> or <see cref="TantivyErrorCode.Io"/> if the documents
    /// couldn't be written; the writer was then rolled back to the last commit.
    /// </exception>
    /// <exception cref="IOException">Reading the stream failed. The documents before it were added.</exception>
    public long AddDocumentsFromNdjson(Stream utf8Ndjson)
    {
        ArgumentNullException.ThrowIfNull(utf8Ndjson);
        using var reader = new NdjsonReader(utf8Ndjson);
        long count = 0;
        while (true)
        {
            while (reader.TryReadLine(out var line))
            {
                AddAt(reader.Span(line), count, reader.LineNumber);
                count++;
            }
            if (!reader.Fill()) return count;
        }
    }

    /// <summary>
    /// Adds the documents of a UTF-8 NDJSON (JSON Lines) stream as
    /// <see cref="AddDocumentsFromNdjson(Stream)"/> does, reading the stream asynchronously.
    /// </summary>
    /// <remarks>
    /// <para><inheritdoc cref="AddDocumentsFromNdjson(Stream)" path="/remarks/para[1]"/></para>
    /// <para>
    /// Only reading is asynchronous. Adding a document runs on the calling thread, and can block
    /// briefly while Tantivy's indexing threads catch up. Don't use the writer for anything else until
    /// the task completes (the writer isn't thread-safe).
    /// </para>
    /// <para>
    /// <b>Failures</b> are as for <see cref="AddDocumentsFromNdjson(Stream)"/>. Canceling
    /// <paramref name="cancellationToken"/> stops reading, and the documents of the lines read before
    /// stay added (uncommitted), as when a line is invalid.
    /// </para>
    /// </remarks>
    /// <param name="utf8Ndjson">The stream, read from its current position.</param>
    /// <param name="cancellationToken">Stops reading, before the next line or during a read.</param>
    /// <returns>The number of documents added (blank lines aren't counted).</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    /// <exception cref="TantivyException">As for <see cref="AddDocumentsFromNdjson(Stream)"/>.</exception>
    /// <exception cref="IOException">Reading the stream failed. The documents before it were added.</exception>
    public Task<long> AddDocumentsFromNdjsonAsync(Stream utf8Ndjson, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(utf8Ndjson);
        return Core();

        async Task<long> Core()
        {
            using var reader = new NdjsonReader(utf8Ndjson);
            long count = 0;
            while (true)
            {
                count += AddBufferedLines(reader, count, cancellationToken);
                if (!await reader.FillAsync(cancellationToken).ConfigureAwait(false)) return count;
            }
        }
    }

    /// <summary>Adds the lines <paramref name="reader"/> has buffered (a span can't live across an await).</summary>
    private long AddBufferedLines(NdjsonReader reader, long count, CancellationToken cancellationToken)
    {
        long added = 0;
        while (reader.TryReadLine(out var line))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddAt(reader.Span(line), count + added, reader.LineNumber);
            added++;
        }
        return added;
    }

    /// <summary>
    /// Adds the document at <paramref name="position"/> of a batch (or on line <paramref name="line"/>
    /// of a stream, if not 0), naming it in the message of an invalid-document error.
    /// </summary>
    private void AddAt(ReadOnlySpan<byte> json, long position, long line)
    {
        try
        {
            AddDocumentUtf8(json);
        }
        catch (TantivyException e) when (e.Code == TantivyErrorCode.InvalidArgument)
        {
            string which = line > 0 ? $"The document on line {line}" : $"The document at position {position}";
            throw new TantivyException(e.Code, $"{which} wasn't added, and the batch stopped there: {e.Message}");
        }
    }

    private static ArgumentException NullDocument(long position, string paramName) =>
        new($"The document at position {position} is null. The documents before it were added.", paramName);

    /// <summary>
    /// Reused UTF-8 output for the documents of one batch, so that adding many documents doesn't
    /// allocate an array per document.
    /// </summary>
    private sealed class DocumentBuffer : IDisposable
    {
        private readonly ArrayBufferWriter<byte> _output = new(16 * 1024);
        private Utf8JsonWriter? _json;

        public ReadOnlySpan<byte> Encode(string json)
        {
            _output.ResetWrittenCount();
            int written = Encoding.UTF8.GetBytes(json, _output.GetSpan(Encoding.UTF8.GetMaxByteCount(json.Length)));
            _output.Advance(written);
            return _output.WrittenSpan;
        }

        public ReadOnlySpan<byte> Serialize<T>(T document, JsonTypeInfo<T> typeInfo)
        {
            var writer = Writer();
            JsonSerializer.Serialize(writer, document, typeInfo);
            writer.Flush();
            return _output.WrittenSpan;
        }

        [RequiresUnreferencedCode("Reflection-based JSON serialization.")]
        [RequiresDynamicCode("Reflection-based JSON serialization.")]
        public ReadOnlySpan<byte> Serialize(object document)
        {
            if (document is string json) return Encode(json);
            var writer = Writer();
            JsonSerializer.Serialize(writer, document, document.GetType());
            writer.Flush();
            return _output.WrittenSpan;
        }

        public void Dispose() => _json?.Dispose();

        private Utf8JsonWriter Writer()
        {
            _output.ResetWrittenCount();
            if (_json is null) _json = new Utf8JsonWriter(_output);
            else _json.Reset(_output);
            return _json;
        }
    }
}
