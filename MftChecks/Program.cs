using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Masaha.Core;
using Masaha.MftLab;
using static Masaha.MftChecks.Fixture;

namespace Masaha.MftChecks;

internal static partial class Program
{
    private static readonly string Scope = MftSource.Root;
    private static void Expect(bool valid, string rule)
    {
        if (!valid) throw new InvalidDataException(rule);
    }

    private static Snapshot Run(params Frame[] frames) =>
        new Scanner(new MftSource(frames, Volume, Root)).Scan(Scope);

    private static void Block(string why, Issue expected, params Frame[] frames)
    {
        var snapshot = Run(frames);
        Expect(snapshot.Files == 0 && snapshot.Folders == 0 && snapshot.Root.Partial &&
            snapshot.Root.Logical == null && snapshot.Root.Allocated == null && snapshot.Root.Counted == null &&
            snapshot.Root.Issue == expected && snapshot.Issues == 1, $"{why} expected {expected}, got {snapshot.Root.Issue}");
    }

    // No byte decoder, MFT field references, directory calls or file opens in this oracle.
    private sealed class Reference : ISource
    {
        public IEnumerable<Observation> Read(string root, CancellationToken token)
        {
            string folder = Path.Join(root, "مجلد");
            yield return new Observation(Path.Join(root, "blocks.bin"), false, 8193, 12288, new(1, 11, 0), 2);
            yield return new Observation(Path.Join(root, "فارغ"), false, 0, 0, new(1, 12, 0), 1);
            yield return new Observation(Path.Join(root, "نص.txt"), false, 3, 8, new(1, 13, 0), 1);
            yield return new Observation(folder, true);
            yield return new Observation(Path.Join(folder, "رابط.bin"), false, 8193, 12288, new(1, 11, 0), 2);
        }
    }

    private static string Hash(Frame[] frames)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var frame in frames) hash.AppendData(frame.Bytes);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void Compare()
    {
        var batch = Sample();
        string digest = Hash(batch);
        var snapshot = Run(batch);
        Expect(snapshot is { Files: 4, Folders: 1, Issues: 0, Aliases: 1 } && !snapshot.Root.Partial,
            $"sample shape {snapshot.Root.Issue}");
        Expect(snapshot.Root is { Logical: 16389, Allocated: 24584, Counted: 12296 }, "absolute byte checks");
        var reference = new Scanner(new Reference()).Scan(Scope);
        foreach (var expected in reference.Nodes)
        {
            var actual = snapshot.Nodes.Single(n => n.Path == expected.Path);
            Expect(actual.Logical == expected.Logical && actual.Allocated == expected.Allocated &&
                actual.Counted == expected.Counted && actual.Alias == expected.Alias &&
                actual.Links == expected.Links && actual.Owner?.Path == expected.Owner?.Path, "independent projection");
        }
        var observations = new MftSource(batch, Volume, Root).Read(Scope, default).ToList();
        var file = observations.Single(n => n.Path.EndsWith("blocks.bin", StringComparison.Ordinal));
        Expect(file.Key == new FileKey(Volume, Id(55), 0) && file.ModifiedUtc == DateTime.UnixEpoch &&
            observations.Count(n => n.Key == file.Key) == 2, "identity and timestamp");
        Expect(Hash(batch) == digest, "input mutation");
        var reverse = Run([.. batch.Reverse()]);
        Expect(reverse.Root.Counted == 12296 && !reverse.Root.Partial, "parent and extension input order");
        Console.WriteLine($"sampleSha256={digest} logical={snapshot.Root.Logical} allocated={snapshot.Root.Allocated} counted={snapshot.Root.Counted}");
    }

    private static void Sizes()
    {
        var sparse = Make(28, [Info(FileAttributes.SparseFile), Name("sparse"),
            Chain(2, 0, 2047, 8388608, 8388608, [0x02, 0xf0, 7, 0x11, 16, 53, 0], 0x8000, 65536)]);
        var compressed = Make(29, [Info(FileAttributes.Compressed), Name("compressed"),
            Chain(2, 0, 127, 524288, 524288, [0x11, 8, 80, 0x01, 120, 0], 1, 32768)]);
        var holes = Make(30, [Info(FileAttributes.SparseFile), Name("all-holes"),
            Chain(2, 0, 15, 65536, 65536, [1, 16, 0], 0x8000, 0)]);
        var ads = Make(31, [Info(), Name("plain"), Resident(0x80, 2, new byte[7]),
            Resident(0x80, 3, new byte[99], "alternate")]);
        var fragments = Make(32, [Info(), Name("reverse-delta"),
            Chain(2, 0, 1, 8192, 5000, [0x11, 1, 60, 0x11, 1, 0xf6, 0])]);
        var result = Run(sparse, compressed, holes, ads, fragments);
        Expect(result.Files == 5 && !result.Root.Partial &&
            result.Root.Logical == 8388608 + 524288 + 65536 + 7 + 5000 &&
            result.Root.Counted == 65536 + 32768 + 8 + 8192, "sparse/compressed/ADS/negative delta");
        Expect(result.Nodes.Single(n => n.Name == "all-holes").Counted == 0, "real zero");
        Console.WriteLine($"special logical={result.Root.Logical} counted={result.Root.Counted}");
    }

    private static void Names()
    {
        string parent = new('س', 190), name = new string('ب', 191) + ".bin";
        var longRow = Make(24, [Info(), Name(name, Id(33)), Name("LONGNA~1.BIN", Id(33), 2, 2),
            Resident(0x80, 3, new byte[8])]);
        var deleted = Make(35, [Name("removed")], deleted: true);
        var scan = Run(longRow, deleted, Dir(33, parent));
        Expect(!scan.Root.Partial && scan.Files == 1 && scan.Folders == 1 && scan.Root.Counted == 8 &&
            scan.Nodes.Single(n => !n.IsDirectory).Path == Path.Join(Scope, parent, name), "USA name repair, DOS alias, deleted");
        var onlyDeleted = Run(deleted);
        Expect(!onlyDeleted.Root.Partial && onlyDeleted.Files == 0 && onlyDeleted.Root.Counted == 0,
            "deleted entries are not a read failure");
        Block("missing long counterpart", Issue.Conflict, Make(44, [Info(), Name("FILE~1", Root, 1, 2),
            Resident(0x80, 2, [])]));
        Block("multiple DOS aliases", Issue.Unsupported, Make(44, [Info(), Name("long-name"),
            Name("LONGNA~1", Root, 2, 2), Name("LONGNA~2", Root, 3, 2), Resident(0x80, 4, [])]));
        Block("DOS and visible name collide", Issue.Conflict, longRow, Dir(33, parent),
            Small(45, "longna~1.bin", 2, Id(33)));
        Block("ambiguous DOS counterpart", Issue.Conflict, Make(44, [Info(), Name("long-name"),
            Name("long-name-two", Root, 2), Name("LONGNA~1", Root, 3, 2), Resident(0x80, 4, [])], 2));
        Block("escape", Issue.Unsupported, Small(49, ".."));
        Block("slash", Issue.Unsupported, Small(49, @"a\b"));
        Block("stream name masquerading as leaf", Issue.Unsupported, Small(49, "a:b"));
    }

    private static void Points()
    {
        var result = Run(Special(44, "link", 0, 0xa000000c), Special(45, "mount", 0, 0xa0000003),
            Special(46, "cloud", FileAttributes.Offline, 0x9000b01a), Special(47, "other", 0, 0x80000023));
        Expect(result.Files == 4 && result.Issues == 4 && result.Root.Partial &&
            result.Root.Logical == 7 && result.Root.Counted == null &&
            result.Nodes.Skip(1).Select(x => x.Issue).SequenceEqual([Issue.Link, Issue.Mount, Issue.Cloud, Issue.Reparse]),
            "no followed target, cloud logical only");
        var flags = Make(50, [Info((FileAttributes)0x400000), Name("recall"), Resident(0x80, 2, new byte[5])]);
        var offline = Run(flags);
        Expect(offline.Root.Logical == 5 && offline.Root.Counted == null && offline.Nodes[1].Issue == Issue.Cloud,
            "data recall flag");
        var gated = Make(60, [Info(FileAttributes.Offline), Name("cloud-parent")], folder: true);
        Block("no descendants through a placeholder", Issue.Conflict, gated, Small(61, "secret", 3, Id(60)));
    }

    private static void Corruption()
    {
        foreach (var offset in new[] { 0, 4, 6, 20, 24, 28, 60, 64, 72, 76, 510, 1022 })
        {
            var damaged = Small(33, "damaged");
            damaged.Bytes[offset] ^= 0x7f;
            Block($"damaged at {offset}", Issue.Conflict, Small(32, "before"), damaged);
        }
        var row = Small(30, "short");
        Block("truncated", Issue.Conflict, row with { Bytes = row.Bytes[..1023] });
        Block("oversized", Issue.Conflict, row with { Bytes = new byte[1025] });
        Block("empty batch", Issue.Unsupported, []);
        Block("record limit", Issue.Unsupported, new Frame[MftSource.MaxRecords + 1]);
        Block("no primary data", Issue.Unsupported, Make(71, [Info(), Name("missing")]));
        Block("other attribute", Issue.Unsupported, Make(71, [Info(), Name("other"), Resident(0x70, 2, [])]));
        Block("duplicate resident data", Issue.Conflict, Make(71, [Info(), Name("many"),
            Resident(0x80, 2, []), Resident(0x80, 3, [])]));
        var invalidUtf = Name("x");
        Word(invalidUtf, 90, 0xd800);
        Block("utf16", Issue.Conflict, Make(72, [Info(), invalidUtf, Resident(0x80, 2, [])]));
        var last = Small(33, "no-end");
        Dword(last.Bytes, (int)BitConverter.ToUInt32(last.Bytes, 24) - 8, 0x80);
        Block("missing terminator", Issue.Conflict, last);
    }

    private static void Relationships()
    {
        var pair = Sample();
        Block("extension absent", Issue.Conflict, pair[1], pair[^1]);
        Block("base absent", Issue.Changed, pair[0]);
        Block("stale parent", Issue.Changed, Small(55, "old", 3, Id(40, 8)), Dir(40, "new"));
        Block("cycle", Issue.Conflict, Dir(40, "a", Id(41)), Dir(41, "b", Id(40)));
        Block("file as parent", Issue.Conflict, Small(44, "file"), Small(45, "child", 1, Id(44)));
        Block("duplicate path", Issue.Conflict, Small(66, "file"), Small(67, "FiLe"));
        Block("link count", Issue.Conflict, Make(48, [Info(), Name("file"), Resident(0x80, 2, [])], 2));
        var malformed = Sample();
        Word(malformed[1].Bytes, 56 + 96 + 24 + 4, 0);
        Block("zero attribute list entry length", Issue.Conflict, malformed);
        var wrong = Sample();
        Qword(wrong[1].Bytes, 56 + 96 + 24 + 2 * 32 + 16, Id(61, 4));
        Block("old extension generation", Issue.Conflict, wrong);
        var stale = Small(42, "stale");
        Block("changed observation", Issue.Changed, stale with { VerifiedLsn = Stamp + 1 });
        Block("wrong slot", Issue.Changed, stale with { Ordinal = 32 });
        Block("reuse", Issue.Changed, stale, Make(42, [Info(), Name("new"), Resident(0x80, 2, [])], generation: 10));
    }

    private static void Runs()
    {
        Frame Ordinary(byte[] runs) => Make(42, [Info(), Name("data"), Chain(2, 0, 1, 8192, 6000, runs)]);
        Block("length", Issue.Conflict, Ordinary([0x11, 1, 2, 0]));
        Block("zero run", Issue.Conflict, Ordinary([0x11, 0, 2, 0]));
        Block("hollow ordinary", Issue.Conflict, Ordinary([1, 2, 0]));
        Block("impossible width", Issue.Conflict, Ordinary([0x91, 2, 3, 0]));
        Block("out of range", Issue.Conflict, Ordinary([0x11, 2, 0xff, 0]));
        Block("physical overlap", Issue.Conflict, Ordinary([0x11, 1, 3, 0x11, 1, 0, 0]));
        Block("missing stop", Issue.Conflict, Ordinary([0x61, 2, 3, 0, 0, 0, 0, 0]));
        Block("run overflows", Issue.Overflow, Ordinary([0x18, 0, 0, 0, 0, 0, 0, 0, 128, 5, 0]));
        Block("cluster conversion overflows", Issue.Overflow, Make(43, [Info(), Name("huge"),
            Chain(2, 0, (1UL << 51) - 1, 0, 0, [0x17, 0, 0, 0, 0, 0, 0, 8, 1, 0])]));
        Block("bad physical total", Issue.Conflict, Make(42, [Info(FileAttributes.SparseFile), Name("sparse"),
            Chain(2, 0, 15, 65536, 65536, [1, 16, 0], 0x8000, 4096)]));
        Block("length exceeds capacity", Issue.Conflict, Make(42, [Info(), Name("oversize"),
            Chain(2, 0, 0, 4096, 4097, [0x11, 1, 2, 0])]));
        Block("unsupported encryption", Issue.Unsupported, Make(42, [Info(), Name("encrypted"),
            Chain(2, 0, 0, 4096, 4096, [0x11, 1, 2, 0], 0x4000)]));
        Block("encrypted SI and resident stream", Issue.Unsupported, Make(42, [Info(FileAttributes.Encrypted),
            Name("encrypted-resident"), Resident(0x80, 2, new byte[3])]));
        var split = Sample();
        // Correct attribute-list reference, but both refer to a third VCN after a gap.
        Qword(split[1].Bytes, 56 + 96 + 24 + 4 * 32 + 8, 3);
        int at = 56 + Name("رابط.bin", Id(21), 0).Length;
        Qword(split[0].Bytes, at + 16, 3);
        Qword(split[0].Bytes, at + 24, 3);
        Block("discontinuous chain", Issue.Conflict, split);
    }

    private static void Cancel()
    {
        var scanner = new Scanner(new MftSource(Sample(), Volume, Root));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var aborted = scanner.Scan(Scope, cancel.Token);
        Expect(aborted.Cancelled && aborted.Root.Partial && aborted.Root.Counted == null, "pre-cancellation");
        bool observed = false;
        try { _ = new MftSource(Sample(), Volume, Root).Read(Scope, cancel.Token).ToArray(); }
        catch (OperationCanceledException) { observed = true; }
        Expect(observed, "provider cancellation");
        var clean = scanner.Scan(Scope);
        Expect(!clean.Cancelled && !clean.Root.Partial && clean.Root.Counted == 12296, "new generation");
        var wrong = scanner.Scan(Path.Join(Scope, "not-selected"));
        Expect(wrong.Root.Partial && wrong.Root.Issue == Issue.Unsupported && wrong.Files == 0, "no external scope");
    }

    private static void Bounds()
    {
        // Flip one byte at every position, including unused space. Some changes are
        // legitimate data. Require a bounded projection or one explicit batch failure.
        var batch = Sample();
        int rejected = 0, projected = 0;
        string hash = Hash(batch);
        foreach (Frame frame in batch)
        {
            for (int i = 0; i < frame.Bytes.Length; ++i)
            {
                frame.Bytes[i] ^= 0xff;
                var result = new MftSource(batch, Volume, Root).Read(Scope, default).ToList();
                frame.Bytes[i] ^= 0xff;
                if (result.Count == 1 && result[0].Path == Scope)
                {
                    Expect(result[0].Issue != Issue.None && result[0].Logical == null &&
                        result[0].Allocated == null, "rejection mutation");
                    ++rejected;
                }
                else
                {
                    Expect(result.Count <= 5 && result.All(o => o.Path.StartsWith(Scope + Path.DirectorySeparatorChar,
                        StringComparison.Ordinal) && o.Logical is not < 0 && o.Allocated is not < 0), "bounded mutation");
                    ++projected;
                }
            }
        }
        Expect(hash == Hash(batch) && rejected > 0 && projected > 0 && projected + rejected == 5120,
            "all mutation positions");
        Console.WriteLine($"positions={rejected + projected} rejected={rejected} projected={projected}");
    }

    private static void SplitRecord()
    {
        byte[] image=new byte[4096];
        var fixture=Small(81,"split").Bytes;
        fixture.AsSpan(0,512).CopyTo(image.AsSpan(6*512));
        fixture.AsSpan(512).CopyTo(image.AsSpan(2*512));
        (long,long)[] map=[(6,7),(2,3)];
        RecordMap.Verify(image,512,map,0,fixture);
        void Refuse((long,long)[] runs, int ordinal)
        {
            try {RecordMap.Verify(image,512,runs,ordinal,fixture);}
            catch(Reject){return;}
            throw new InvalidDataException("record window not isolated");
        }
        Refuse([(6,7)],0);
        Refuse([(6,7),(8,9)],0);
        Refuse(map,int.MaxValue);
        image[2*512+7]^=1;
        Refuse(map,0);
    }

    private static void Envelope()
    {
        static byte[] Packet(Frame frame)
        {
            var b=new byte[1036];
            Qword(b,0,Id(frame.Ordinal)); Dword(b,8,1024);
            frame.Bytes.CopyTo(b,12);
            return b;
        }
        var a=new Witness(new(Volume,Id(80),0),100,101,Stamp,Root,"probe",3,8);
        var bytes=Packet(Small(80,"probe"));
        Expect(RecordReply.Bind(a,a,bytes).Data.Single().Resident,"resident witness");
        var big=a with {Logical=8193,Allocation=12288};
        var chain=Packet(Make(80,[Info(),Name("probe"),Chain(2,0,2,12288,8193,[0x11,3,21,0])]));
        Expect(!RecordReply.Bind(big,big,chain).Data.Single().Resident,"nonresident witness");
        void Refuse(Witness left,Witness right,byte[] b)
        {
            try {RecordReply.Bind(left,right,b);}
            catch(Reject){return;}
            throw new InvalidDataException("unbound reply");
        }
        foreach(var other in new[]{a with {Change=102}, a with {Usn=107},a with {Lsn=Stamp+1},
            a with {Parent=Id(52)},a with {Leaf="other"},a with {Key=new(Volume,Id(80,10),0)},
            a with {Key=new(Volume,Id(80),1)},a with {Logical=4},a with {Allocation=0}})
        {
            Refuse(a,other,bytes);
            if(other.Change==a.Change && other.Usn==a.Usn)Refuse(other,other,bytes);
        }
        Refuse(big,big,Packet(Make(80,[Info(),Name("probe"),Chain(2,0,0,12288,8193,[0x11,1,21,0])])));
        Refuse(big,big,Packet(Make(80,[Info(),Name("probe"),Chain(2,0,2,12288,8193,[0x11,2,21,0x11,1,1,0])])));
        Refuse(big,big,Packet(Make(80,[Info(),Name("probe"),Chain(2,0,2,12288,8193,[0x11,3,21,0],0x8000,12288)])));
        Refuse(a,a,Packet(Small(79,"probe")));
        Refuse(a,a,bytes[..1035]);
        Refuse(a,a,[..bytes,0]);
        Refuse(a,a,Packet(Make(80,[Info(FileAttributes.Offline),Name("probe"),Resident(0x80,2,new byte[3])])));
        foreach(int offset in new[]{0,6,8,12,28,56,522,1034})
        {
            var copy=bytes.ToArray();copy[offset]^=1;
            Refuse(a,a,copy);
        }
    }

    private static void Timing()
    {
        var records = Enumerable.Range(0, 10000).Select(n => Small((uint)n + 100, $"fixture-{n:D5}")).ToArray();
        string hash = Hash(records);
        Console.WriteLine($"binaryFrames={records.Length} fixtureSha256={hash} imageBytes={1024 * records.Length}");
        var scanner = new Scanner(new MftSource(records, Volume, Root));
        var samples = new List<double>();
        for (int i = 0; i <= 5; ++i)
        {
            var watch = Stopwatch.StartNew();
            var snapshot = scanner.Scan(Scope);
            watch.Stop();
            Expect(snapshot is { Files: 10000, Folders: 0, Issues: 0 } &&
                snapshot.Root is { Logical: 30000, Counted: 80000 }, "timed totals");
            double elapsed = watch.Elapsed.TotalMilliseconds;
            Console.WriteLine($"iteration={i} warmup={i == 0} scanMs={elapsed:F3}");
            if (i > 0) samples.Add(elapsed);
        }
        Expect(Hash(records) == hash, "timed input unchanged");
        samples.Sort();
        Console.WriteLine($"memoryOnly medianMs={samples[2]:F3} minMs={samples[0]:F3} maxMs={samples[^1]:F3}");
    }

    public static int Main(string[] args)
    {
        using var lease=Diskavero.Qualification.Budget.Acquire();
        if(lease==null)return 4;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Console.WriteLine($"utc={DateTime.UtcNow:O} system={Environment.OSVersion.Version} runtime={Environment.Version} logicalCpus={Environment.ProcessorCount}");
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || !BitConverter.IsLittleEndian)
            return 2;
        Action[] cases;
        if (args.Length == 0)
            cases = [Compare, Sizes, Names, Points, Corruption, Relationships, Runs, Cancel, Bounds, Envelope, SplitRecord];
        else if (args.SequenceEqual(["--timing"])) cases = [Timing];
        else return 2;
        int failures = 0;
        foreach (var action in cases)
        {
            try { action(); Console.WriteLine($"PASS {action.Method.Name}"); }
            catch (Exception ex)
            {
                ++failures;
                Console.WriteLine($"FAIL {action.Method.Name} {ex.GetType().Name} {(ex is InvalidDataException ? ex.Message : "")}");
            }
        }
        Console.WriteLine($"passed={cases.Length - failures} failed={failures}");
        return failures == 0 ? 0 : 1;
    }
}
