using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Xunit;

namespace ManagedCompressions.Tests;

/// <summary>
/// Tests of what a codec does once an allocation of its own has failed. They run in a process of their
/// own, whose heap is held to a few tens of mebibytes (<c>DOTNET_GCHeapHardLimit</c>): the other tests
/// keep their memory, and a codec that writes outside its buffers ends that process only.
/// </summary>
internal static class LimitedHeap
{
    private const string Variable = "MANAGEDCOMPRESSIONS_LIMITED_HEAP";

    /// <summary>The runtime's limit of the whole heap, and the start of the names of its limits of one heap.</summary>
    private const string Limit = "DOTNET_GCHeapHardLimit";

    /// <summary>The processes a test may take, when it is the runtime that ends them for lack of memory.</summary>
    private const int Attempts = 3;

    /// <summary>
    /// Runs <paramref name="body"/>, the calling test's whole content, in a process whose heap holds
    /// <paramref name="mebibytes"/>: this test alone, started again, which finds itself in that process and
    /// runs it. Fails with what that process said when it fails, or ends in the middle.
    /// </summary>
    public static Task Run(int mebibytes, Action body) => Run([(Limit, mebibytes)], body);

    /// <summary>
    /// The same, with a limit for each of the runtime's heaps in place of one for all of them, in MiB: small
    /// objects, large ones, and pinned ones. Under a single limit, what fills the last two leaves nothing to
    /// the first: the runtime ends the process when a collection, or a thread of the pool, finds no memory
    /// there.
    /// </summary>
    public static Task Run(int small, int large, int pinned, Action body) =>
        Run([(Limit + "SOH", small), (Limit + "LOH", large), (Limit + "POH", pinned)], body);

    private static async Task Run((string Name, int Mebibytes)[] limits, Action body)
    {
        if (Environment.GetEnvironmentVariable(Variable) == "1")
        {
            body();
            return;
        }

        string assembly = typeof(LimitedHeap).Assembly.Location;
        Assert.SkipWhen(assembly.Length == 0, "the tests are in one file, which cannot be started for one of them");
        var start = new ProcessStartInfo(DotnetHost()) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in (string[])["exec", assembly, "-displayName", TestContext.Current.Test!.TestDisplayName, "-noLogo", "-noColor", "-noAutoReporters"])
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment[Variable] = "1";
        foreach ((string variable, int mebibytes) in limits)
        {
            // Given to that process alone: set in this one, they would be those of any other it starts meanwhile.
            start.Environment[variable] = ((long)mebibytes << 20).ToString("X", CultureInfo.InvariantCulture);
        }

        for (int attempt = 1; ; attempt++)
        {
            using Process process = Process.Start(start)!;
            Task<string> output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            Task<string> error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            if (process.ExitCode == 0)
            {
                return;
            }

            string said = $"In a heap of {string.Join(" + ", limits.Select(limit => limit.Mebibytes))} MiB, exit code {process.ExitCode}:\n{await output}\n{await error}";
            if (attempt == Attempts || !IsTheRuntimesEnd(said))
            {
                Assert.Fail(said);
            }

            TestContext.Current.TestOutputHelper?.WriteLine($"Attempt {attempt}, begun again. {said}");
        }
    }

    /// <summary>
    /// Whether the runtime ended the process for want of memory of its own, to start a thread or to collect,
    /// which says nothing of the codec: no test failed, and nothing of this library was running.
    /// </summary>
    private static bool IsTheRuntimesEnd(string said) =>
        (said.Contains("Out of memory.", StringComparison.Ordinal) || said.Contains(nameof(OutOfMemoryException), StringComparison.Ordinal))
        && !said.Contains("[FAIL]", StringComparison.Ordinal)
        && !said.Contains(" at ManagedCompressions.", StringComparison.Ordinal);

    /// <summary>
    /// Fills the heap but for some <paramref name="kibibytes"/>, and returns what fills it: the next large
    /// allocation fails, for as long as the caller keeps it.
    /// </summary>
    public static List<byte[]> LeaveOnly(int kibibytes)
    {
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        var ballast = new List<byte[]>(4096);
        foreach ((int size, bool pinned) in ((int, bool)[])[(1 << 20, false), (1 << 17, false), (1 << 17, true), (1 << 14, true)])
        {
            try
            {
                while (true)
                {
                    ballast.Add(GC.AllocateUninitializedArray<byte>(size, pinned));
                }
            }
            catch (OutOfMemoryException)
            {
                // Full, for this size and this heap: the codecs' buffers are pinned ones for the most part.
            }
        }

        for (int free = 0; free < kibibytes && ballast.Count > 0; ballast.RemoveAt(ballast.Count - 1))
        {
            free += ballast[^1].Length >> 10;
        }

        return ballast;
    }

    /// <summary>The host that runs this process, or the one of the runtime it runs on when it was started by its own executable.</summary>
    private static string DotnetHost()
    {
        string name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        if (Path.GetFileName(Environment.ProcessPath) == name)
        {
            return Environment.ProcessPath!;
        }

        // <root>/shared/Microsoft.NETCore.App/<version>/
        string root = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        string host = Path.Combine(root, name);
        return File.Exists(host) ? host : name;
    }
}
