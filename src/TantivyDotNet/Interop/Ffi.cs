using System.Text;
using System.Text.Json;
using TantivyDotNet.Native;

namespace TantivyDotNet.Interop;

/// <summary>Helpers shared by every call into the native library.</summary>
internal static unsafe class Ffi
{
    /// <summary>Must match <c>ABI_VERSION</c> in native/src/lib.rs.</summary>
    internal const uint ExpectedAbiVersion = 7;

    /// <summary>Mirrors <c>WRITER_IGNORE_UNKNOWN_FIELDS</c> in native/src/lib.rs (flags of <c>tdn_index_writer</c>).</summary>
    internal const uint WriterIgnoreUnknownFields = 1;

    /// <summary>Mirrors <c>READER_RELOAD_ON_COMMIT</c> in native/src/lib.rs (flags of <c>tdn_index_reader</c>).</summary>
    internal const uint ReaderReloadOnCommit = 1;

    /// <summary>
    /// Mirrors <c>status::CANCELLED</c> in native/src/ffi.rs: the call saw its cancellation flag set.
    /// Not a <see cref="TantivyErrorCode"/>; it becomes an <see cref="OperationCanceledException"/>.
    /// </summary>
    internal const int StatusCancelled = 11;

    private static volatile bool s_abiChecked;

    /// <summary>Verifies once per process that the loaded native library speaks our ABI.</summary>
    internal static void EnsureAbi()
    {
        if (s_abiChecked) return;
        uint actual = NativeMethods.tdn_abi_version();
        if (actual != ExpectedAbiVersion)
        {
            throw new TantivyException(
                TantivyErrorCode.Error,
                $"Native library tantivy_dotnet has ABI version {actual}, but this TantivyDotNet build expects {ExpectedAbiVersion}. " +
                "The managed and native parts of the package are out of sync.");
        }
        s_abiChecked = true;
    }

    /// <summary>Throws the exception matching <paramref name="status"/>, consuming <paramref name="error"/>.</summary>
    internal static void Check(int status, TdnString error)
    {
        if (status == 0) return;
        string message = TakeString(error);
        throw (TantivyErrorCode)status switch
        {
            TantivyErrorCode.QueryParse => new QueryParseException(message),
            TantivyErrorCode.Corrupted => new IndexCorruptedException(message),
            TantivyErrorCode.LockBusy => new IndexLockedException(message),
            TantivyErrorCode.DiskFull => new DiskFullException(message),
            TantivyErrorCode.IncompatibleIndex => new IncompatibleIndexException(message),
            var code when Enum.IsDefined(code) => new TantivyException(code, message),
            _ => new TantivyException(TantivyErrorCode.Error, $"(unknown native status {status}) {message}"),
        };
    }

    /// <summary>
    /// Like <see cref="Check(int, TdnString)"/>, but a cancelled call (see <see cref="CancelFlag"/>)
    /// throws <see cref="OperationCanceledException"/> for <paramref name="token"/>.
    /// </summary>
    internal static void Check(int status, TdnString error, CancellationToken token)
    {
        if (status == StatusCancelled)
        {
            TakeString(error);
            throw new OperationCanceledException(token);
        }
        Check(status, error);
    }

    /// <summary>
    /// Links <paramref name="token"/> to a native cancellation flag: <paramref name="flag"/> (a
    /// local of the caller, which outlives the native call) is set to 1 when the token is canceled,
    /// and the native code polls it. Throws right away if the token is already canceled. Dispose the
    /// result after the native call returns; disposing waits for a callback that is running, so the
    /// flag is never written after the caller's frame is gone.
    /// </summary>
    /// <returns>The registration, and the pointer to pass to native code: null for a token that can't be canceled.</returns>
    internal static CancelFlag Cancellable(CancellationToken token, uint* flag)
    {
        token.ThrowIfCancellationRequested();
        if (!token.CanBeCanceled) return default;
        var registration = token.UnsafeRegister(static state => Volatile.Write(ref *(uint*)(nint)state!, 1u), (nint)flag);
        return new CancelFlag(registration, flag);
    }

    /// <summary>A native cancellation flag linked to a token, from <see cref="Cancellable"/>.</summary>
    internal readonly struct CancelFlag(CancellationTokenRegistration registration, uint* pointer) : IDisposable
    {
        /// <summary>The flag to pass to native code, or null.</summary>
        public uint* Pointer { get; } = pointer;

        public void Dispose() => registration.Dispose();
    }

    /// <summary>Copies a native UTF-8 buffer into a managed string and frees the buffer.</summary>
    internal static string TakeString(TdnString s)
    {
        try
        {
            return s.ptr == null ? string.Empty : Encoding.UTF8.GetString(s.ptr, checked((int)s.len));
        }
        finally
        {
            NativeMethods.tdn_string_free(s);
        }
    }

    /// <summary>
    /// Parses a Rust-allocated JSON buffer straight from native memory, then frees it. The element
    /// is backed by its own copy of the bytes (<see cref="JsonElement.ParseValue"/>), so it stays
    /// valid without disposing anything.
    /// </summary>
    internal static JsonElement TakeJson(TdnString s)
    {
        try
        {
            var reader = new Utf8JsonReader(new ReadOnlySpan<byte>(s.ptr, checked((int)s.len)));
            return JsonElement.ParseValue(ref reader);
        }
        finally
        {
            NativeMethods.tdn_string_free(s);
        }
    }

    internal static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);
}
