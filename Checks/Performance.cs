using System.Diagnostics;
using Masaha.Core;

namespace Masaha.Checks;

internal static partial class Program
{
    // One fixture edit, performed by the simulated producer after enumeration starts.
    private static void LiveChange()
    {
        string root = Folder("change");
        var files = Enumerable.Range(0, 8).Select(i => Put(root, $"item-{i}", 10)).ToArray();
        bool changed = false;
        var result = Scanner.Scan(root, progress: p =>
        {
            if (changed || p.Files != 1) return;
            changed = true;
            foreach (string file in files)
            {
                if (file == p.Current) continue;
                using var writer = new FileStream(file, FileMode.Append, FileAccess.Write);
                writer.WriteByte(1);
                writer.Flush(true);
            }
            Put(root, "new-entry", 10);
        });
        Verify(changed && result.Root.Partial && result.Nodes.Any(n => n.Issue == Issue.Changed), "live edit traced");
    }

    private static void Cancellation()
    {
        string root = Folder("cancel");
        for (int i = 0; i < 270; i++) Put(root, $"item-{i}", 0);
        using var cts = new CancellationTokenSource();
        long start = 0;
        var cancelled = Scanner.Scan(root, cts.Token, p =>
        {
            if (start == 0 && p.Files > 0)
            {
                start = Stopwatch.GetTimestamp();
                cts.Cancel();
            }
        });
        var elapsed = Stopwatch.GetElapsedTime(start);
        Verify(start != 0 && cancelled.Cancelled && cancelled.Root.Partial && cancelled.Files is > 0 and < 270, "cancel after live pulse");
        Verify(elapsed.TotalSeconds <= 2, "cancellation deadline");
        var before = Scanner.Scan(root, cts.Token);
        Verify(before.Cancelled && before.Files == 0 && before.Root.Counted == null, "pre-cancel");
        var progress = new List<Pulse>();
        var after = Scanner.Scan(root, progress: progress.Add);
        Verify(!after.Cancelled && !after.Root.Partial && after.Files == 270, "rescan after cancellation");
        Verify(progress.Count >= 3 && progress[0].Files == 1 && progress[^1].Files == after.Files &&
            progress[^1].Counted == after.Root.Counted && progress.Zip(progress.Skip(1), (a,b) => b.Files - a.Files)
                .All(delta => delta is >= 0 and <= 256), "bounded progress and final snapshot");
    }

    private static double P95(List<double> values) => values.Order().ElementAt((int)Math.Ceiling(values.Count * 0.95) - 1);
    private const double MiB = 1024.0 * 1024;

    private static void Measure(string stage, Func<Snapshot> scan)
    {
        using var process = Process.GetCurrentProcess();
        TimeSpan cpu = process.TotalProcessorTime;
        Verify(Fixtures.GetProcessIoCounters(process.Handle, out var first), "initial IO counters");
        var timer = Stopwatch.StartNew();
        var result = scan();
        timer.Stop();
        process.Refresh();
        var delta = process.TotalProcessorTime - cpu;
        Verify(Fixtures.GetProcessIoCounters(process.Handle, out var last), "final IO counters");
        Console.WriteLine($"  {stage} files={result.Files} logical={result.Root.Logical} counted={result.Root.Counted} " +
            $"scanMs={timer.Elapsed.TotalMilliseconds:F3} cpuMs={delta.TotalMilliseconds:F3} handles={process.HandleCount} " +
            $"workingMiB={process.WorkingSet64 / MiB:F2} privateMiB={process.PrivateMemorySize64 / MiB:F2} peakWorkingMiB={process.PeakWorkingSet64 / MiB:F2} " +
            $"readBytes={last.ReadBytes-first.ReadBytes} writeBytes={last.WriteBytes-first.WriteBytes} otherBytes={last.OtherBytes-first.OtherBytes}");
        Verify(!result.Root.Partial && !result.Cancelled, "complete timed scan");
        if (stage == "million-synthetic")
        {
            Verify(result.Files == 1_000_000 && result.Root.Logical == 1_000_000 && result.Root.Counted == 4_096_000_000L, "million totals");
            Verify(process.PeakWorkingSet64 / MiB <= 800, "million peak working set <= 800 MiB");
        }
        GC.KeepAlive(result);
    }

    private static void Resources()
    {
        string root = Folder("rescan");
        int files = 0;
        foreach (int total in new[] { 32, 512, 2048 })
        {
            for (; files < total; files++) Put(root, $"probe-{files:D5}.bin", 0);
            var warmup = Scanner.Scan(root);
            Verify(warmup.Files == total && !warmup.Root.Partial, "staged warmup");
            Measure("native-warm", () => Scanner.Scan(root));
        }
        var cancel = new List<double>();
        var scan = new List<double>();
        var query = new List<double>();
        var filter = new Filter("probe-", Extension: "bin", Min: 0, Max: 0);
        using var process = Process.GetCurrentProcess();
        void Cycle(bool record)
        {
            using var cts = new CancellationTokenSource();
            long start = 0;
            var interrupted = Scanner.Scan(root, cts.Token, p =>
            {
                if (start != 0 || p.Files <= 1) return;
                start = Stopwatch.GetTimestamp();
                cts.Cancel();
            });
            var latency = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Verify(interrupted.Cancelled && interrupted.Files is > 1 and < 2048 && interrupted.Root.Partial, "repeat cancellation");
            var clock = Stopwatch.StartNew();
            var result = Scanner.Scan(root);
            double elapsed = clock.Elapsed.TotalMilliseconds;
            Verify(result.Files == files && !result.Root.Partial && !result.Cancelled, "repeat full scan");
            clock.Restart();
            int matches = result.Nodes.Count(n => Query.Matches(n, filter));
            double operation = clock.Elapsed.TotalMilliseconds;
            Verify(matches == files, "filter all");
            if (record) { cancel.Add(latency); scan.Add(elapsed); query.Add(operation); }
        }
        Cycle(false);
        long Collect()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            process.Refresh();
            return GC.GetTotalMemory(true);
        }
        long heapBefore = Collect();
        int initial = process.HandleCount;
        for (int i = 0; i < 20; i++) Cycle(true);
        long heapAfter = Collect();
        int final = process.HandleCount;
        Console.WriteLine($"  pairs={cancel.Count} cancelP95Ms={P95(cancel):F3} cancelMaxMs={cancel.Max():F3} scanP95Ms={P95(scan):F3} " +
            $"filterOnlyP95Ms={P95(query):F3} handles={initial}->{final} retainedManagedMiB={heapBefore/MiB:F3}->{heapAfter/MiB:F3}");
        Verify(P95(cancel) <= 2000 && final <= initial + 8 && heapAfter - heapBefore < 4 * MiB, "cancellation and retained resources");
    }

    private static void Million()
    {
        if (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes < 2L * 1024 * 1024 * 1024)
            throw new CheckFailed("memory budget unavailable for synthetic stress");
        static IEnumerable<Observation> Generate(string root, int length, CancellationToken token)
        {
            for (int i = 1; i <= length; i++)
            {
                token.ThrowIfCancellationRequested();
                yield return new Observation(Path.Combine(root, $"entry-{i:D7}.bin"), false, 1, 4096,
                    new(1, (ulong)i, 0), 1, DateTime.UnixEpoch);
            }
        }
        var warm = new Scanner(new Inject((r, token) => Generate(r, 10_000, token)));
        Verify(warm.Scan(runRoot).Files == 10_000, "synthetic warmup");
        var scanner = new Scanner(new Inject((r, token) => Generate(r, 1_000_000, token)));
        Measure("million-synthetic", () => scanner.Scan(runRoot));
    }
}
