using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TantivyDotNet.Tests;

/// <summary>
/// What the process holds right now, after a full garbage collection: resident memory, open index
/// files and threads. On Linux, glibc is first told to return freed memory to the system. <see cref="LeakTests"/> and <see cref="SoakTests"/> compare samples.
/// </summary>
internal sealed record ProcessUsage(long ResidentBytes, int IndexFiles, int Threads)
{
    public static ProcessUsage Now()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        // glibc keeps much of what the native library frees in its per-thread arenas, and how much
        // varies by over 100 MB with what ran before, which reads as a leak. Trimming returns the free
        // pages, so resident memory follows what's still allocated; leaked blocks stay.
        if (OperatingSystem.IsLinux()) _ = malloc_trim(0);
        using var process = Process.GetCurrentProcess();
        // The thread pool grows and shrinks on its own (more on many-core CI machines), so its
        // workers aren't counted: a leaked writer or reader leaks threads of its own.
        return new ProcessUsage(process.WorkingSet64, IndexFileCount(process), process.Threads.Count - ThreadPool.ThreadCount);
    }

    [DllImport("libc.so.6")]
    private static extern int malloc_trim(nuint pad);

    /// <summary>On Linux, the process's thread names with counts (for a failure message).</summary>
    public static string ThreadNames()
    {
        if (!OperatingSystem.IsLinux()) return "";
        var names = Directory.GetDirectories("/proc/self/task")
            .Select(t => { try { return File.ReadAllText(Path.Combine(t, "comm")).Trim(); } catch (IOException) { return "?"; } })
            .GroupBy(n => n).OrderBy(g => g.Key).Select(g => $"{g.Key} x{g.Count()}");
        return " Threads: " + string.Join(", ", names);
    }

    /// <summary>
    /// Open descriptors and memory mappings of files under the tests' temp folder (a leaked
    /// writer keeps its lock file open, a leaked reader its mmaps). Counting every descriptor
    /// would also count the runtime's lazily loaded assemblies and sockets. Windows has no
    /// cheap per-file listing, so there it's the process's handle count.
    /// </summary>
    private static int IndexFileCount(Process process)
    {
        if (OperatingSystem.IsWindows()) return process.HandleCount;
        if (OperatingSystem.IsLinux())
        {
            int fds = new DirectoryInfo("/proc/self/fd").GetFileSystemInfos()
                .Count(f => f.LinkTarget?.Contains("tdn-tests", StringComparison.Ordinal) == true);
            return fds + File.ReadLines("/proc/self/maps").Count(l => l.Contains("tdn-tests", StringComparison.Ordinal));
        }
        // macOS: lsof lists open files and mappings ("txt"), with paths under /private/var.
        using var lsof = Process.Start(new ProcessStartInfo("lsof", ["-n", "-P", "-Fn", "-p", Environment.ProcessId.ToString()])
        {
            RedirectStandardOutput = true,
        })!;
        int count = 0;
        while (lsof.StandardOutput.ReadLine() is { } line)
            if (line.StartsWith('n') && line.Contains("tdn-tests", StringComparison.Ordinal)) count++;
        lsof.WaitForExit();
        return count;
    }

    public override string ToString() => $"{ResidentBytes / 1_048_576.0:F1} MB resident, {IndexFiles} index files open, {Threads} threads outside the thread pool";
}
