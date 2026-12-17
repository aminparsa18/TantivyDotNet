using System.Diagnostics;

namespace TantivyDotNet.Tests;

/// <summary>
/// A small, separate file system mounted at <see cref="Path"/>, to fill up for real: a disk image
/// (hdiutil) on macOS, a tmpfs (passwordless sudo) on Linux, an NTFS VHD (diskpart, needs an elevated
/// process) on Windows. Where none works (no sudo, not elevated), the test is skipped, unless
/// TDN_REQUIRE_SMALL_VOLUME is set (CI sets it everywhere), in which case it fails.
/// </summary>
internal sealed class SmallVolume : IDisposable
{
    private readonly TempDirectory _root = new("-volume");
    private readonly bool _mounted;
    private readonly string _vhd;

    public SmallVolume(int megabytes)
    {
        Path = System.IO.Path.Combine(_root.Path, "mnt");
        Directory.CreateDirectory(Path);
        _vhd = System.IO.Path.Combine(_root.Path, "volume.vhd");
        string? error;
        if (OperatingSystem.IsWindows())
        {
            error = Diskpart(
                $"create vdisk file=\"{_vhd}\" maximum={megabytes} type=fixed",
                $"select vdisk file=\"{_vhd}\"",
                "attach vdisk",
                "create partition primary",
                "format fs=ntfs quick label=tdnfull",
                $"assign mount=\"{Path}\"");
            // Whatever got as far as attaching must not outlive the test.
            if (error is not null && File.Exists(_vhd)) Diskpart($"select vdisk file=\"{_vhd}\"", "detach vdisk");
        }
        else if (OperatingSystem.IsMacOS())
        {
            string image = System.IO.Path.Combine(_root.Path, "volume.dmg");
            error = Run("hdiutil", "create", "-size", $"{megabytes}m", "-fs", "HFS+", "-volname", "tdnfull", "-layout", "NONE", image)
                ?? Run("hdiutil", "attach", "-nobrowse", "-noverify", "-mountpoint", Path, image);
        }
        else if (OperatingSystem.IsLinux())
        {
            error = Run("sudo", "-n", "mount", "-t", "tmpfs", "-o", $"size={megabytes}m,mode=0777", "tmpfs", Path);
        }
        else
        {
            error = "no small volume on this OS";
        }
        if (error is not null)
        {
            _root.Dispose();
            string reason = $"Can't create a {megabytes} MB volume: {error}";
            if (Environment.GetEnvironmentVariable("TDN_REQUIRE_SMALL_VOLUME") is { Length: > 0 }) Assert.Fail(reason);
            Assert.Skip(reason);
        }
        _mounted = true;
    }

    /// <summary>The mount point.</summary>
    public string Path { get; }

    public long FreeBytes
    {
        get
        {
            // DriveInfo only understands drive letters, and would report the volume holding the mount point.
            if (OperatingSystem.IsWindows())
                return GetDiskFreeSpaceEx(Path + System.IO.Path.DirectorySeparatorChar, out ulong free, out _, out _) ? (long)free : 0;
            return new DriveInfo(Path).AvailableFreeSpace;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong free, out ulong total, out ulong totalFree);

    public void Dispose()
    {
        if (_mounted)
        {
            if (OperatingSystem.IsWindows())
            {
                // Same abandoned merges as on macOS: detaching a VHD dismounts it even with files open, and
                // a merge still reading through a memory map would then fault. Files can't be deleted while
                // they're open or mapped, so delete until nothing is left (best effort, 60 s).
                var until = DateTime.UtcNow.AddSeconds(60);
                while (DateTime.UtcNow < until)
                {
                    var left = FilesOnWindowsVolume();
                    foreach (string file in left)
                    {
                        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    }
                    if (left.Count == 0) break;
                    Thread.Sleep(200);
                }
                // The detach can fail while something still holds the volume, and Windows can keep the
                // image open for a moment after it succeeds (the folder delete below then fails with
                // "being used by another process"), so detach until the image file can be opened exclusively.
                until = DateTime.UtcNow.AddSeconds(60);
                while (!VhdReleased() && DateTime.UtcNow < until)
                {
                    Diskpart($"select vdisk file=\"{_vhd}\"", "detach vdisk");
                    Thread.Sleep(500);
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                // A writer rolled back after a full disk abandons the merges it was running (Tantivy's
                // rollback doesn't wait for them), and they keep reading the volume's files through
                // memory maps after the test has disposed everything. Force-detaching under them
                // crashes the process with SIGBUS, so wait until the volume is no longer busy.
                var until = DateTime.UtcNow.AddSeconds(60);
                while (Run("hdiutil", "detach", Path) is not null && DateTime.UtcNow < until) Thread.Sleep(200);
                Run("hdiutil", "detach", Path, "-force");
            }
            else
            {
                // A lazy unmount keeps open files and maps working until they're closed.
                Run("sudo", "-n", "umount", "-l", Path);
            }
        }
        _root.Dispose();
    }

    /// <summary>Whether nothing has the VHD file open any more (an attached image is held open by the system).</summary>
    private bool VhdReleased()
    {
        try
        {
            using var _ = new FileStream(_vhd, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>The files left on the volume, ignoring the system folder NTFS creates (and denies access to).</summary>
    private List<string> FilesOnWindowsVolume()
    {
        var files = new List<string>();
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(Path))
            {
                if (System.IO.Path.GetFileName(entry) is "System Volume Information" or "$RECYCLE.BIN") continue;
                if (Directory.Exists(entry)) files.AddRange(Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories));
                else files.Add(entry);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return files;
    }

    /// <summary>Runs diskpart commands as a script; returns null on success, else its output.</summary>
    private static string? Diskpart(params string[] commands)
    {
        string script = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"tdn-diskpart-{Guid.NewGuid():N}.txt");
        File.WriteAllLines(script, commands);
        try { return Run("diskpart", "/s", script); }
        finally { File.Delete(script); }
    }

    /// <summary>Runs a command; returns null on success, else its output.</summary>
    private static string? Run(string file, params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (string a in args) info.ArgumentList.Add(a);
            using var p = Process.Start(info)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            string stderr = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(TimeSpan.FromSeconds(60)))
            {
                p.Kill(entireProcessTree: true);
                return $"{file} timed out";
            }
            return p.ExitCode == 0 ? null : $"{file} exited with {p.ExitCode}: {stderr.Trim()} {stdout.Result.Trim()}";
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return $"{file}: {e.Message}";
        }
    }
}
