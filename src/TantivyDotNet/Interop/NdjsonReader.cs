using System.Buffers;

namespace TantivyDotNet.Interop;

/// <summary>
/// Splits a UTF-8 stream into lines for <see cref="IndexWriter.AddDocumentsFromNdjson"/>, without
/// decoding it: a line is handed to the native parser as the bytes it was read as. Lines end with
/// <c>\n</c> or <c>\r\n</c>, a leading UTF-8 byte order mark is skipped, and blank lines (spaces,
/// tabs) are skipped. A line is buffered whole, so the buffer grows to the longest line.
/// </summary>
/// <remarks>
/// Use: <c>while (true) { while (r.TryReadLine(out var line)) Use(r.Span(line)); if (!r.Fill()) break; }</c>.
/// A range from <see cref="TryReadLine"/> is valid until the next <see cref="Fill"/>.
/// </remarks>
internal sealed class NdjsonReader(Stream stream) : IDisposable
{
    private const int InitialSize = 64 * 1024;

    private byte[] _buffer = ArrayPool<byte>.Shared.Rent(InitialSize);
    private int _start;
    private int _end;
    private bool _eof;
    private bool _bomChecked;

    /// <summary>The 1-based number of the line <see cref="TryReadLine"/> returned last.</summary>
    public long LineNumber { get; private set; }

    /// <summary>
    /// The next non-blank line among the bytes read so far. False when more must be read first
    /// (<see cref="Fill"/>), or when the stream is exhausted.
    /// </summary>
    public bool TryReadLine(out Range line)
    {
        if (!_bomChecked)
        {
            if (_end - _start < 3 && !_eof)
            {
                line = default;
                return false;
            }
            if (_buffer.AsSpan(_start, _end - _start).StartsWith("﻿"u8)) _start += 3;
            _bomChecked = true;
        }
        while (true)
        {
            var data = _buffer.AsSpan(_start, _end - _start);
            int newline = data.IndexOf((byte)'\n');
            int length;
            if (newline >= 0) length = newline;
            else if (_eof && data.Length > 0) length = data.Length;
            else
            {
                line = default;
                return false;
            }
            int start = _start;
            _start += newline >= 0 ? newline + 1 : length;
            LineNumber++;
            if (length > 0 && _buffer[start + length - 1] == (byte)'\r') length--;
            if (_buffer.AsSpan(start, length).IndexOfAnyExcept(" \t\r"u8) < 0) continue;
            line = new Range(start, start + length);
            return true;
        }
    }

    public ReadOnlySpan<byte> Span(Range line) => _buffer.AsSpan(line);

    /// <summary>Reads more of the stream. False once the stream is exhausted and every line was returned.</summary>
    public bool Fill()
    {
        if (_eof) return false;
        MakeRoom();
        Advance(stream.Read(_buffer, _end, _buffer.Length - _end));
        return true;
    }

    /// <inheritdoc cref="Fill"/>
    public async ValueTask<bool> FillAsync(CancellationToken cancellationToken)
    {
        if (_eof) return false;
        MakeRoom();
        Advance(await stream.ReadAsync(_buffer.AsMemory(_end), cancellationToken).ConfigureAwait(false));
        return true;
    }

    public void Dispose()
    {
        byte[] buffer = _buffer;
        _buffer = [];
        if (buffer.Length > 0) ArrayPool<byte>.Shared.Return(buffer);
    }

    private void Advance(int read)
    {
        if (read == 0) _eof = true;
        _end += read;
    }

    /// <summary>Moves the unread bytes to the front, and grows the buffer if they fill it (a long line).</summary>
    private void MakeRoom()
    {
        int unread = _end - _start;
        if (unread == _buffer.Length)
        {
            if (_buffer.Length >= Array.MaxLength)
                throw new InvalidDataException($"Line {LineNumber + 1} of the NDJSON stream is longer than {Array.MaxLength} bytes.");
            byte[] larger = ArrayPool<byte>.Shared.Rent((int)Math.Min(2L * _buffer.Length, Array.MaxLength));
            _buffer.AsSpan(_start, unread).CopyTo(larger);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = larger;
        }
        else if (_start > 0)
        {
            _buffer.AsSpan(_start, unread).CopyTo(_buffer);
        }
        _start = 0;
        _end = unread;
    }
}
