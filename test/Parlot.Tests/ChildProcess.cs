using System;
using System.Diagnostics;
#if !NETFRAMEWORK
using System.IO;
#endif
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Xunit;

namespace Parlot.Tests;

/// <summary>
/// Runs a test again in a process of its own, for a test whose failure ends the process, like a stack overflow. Linked in
/// the test projects which need it.
/// </summary>
internal static class ChildProcess
{
    private const string Variable = "PARLOT_TEST_IN_CHILD_PROCESS";

    /// <summary>
    /// Runs <paramref name="test"/> when this process is the child one, otherwise starts the child process for the test
    /// method and fails when it does.
    /// </summary>
    public static void RunTest(Type testClass, string testMethod, Action test)
    {
        var name = testClass.FullName + "." + testMethod;

        if (Environment.GetEnvironmentVariable(Variable) == name)
        {
            // The test can end this process: Windows mustn't wait for someone to close a dialog about it
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                // SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX
                SetErrorMode(0x0001 | 0x0002);
            }

            test();
            return;
        }

        var assembly = testClass.Assembly.Location;
        var start = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

#if NETFRAMEWORK
        start.FileName = assembly;
        start.Arguments = "--filter-method " + name;
#else
        // The process is either the application host of the test assembly or dotnet
        start.FileName = Environment.ProcessPath;
        var host = Path.GetFileNameWithoutExtension(start.FileName) == "dotnet" ? "exec \"" + assembly + "\" " : "";
        start.Arguments = host + "--filter-method " + name;
#endif

        start.Environment[Variable] = name;

        using var process = Process.Start(start);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();

        // A process which overflowed its stack can also hang instead of exiting
        var exited = process.WaitForExit(120_000);

        if (!exited)
        {
            process.Kill();
            process.WaitForExit(10_000);
        }

        // Something which the process started can hold the pipes open after it
        Task.WaitAll(new Task[] { output, error }, 10_000);

        var outcome = exited ? "exited with code " + process.ExitCode : "didn't exit";
        Assert.True(exited && process.ExitCode == 0, $"{name} {outcome} in its own process.\n{Start(output)}\n{Start(error)}");

        // The trace of a stack overflow is very long
        static string Start(Task<string> read) =>
            read.Status != TaskStatus.RanToCompletion ? "(its output wasn't closed)"
            : read.Result.Length <= 4000 ? read.Result
            : read.Result.Substring(0, 4000);
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);
}
