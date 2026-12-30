using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Masaha.Core;

namespace Masaha.Checks;

internal static partial class Program
{
    private static string runRoot = "";
    private static readonly Scanner Scanner = new();

    private sealed class CheckFailed(string assertion) : Exception(assertion);

    private static void Verify(bool condition, string assertion)
    {
        if (!condition) throw new CheckFailed(assertion);
    }

    private static string Folder(string name) => Directory.CreateDirectory(Path.Combine(runRoot, name)).FullName;

    private static string Put(string folder, string name, int length)
    {
        string path = Path.Combine(folder, name);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        stream.Write(bytes);
        stream.Flush(true);
        return path;
    }

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        bool measured=args is ["million"];
        using var lease=measured?Diskavero.Qualification.Budget.Acquire():null;
        if(measured && lease==null)return 4;
        var cases = new Dictionary<string, Action>
        {
            ["plain"] = OrdinaryFiles,
            ["links"] = HardLinks,
            ["sparse"] = () => Special(true),
            ["compression"] = () => Special(false),
            ["ads"] = AlternateData,
            ["junction"] = Junction,
            ["long"] = LongPath,
            ["change"] = LiveChange,
            ["classification"] = Classification,
            ["unavailable"] = Unavailable,
            ["identity"] = Identity,
            ["conflict"] = IdentityConflict,
            ["overflow"] = Numeric,
            ["filters"] = Filters,
            ["reports"] = Reports,
            ["streaming"] = StreamingReport,
            ["failure"] = ReportFailure,
            ["cancel"] = Cancellation,
            ["resources"] = Resources,
            ["scopeMoves"] = ScopeTest.Run,
            ["accounting"] = DiskoraAccounting,
            ["envelopes"] = EngineRouting,
            ["measurementDelta"] = ReconcileDelta,
            ["identityExport"] = ExportIdentity,
            ["segments"]=Segments, ["bufferedMove"]=BufferedMove, ["lateKey"]=LateKey, ["unknownTotals"]=UnknownTotals,
            ["million"] = Million
        };
        var chosen = args.Length == 0 ? cases.Keys.Where(k => k != "million").ToArray() : args;
        if (chosen.Any(test => !cases.ContainsKey(test)) || chosen.Distinct().Count() != chosen.Length)
        {
            Console.WriteLine("Expected distinct test IDs: " + string.Join(", ", cases.Keys));
            return 2;
        }
        var cwd = new DirectoryInfo(Environment.CurrentDirectory);
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess ||
            cwd.FullName.StartsWith(@"\\") || new DriveInfo(cwd.Root.FullName).DriveType != DriveType.Fixed ||
            new DriveInfo(cwd.Root.FullName).DriveFormat != "NTFS")
        {
            Console.WriteLine("Requires x64 Windows and a local, fixed NTFS working directory.");
            return 2;
        }
        for (DirectoryInfo? parent = cwd; parent != null; parent = parent.Parent)
        {
            if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                Console.WriteLine("Refusing a reparse ancestor.");
                return 2;
            }
        }
        string run = "masaha-checks-" + Guid.NewGuid().ToString("N");
        runRoot = Path.Combine(cwd.FullName, run);
        if (Directory.Exists(runRoot) || File.Exists(runRoot)) return 2;
        Directory.CreateDirectory(runRoot);
        Console.WriteLine($"run={run} utc={DateTime.UtcNow:O} system={Environment.OSVersion.Version} runtime={Environment.Version} logicalCpus={Environment.ProcessorCount}");
        Console.WriteLine($"coreSha256={Digest(typeof(Scanner).Assembly.Location)} checksSha256={Digest(typeof(Program).Assembly.Location)}");
        int failed = 0;
        foreach (string name in chosen)
        {
            try
            {
                var time = Stopwatch.StartNew();
                if(name=="resources" && chosen.Length>1) IsolatedResources();
                else cases[name]();
                Console.WriteLine($"PASS {name} caseMs={time.Elapsed.TotalMilliseconds:F2}");
            }
            catch (Exception error)
            {
                failed++;
                // Do not echo paths from framework or OS diagnostics.
                string context = error switch
                {
                    CheckFailed => error.Message,
                    Win32Exception win => $"win32={win.NativeErrorCode}",
                    _ => $"HRESULT={error.HResult:X8}"
                };
                Console.WriteLine($"FAIL {name} {error.GetType().Name} {context}");
            }
        }
        Console.WriteLine($"passed={chosen.Length - failed} failed={failed} selected={chosen.Length}");
        return failed == 0 ? 0 : 1;
    }

    // A disposed timeout from a previous case can initialize the runtime's
    // timer/worker handles during the measurement window. Run the exact same
    // resource gate in a fresh process. Never mask a non-zero child exit.
    private static void IsolatedResources()
    {
        string host=Environment.ProcessPath ?? throw new CheckFailed("Missing runtime host");
        var start=new ProcessStartInfo(host)
        {
            WorkingDirectory=Environment.CurrentDirectory,
            UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true
        };
        if(Path.GetFileNameWithoutExtension(host).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("resources");
        using var child=Process.Start(start) ?? throw new CheckFailed("Resource worker not started");
        string evidence=child.StandardOutput.ReadToEnd();
        child.WaitForExit();
        // Keep nested lines distinct from the parent suite's case inventory.
        foreach(string line in evidence.Split('\n',StringSplitOptions.RemoveEmptyEntries))
            Console.WriteLine("  worker "+line.TrimEnd());
        Verify(child.ExitCode==0 && evidence.Contains("PASS resources caseMs=") &&
            evidence.Contains("passed=1 failed=0 selected=1") &&
            evidence.Contains("coreSha256="+Digest(typeof(Scanner).Assembly.Location)) &&
            evidence.Contains("checksSha256="+Digest(typeof(Program).Assembly.Location)),
            "isolated resources exit, assertion and binary identity");
    }

    private static void OrdinaryFiles()
    {
        string root = Folder("baseline");
        string[] files = [Put(root, "empty", 0), Put(root, "نص.txt", 3), Put(root, "blocks.bin", 8193)];
        string[] hashes = files.Select(Digest).ToArray();
        long[] expected = files.Select(Fixtures.OrdinaryAllocation).ToArray();
        var result = Scanner.Scan(root);
        Console.WriteLine($"  logical={result.Root.Logical} allocated={result.Root.Allocated} parentOracle={string.Join(',', expected)} counted={result.Root.Counted}");
        Verify(result.Files == 3 && result.Folders == 0 && !result.Root.Partial && result.Issues == 0, "complete sample");
        Verify(result.Root.Logical == 8196 && result.Root.Counted == expected.Sum() && result.Root.Allocated == expected.Sum(), "independent totals");
        Verify(!result.WholeVolume && result.Difference == null && result.VolumeUsed is > 0 && result.Format == "NTFS", "volume membership");
        for (int i = 0; i < files.Length; i++)
        {
            var file = result.Nodes.Single(n => n.Path == files[i]);
            Verify(file.Logical == new FileInfo(files[i]).Length && file.Allocated == expected[i], "individual sizes");
            Verify(file.Counted == expected[i] && hashes[i] == Digest(files[i]), "stable bytes");
        }
        var empty = Scanner.Scan(Folder("empty-folder"));
        Verify(empty.Root.Logical == 0 && empty.Root.Counted == 0 && !empty.Root.Partial, "measured empty folder");
        var absent = Scanner.Scan(Path.Combine(runRoot, "never-created"));
        Verify(absent.Root.Partial && absent.Issues > 0 && absent.Root.Logical == null && absent.Root.Counted == null, "missing folder");
    }

    private static void HardLinks()
    {
        string root = Folder("hardlinks");
        string small = Put(root, "ثلاثة", 3), file = Put(root, "large", 8193);
        Put(root, "zero", 0);
        long expected = Fixtures.OrdinaryAllocation(small) + Fixtures.OrdinaryAllocation(file);
        var before = Digest(file);
        Fixtures.Link(Path.Combine(runRoot, "outside"), file);
        var one = Scanner.Scan(root);
        Verify(one.Files == 3 && one.Root.Logical == 8196 && one.Root.Counted == expected &&
            one.Aliases == 0 && one.Nodes.Single(n => n.Path == file).Links == 2, "outside link");
        var nested = Directory.CreateDirectory(Path.Combine(root, "nested")).FullName;
        Fixtures.Link(Path.Combine(nested, "alias"), file);
        var two = Scanner.Scan(root);
        Console.WriteLine($"  logical={two.Root.Logical} allocated={two.Root.Allocated} counted={two.Root.Counted} aliases={two.Aliases}");
        Verify(!two.Root.Partial && two.Root.Logical == 16389 && two.Root.Counted == expected, "hardlink attribution");
        Verify(two.Root.Allocated == expected + Fixtures.OrdinaryAllocation(file) && two.Aliases == 1, "raw and counted");
        var alias = two.Nodes.Single(n => n.Alias);
        Verify(alias.Counted == 0 && alias.Owner?.Counted == alias.Allocated && alias.Owner!.Id < alias.Id &&
               alias.Links == 3 && before == Digest(file), "first observed owner");
        Verify(two.Root.Children.Sum(n => n.Counted) == two.Root.Counted, "folder conservation");
        var within = Scanner.Scan(nested);
        Verify(within.Files == 1 && within.Root.Counted == alias.Allocated && within.Aliases == 0, "attribution resets per scan");
    }

    private static void Special(bool sparse)
    {
        string folder = Folder(sparse ? "sparse" : "compressed");
        string path = Path.Combine(folder, "single.bin");
        Fixtures.SpecialFile(path, sparse);
        long expected = Fixtures.SpecialAllocation(path);
        long length = sparse ? 8 * 1024 * 1024 : 512 * 1024;
        var hash = Digest(path);
        var result = Scanner.Scan(folder);
        Console.WriteLine($"  logical={result.Root.Logical} reported={result.Root.Allocated} specialOracle={expected}");
        Verify(File.GetAttributes(path).HasFlag(sparse ? FileAttributes.SparseFile : FileAttributes.Compressed), "fixture flags");
        Verify(expected > 0 && expected < length && result.Root.Logical == length, "fixture saves space");
        Verify(!result.Root.Partial && result.Root.Allocated == expected && result.Root.Counted == expected && hash == Digest(path), "sparse/compressed allocation");
    }

    private static void AlternateData()
    {
        string root = Folder("alternate");
        string file = Put(root, "main", 12345);
        string ads = Put(root, "main:extra", 65536);
        var before = Digest(ads);
        var result = Scanner.Scan(root);
        Verify(result.Files == 1 && result.Root.Logical == 12345 && result.Root.Counted == Fixtures.OrdinaryAllocation(file), "default stream only");
        Verify(Digest(ads) == before && new FileInfo(file).Length == 12345, "ADS intact");
    }

    private static void Junction()
    {
        string root = Folder("junction");
        Put(root, "safe", 3);
        string sibling = Folder("target");
        var child = Directory.CreateDirectory(Path.Combine(sibling, "child")).FullName;
        Put(child, "sentinel", 100);
        string gate = Path.Combine(root, "gate");
        Fixtures.Junction(gate, sibling);
        Fixtures.Junction(Path.Combine(root, "loop"), root);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var result = Scanner.Scan(root, deadline.Token);
        Verify(!result.Cancelled && result.Root.Partial && result.Files == 1 && result.Root.Logical == 3, "junction containment");
        Verify(result.Nodes.Count(n => n.Issue == Issue.Mount) == 2, "mount classification");
        foreach (string explicitRoot in new[] { gate, Path.Combine(gate, "child") })
        {
            var fenced = Scanner.Scan(explicitRoot, deadline.Token);
            Verify(!fenced.Cancelled && fenced.Files == 0 && fenced.Root.Partial && fenced.Issues > 0, "reparse root or ancestor");
        }
        bool refused = false;
        try { Report.Write(Path.Combine(gate, "child", "redirected.json"), result, true, true); }
        catch (IOException) { refused = true; }
        Verify(refused && !File.Exists(Path.Combine(child, "redirected.json")), "reject export via junction ancestor before writing");
    }

    private static void LongPath()
    {
        string root = Folder("long");
        string deep = root;
        while (deep.Length < 310) deep = Path.Combine(deep, new string('س', 55));
        Directory.CreateDirectory(deep);
        var path = Put(deep, "ملف طويل.dat", 99);
        var result = Scanner.Scan(root);
        Verify(path.Length > 300 && !result.Root.Partial && result.Root.Logical == 99 &&
            result.Nodes.Single(n => !n.IsDirectory).Path == path, "long Arabic path");
    }
}
