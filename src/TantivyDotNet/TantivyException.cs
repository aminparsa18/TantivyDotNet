namespace TantivyDotNet;

/// <summary>Categorizes errors reported by the native Tantivy engine.</summary>
public enum TantivyErrorCode
{
    /// <summary>An error with no more specific category.</summary>
    Error = 1,
    /// <summary>A malformed argument: bad schema, invalid document JSON, unknown field, heap too small, etc.</summary>
    InvalidArgument = 2,
    /// <summary>The query string could not be parsed.</summary>
    QueryParse = 3,
    /// <summary>The target directory already contains an index.</summary>
    IndexAlreadyExists = 4,
    /// <summary>A filesystem error, such as a missing directory or a permissions problem.</summary>
    Io = 5,
    /// <summary>Another writer holds the index lock. Only one <see cref="IndexWriter"/> may exist per index.</summary>
    LockBusy = 6,
    /// <summary>The native code hit an internal bug (a Rust panic). Please report it.</summary>
    Panic = 7,
    /// <summary>
    /// The index on disk uses a Tantivy index format this version can't read: it was written by a
    /// release whose Tantivy format is no longer supported, or by a newer release. Reindex the data,
    /// or read it with the release that wrote it.
    /// </summary>
    IncompatibleIndex = 8,
    /// <summary>
    /// The index's files are damaged: a file is cut short, garbled or missing, or <c>meta.json</c>
    /// can't be read. This comes from the storage or from something other than this library
    /// changing the files, not from a crash: a killed process leaves the last commit intact.
    /// <see cref="SearchIndex.VerifyIntegrity"/> lists the damaged files. Restore the index from a
    /// backup or rebuild it from the source data.
    /// </summary>
    Corrupted = 9,
    /// <summary>
    /// The disk holding the index is full, or the user's disk quota is used up. A commit or merge
    /// that fails this way changes nothing: the index stays at its last commit, and a failed
    /// commit rolls the writer back to it (see <see cref="IndexWriter.Commit"/>). Free some space
    /// and add the documents again.
    /// </summary>
    DiskFull = 10,
}

/// <summary>An error reported by the native Tantivy engine.</summary>
public class TantivyException : Exception
{
    /// <summary>Creates an exception with the given category and message.</summary>
    public TantivyException(TantivyErrorCode code, string message) : base(message) => Code = code;

    /// <summary>The error category.</summary>
    public TantivyErrorCode Code { get; }
}

/// <summary>Thrown when a query string isn't valid Tantivy query syntax or references unknown fields.</summary>
public sealed class QueryParseException(string message) : TantivyException(TantivyErrorCode.QueryParse, message);

/// <summary>
/// The index's files are damaged. Thrown with <see cref="TantivyErrorCode.Corrupted"/>; see that code
/// for the causes and what to do.
/// </summary>
public sealed class IndexCorruptedException(string message) : TantivyException(TantivyErrorCode.Corrupted, message);

/// <summary>
/// Another writer holds the index lock. Thrown with <see cref="TantivyErrorCode.LockBusy"/>. Only one
/// <see cref="IndexWriter"/> may exist per index: dispose the other one, or wait for it, and try again.
/// </summary>
public sealed class IndexLockedException(string message) : TantivyException(TantivyErrorCode.LockBusy, message);

/// <summary>
/// The disk is full or the disk quota is used up. Thrown with <see cref="TantivyErrorCode.DiskFull"/>;
/// the index stays at its last commit.
/// </summary>
public sealed class DiskFullException(string message) : TantivyException(TantivyErrorCode.DiskFull, message);

/// <summary>
/// The index was written in a Tantivy format this version can't read. Thrown with
/// <see cref="TantivyErrorCode.IncompatibleIndex"/>.
/// </summary>
public sealed class IncompatibleIndexException(string message) : TantivyException(TantivyErrorCode.IncompatibleIndex, message);
