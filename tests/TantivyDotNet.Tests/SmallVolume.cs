using System.Diagnostics;

namespace TantivyDotNet.Tests;

/// <summary>
/// A small, separate file system mounted at <see cref="Path"/>, to fill up for real: a disk image
/// (hdiutil) on macOS, a tmpfs (passwordless sudo) on Linux. Where neither works (Windows, or no
/// sudo), the test is skipped, unless TDN_REQUIRE_SMALL_VOLUME is set (CI sets it on Linux and
/// macOS), in which case it fails.
/// </summary>
internal sealed class SmallVolume : IDisposable
{
    private readonly TempDirectory _root = new("-volume");
    private readonly bool _mounted;

    public SmallVolume(int megabytes)
    {
        Path = System.IO.Path.Combine(_root.Path, "mnt");
        Directory.CreateDirectory(Path);
        string? error;
        if (OperatingSystem.IsMacOS())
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

    public long FreeBytes => new DriveInfo(Path).AvailableFreeSpace;

    public void Dispose()
    {
        if (_mounted)
        {
            if (OperatingSystem.IsMacOS())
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
