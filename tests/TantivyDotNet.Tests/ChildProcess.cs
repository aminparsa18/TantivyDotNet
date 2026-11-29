using System.Diagnostics;

namespace TantivyDotNet.Tests;

/// <summary>
/// Runs tests/TantivyDotNet.CrashHelper in a child process: to kill it mid-operation, or to run
/// operations that might crash the process (a crash then fails the test instead of the test host).
/// </summary>
internal sealed class ChildProcess : IDisposable
{
    private readonly Process _process;

    public ChildProcess(string mode, params string[] directories)
    {
        string dll = Path.Combine(AppContext.BaseDirectory, "TantivyDotNet.CrashHelper.dll");
        // Run the dll with the same dotnet host as the tests (set by the dotnet CLI), else from PATH.
        string host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } h ? h : "dotnet";
        var info = new ProcessStartInfo(host) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add(dll);
        info.ArgumentList.Add(mode);
        foreach (string directory in directories) info.ArgumentList.Add(directory);
        _process = Process.Start(info)!;
    }

    /// <summary>Runs <paramref name="mode"/> to the end and returns its output lines; fails if it doesn't exit with 0.</summary>
    public static string[] Run(string mode, IEnumerable<string> directories, TimeSpan? timeout = null)
    {
        using var child = new ChildProcess(mode, [.. directories]);
        var stderr = child._process.StandardError.ReadToEndAsync();
        var stdout = child._process.StandardOutput.ReadToEndAsync();
        if (!child._process.WaitForExit(timeout ?? TimeSpan.FromMinutes(2)))
        {
            child.Kill();
            Assert.Fail($"{mode} didn't finish in time. Output so far:\n{stdout.Result}");
        }
        child._process.WaitForExit(); // drains the redirected streams
        string output = stdout.Result;
        if (child._process.ExitCode != 0)
        {
            Assert.Fail($"{mode} crashed with exit code {child._process.ExitCode}.\nstdout:\n{output}\nstderr:\n{stderr.Result}");
        }
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>The next line the child printed; fails if it exited instead.</summary>
    public string ReadLine()
    {
        string? line = _process.StandardOutput.ReadLine();
        if (line is null)
        {
            _process.WaitForExit();
            Assert.Fail($"helper exited with {_process.ExitCode}: {_process.StandardError.ReadToEnd()}");
        }
        return line;
    }

    public void Kill()
    {
        _process.Kill(entireProcessTree: true);
        _process.WaitForExit();
    }

    public void Dispose()
    {
        if (!_process.HasExited) Kill();
        _process.Dispose();
    }
}
