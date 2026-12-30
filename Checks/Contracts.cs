using System.Text.Json;
using Microsoft.VisualBasic.FileIO;
using Masaha.Core;

namespace Masaha.Checks;

internal static partial class Program
{
    // Guard the actual native-provider decision without provisioning a synchronization account.
    // This checks dispatch only. It cannot observe a real cloud provider or network traffic.
    private static void Classification()
    {
        var classify = typeof(WindowsSource).GetMethod("Classify",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .CreateDelegate<Func<FileAttributes, uint, Issue>>();
        const FileAttributes rp = FileAttributes.ReparsePoint;
        Verify(classify(FileAttributes.Normal, 0) == Issue.None, "ordinary file");
        foreach (var flags in new[] { FileAttributes.Offline, (FileAttributes)0x40000, (FileAttributes)0x400000 })
            Verify(classify(flags, 0) == Issue.Cloud, "recall flags");
        foreach (uint family in Enumerable.Range(0, 16).Select(i => (uint)i << 12))
            Verify(classify(rp, 0x9000001A | family) == Issue.Cloud, "cloud tag family");
        Verify(classify(rp, 0xA000000C) == Issue.Link && classify(rp, 0xA0000003) == Issue.Mount &&
            classify(rp, 0) == Issue.Reparse, "separate reparse classes");
    }

    private sealed class Inject(Func<string, CancellationToken, IEnumerable<Observation>> supply) : ISource
    {
        public IEnumerable<Observation> Read(string root, CancellationToken token) => supply(root, token);
    }

    private static Snapshot Fake(params Observation[] items) =>
        new Scanner(new Inject((_, _) => items)).Scan(runRoot);

    private static Observation Sample(string name, long? logical = 4, long? allocation = 8, ulong low = 1) =>
        new(Path.Combine(runRoot, name), false, logical, allocation, new FileKey(7, low, 0), 1, DateTime.UnixEpoch);

    private static void Unavailable()
    {
        foreach (Issue issue in new[] { Issue.Denied, Issue.Changed, Issue.Offline, Issue.Missing, Issue.Cloud })
        {
            var result = Fake(Sample("candidate", issue == Issue.Cloud ? 42 : null, null) with { Issue = issue });
            Verify(result.Root.Counted == null && result.Root.Partial && result.Issues == 1, "no fabricated zero");
            Verify(result.Nodes[1].Issue == issue && result.Nodes[1].Counted == null, "reason retained");
            if (issue == Issue.Cloud) Verify(result.Root.Logical == 42, "cloud metadata retained");
        }
        foreach (Exception error in new Exception[] { new UnauthorizedAccessException(), new IOException() })
        {
            IEnumerable<Observation> Interrupt()
            {
                yield return Sample("prior");
                throw error;
            }
            var scan = new Scanner(new Inject((_, _) => Interrupt())).Scan(runRoot);
            Verify(scan.Root.Partial && scan.Root.Logical == 4 && scan.Issues == 1, "partial after interrupted enumeration");
            Verify(scan.Root.Issue == (error is IOException ? Issue.Io : Issue.Denied), "read exception classification");
        }
        var folder = new Observation(Path.Combine(runRoot, "closed"), true);
        var merged = Fake(folder, folder with { Issue = Issue.Denied });
        Verify(merged.Folders == 1 && merged.Nodes[1].Issue == Issue.Denied && merged.Root.Counted == null, "one unreadable child");
        var mixed = Fake(Sample("known"), Sample("no-id") with { Key = null });
        Verify(mixed.Issues == 1 && mixed.Root.Partial && mixed.Root.Logical == 8 &&
            mixed.Root.Counted == 8 && mixed.Nodes[2].Counted == null, "mixed coverage");
        var invalid = Fake(Sample("zero-key", low: 0));
        Verify(invalid.Root.Counted == null && invalid.Root.Partial, "zero identifier");
    }

    private static void Identity()
    {
        var result = Fake(Sample("a") with { Links = 2 }, Sample("b") with { Links = 2 },
            Sample("different-volume") with { Key = new(8, 1, 0) },
            Sample("different-high-half") with { Key = new(7, 1, 1) });
        Verify(result.Root.Logical == 16 && result.Root.Allocated == 32 && result.Root.Counted == 24 &&
            result.Aliases == 1 && !result.Root.Partial, "full 128-bit identity and volume");
        Verify(result.Nodes[2].Owner == result.Nodes[1] && result.Nodes[2].Counted == 0, "owner pointer");
    }

    private static void IdentityConflict()
    {
        Observation changed = Sample("unstable", allocation: 16) with { Issue = Issue.Changed };
        foreach (Snapshot r in new[] { Fake(Sample("old"), changed), Fake(changed, Sample("new")) })
            Verify(r.Root.Partial && r.Root.Counted == null && r.Nodes.Skip(1).All(n => n.Counted == null),
                "changed identity cannot retain stale allocation in either order");
        foreach (var different in new[]
        {
            Sample("c", logical: 5), Sample("c", allocation: 16), Sample("c") with { ModifiedUtc = DateTime.UnixEpoch.AddSeconds(1) }
        })
        {
            var result = Fake(Sample("a") with { Links = 3 }, Sample("b") with { Links = 3 }, different with { Links = 3 });
            Verify(result.Root.Partial && result.Root.Counted == null, "three-way conflict cannot become a measured zero");
            Verify(result.Nodes.Skip(1).All(n => n.Counted == null && n.Issue == Issue.Conflict &&
                n.CountedQuality == Quality.Conflicting), "all members invalidated");
        }
    }

    private static void Numeric()
    {
        var folder = new Observation(Path.Combine(runRoot, "child"), true);
        var nested = Fake(folder, Sample(Path.Combine("child", "max"), long.MaxValue, long.MaxValue),
            Sample(Path.Combine("child", "one"), 1, 1, 2), Sample("safe", 7, 9, 3));
        Verify(nested.Root.Logical == null && nested.Root.Counted == null && nested.Root.Allocated == null &&
            nested.Root.Partial && nested.Root.Issue == Issue.Overflow, "nested overflow propagation");
        var mixed = Fake(Sample("max", long.MaxValue, 4096), Sample("one", 1, 8, 2));
        Verify(mixed.Root.Logical == null && mixed.Root.Counted == 4104 && mixed.Root.Partial, "independent overflow");
        var negative = Fake(Sample("negative", -1, -5));
        Verify(negative.Root.Partial && negative.Root.Logical == null && negative.Root.Counted == null, "reject negative sizes");
        Verify(Query.Share(0, 0) == null && Query.Share(1, null) == null && Query.Share(null, 9) == null &&
            Query.Share(long.MaxValue, long.MaxValue) == 100m, "ratios and division by zero");
        Verify(Query.Bytes(null) != Query.Bytes(0) && Query.Bytes(1024) == "1 KiB" &&
            Query.Bytes(long.MaxValue).EndsWith("EiB", StringComparison.Ordinal), "binary units");
    }

    private static void Filters()
    {
        var result = Fake(Sample("عربي-Example.TXT", 99), Sample("example.txt.dat", 100, low: 2),
            Sample("unknown", null, null) with { ModifiedUtc = null });
        var file = result.Nodes[1];
        var filter = new Filter("عربي-ex", Path.GetFileName(runRoot), "txt", 99, 99,
            DateTime.UnixEpoch, DateTime.UnixEpoch.AddTicks(1));
        Verify(Query.Matches(file, filter) && Query.Matches(file, filter with { Extension = ".TxT" }), "compound filter");
        foreach (var reject in new[]
        {
            filter with { Name = "absent" }, filter with { Path = "absent" }, filter with { Extension = ".dat" },
            filter with { Min = 100 }, filter with { Max = 98 }, filter with { UntilUtc = DateTime.UnixEpoch },
            filter with { FromUtc = DateTime.UnixEpoch.AddTicks(1) }
        })
            Verify(!Query.Matches(file, reject), "filter rejection");
        Verify(!Query.Matches(result.Nodes[2], new Filter(Extension: "txt")) &&
            !Query.Matches(result.Nodes[3], new Filter(Min: 0)) &&
            !Query.Matches(result.Nodes[3], new Filter(FromUtc: DateTime.UnixEpoch)), "extension and unknown values");
    }

    private static void Reports()
    {
        const string marker = "TESTPRIVATE42";
        string folder = Folder("reports");
        string[] formulas = ["=", "+", "-", "@", " +", "＝", "＠", "＋", "－", "\t="];
        var rest = formulas.Select((prefix, i) => Sample(prefix + marker + i + ",x", low: (ulong)i + 1));
        var result = Fake([.. rest, Sample("عربي-" + marker + "\"line\nbreak", null, null) with { Issue = Issue.Denied }]);
        foreach (bool redact in new[] { false, true })
        {
            var destination = Path.Combine(folder, redact ? "private" : "explicit");
            Report.Write(destination + ".csv", result, redact, false);
            Report.Write(destination + ".json", result, redact, true);
            string csv = File.ReadAllText(destination + ".csv");
            string json = File.ReadAllText(destination + ".json");
            Verify(csv.Contains(marker) != redact && json.Contains(marker) != redact, "privacy marker");
            if (redact)
                Verify(!csv.Contains(Path.GetFileName(runRoot)) && !json.Contains(Path.GetFileName(runRoot)), "private root");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var entries = root.GetProperty("entries");
            Verify(root.GetProperty("redacted").GetBoolean() == redact &&
                entries.GetArrayLength() == result.Files && root.GetProperty("root").GetProperty("logical").GetInt64() == result.Root.Logical,
                "JSON summary");
            Verify(entries[formulas.Length].GetProperty("counted").ValueKind == JsonValueKind.Null, "null round trip");
            foreach (var item in entries.EnumerateArray())
            {
                var node = result.Nodes[item.GetProperty("id").GetInt32()];
                if (redact) Verify(!item.TryGetProperty("path", out _) && !item.TryGetProperty("name", out _) &&
                    !item.TryGetProperty("modifiedUtc", out _), "private JSON fields");
                else Verify(item.GetProperty("path").GetString() == node.Path && item.GetProperty("name").GetString() == node.Name, "unredacted JSON");
            }
            using var parser = new TextFieldParser(new StringReader(csv)) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
            parser.SetDelimiters(",");
            var header = parser.ReadFields()!;
            int count = 0;
            while (!parser.EndOfData)
            {
                var fields = parser.ReadFields()!;
                Verify(fields.Length == header.Length && fields[0] == (count + 1).ToString(), "CSV structure");
                if (redact) Verify(fields[3] == "" && fields[4] == "" && fields[10] == "", "private CSV fields");
                else if (count < formulas.Length) Verify(fields[3].StartsWith('\''), "neutralize formula prefix");
                Verify(fields[5] == result.Nodes[count + 1].Logical.ToString() &&
                    fields[7] == result.Nodes[count + 1].Counted.ToString(), "CSV sizes");
                count++;
            }
            Verify(count == result.Files, "CSV row boundaries");
        }
    }

    private static void StreamingReport()
    {
        const int count = 2048;
        var snapshot = Fake(Enumerable.Range(1, count).Select(i =>
            Sample($"streamed-{i}", i, 4096, (ulong)i)).ToArray());
        string json = Path.Combine(Folder("bulk"), "bulk.json");
        Report.Write(json, snapshot, true, true);
        using var data = JsonDocument.Parse(File.ReadAllBytes(json));
        var entries = data.RootElement.GetProperty("entries");
        Verify(new FileInfo(json).Length > 65536 && entries.GetArrayLength() == count &&
            entries[count - 1].GetProperty("logical").GetInt64() == count &&
            entries.EnumerateArray().Sum(row => row.GetProperty("counted").GetInt64()) == snapshot.Root.Counted,
            "stream flush and row conservation");
    }

    private static void ReportFailure()
    {
        string folder = Folder("report-failure");
        string target = Put(folder, "existing.csv", 5);
        string before = Digest(target);
        var result = Fake(Sample("entry"));
        foreach (string destination in new[] { target, target + ":stream.csv", target + ".exe", Path.Combine(folder, "missing", "x.csv") })
        {
            bool rejected = false;
            try { Report.Write(destination, result, true, false); }
            catch (IOException) { rejected = true; }
            Verify(rejected && Digest(target) == before && result.Root.Logical == 4, "reject unsafe write without loss");
        }
        Report.Write(Path.Combine(folder, "retry.json"), result, true, true);
        string emptyCsv = Path.Combine(folder, "denied.csv");
        Report.Write(emptyCsv, Fake(new Observation(runRoot, true, Issue: Issue.Denied)), true, false);
        string[] records = File.ReadAllLines(emptyCsv);
        Verify(records.Length == 2 && records[1].StartsWith("0,,") &&
            records[1].Contains(",Denied,True,True,False"), "inaccessible root is not a blank CSV");
    }
}
