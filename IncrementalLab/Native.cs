using System.Text;
using Masaha.Core;
using Microsoft.Win32.SafeHandles;
using static Masaha.Core.WindowsNative;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Masaha.IncrementalLab;

internal sealed class TestScope
{
    private TestScope(string path) => Root = path;
    internal string Root { get; }

    internal static string LocalDirectory()
    {
        var cwd = new DirectoryInfo(Environment.CurrentDirectory);
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess || cwd.FullName.StartsWith(@"\\"))
            throw new Rebuild("platform");
        var drive = new DriveInfo(cwd.Root.FullName);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS" || drive.AvailableFreeSpace < 128 * 1048576L)
            throw new Rebuild("environment");
        for (var p = cwd; p != null; p = p.Parent)
            if (!p.Exists || !Native.Ordinary(p.Attributes, true)) throw new Rebuild("unsafe-path");
        return cwd.FullName;
    }

    internal static TestScope GuestSample()
    {
        if(Environment.UserName!="WDAGUtilityAccount" || LocalDirectory()!=@"C:\DiskaveroTrial")
            throw new Rebuild("guest-only");
        var disk=new DriveInfo("T");
        if(disk.VolumeLabel!="DVLAB051" || disk.DriveFormat!="NTFS" ||
            disk.TotalSize is <100L*1048576 or >128L*1048576 || disk.AvailableFreeSpace<64L*1048576 ||
            Path.Exists(@"T:\DiskaveroFixture"))throw new Rebuild("guest-volume");
        string root=@"T:\DiskaveroFixture\masaha-usn-"+Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(root);
        return new TestScope(root);
    }

    internal static TestScope Create()
    {
        string root = Path.Combine(LocalDirectory(), "masaha-usn-" + Guid.NewGuid().ToString("N"));
        if (Path.Exists(root)) throw new Rebuild("existing-scope");
        Directory.CreateDirectory(root);
        return new TestScope(root);
    }
}

internal sealed record Row(string Relative, ulong Id, ulong Parent, FileAttributes Flags,
    long Written, long Changed, long Size, long Allocation)
{
    internal ulong Slot => Id & 0x0000_FFFF_FFFF_FFFFUL;
    internal string Name => Path.GetFileName(Relative);
    internal bool Directory => (Flags & FileAttributes.Directory) != 0;

    internal Observation Observe(string root, ulong volume) => new(Path.Join(root, Relative), Directory,
        Directory ? null : Size, Directory ? null : Allocation, Directory ? null : new FileKey(volume, Id, 0),
        Directory ? 0u : 1u, Written > 0 ? DateTime.FromFileTimeUtc(Written) : null, Issue.None, Flags);
}

internal sealed record IndexData(JournalState State, ulong RootId, long RootChanged, Row[] Rows);

internal static partial class Native
{
    private const int Limit = 8192;
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);
    internal static bool ValidName(string name) => name.Length is > 0 and <= 255 &&
        name is not ("." or "..") && name.AsSpan().IndexOfAny("\\/:\0*?<>\"|") < 0;

    internal static bool Ordinary(FileAttributes flags, bool folder)
    {
        const FileAttributes unsupported = FileAttributes.SparseFile | FileAttributes.Compressed |
            FileAttributes.Encrypted | FileAttributes.Offline | FileAttributes.ReparsePoint | (FileAttributes)0x440000;
        return (flags & unsupported) == 0 && ((flags & FileAttributes.Directory) != 0) == folder;
    }

    private static void Expect(bool ok, string reason)
    {
        if (!ok) throw new Rebuild(reason);
    }

    private static T Info<T>(SafeFileHandle h, int kind) where T : unmanaged
    {
        Expect(Query(h, kind, out T value) == Issue.None, "metadata-denied");
        return value;
    }

    private static Basic ReadBasic(SafeFileHandle h, bool folder)
    {
        var b = Info<Basic>(h, 0);
        Expect(Ordinary(b.Flags, folder) && b.Changed > 0 && b.Written is > 0 and <= 2650467743999999999L,
            "special-or-invalid");
        return b;
    }

    private static Id ReadId(SafeFileHandle h)
    {
        var id = Info<Id>(h, 18);
        Expect(id.Low != 0 && id.High == 0 && id.Volume != 0, "unsupported-identity");
        return id;
    }

    private static SafeFileHandle Open(SafeFileHandle parent, string name, bool folder)
    {
        Expect(OpenChild(parent, name, folder, out var child) == Issue.None, "open-denied");
        return child;
    }

    private static SafeFileHandle Anchor(TestScope scope)
    {
        string root = scope.Root;
        Expect(OpenVolumeRoot(root[..3], out var handle) == Issue.None, "root-denied");
        try
        {
            ulong volume = ReadId(handle).Volume;
            foreach (string part in root[3..].Split('\\'))
            {
                Expect(ValidName(part), "unsafe-segment");
                var named = List(handle, part).FirstOrDefault();
                Expect(named != null && named.Name.Equals(part, StringComparison.OrdinalIgnoreCase) &&
                    Ordinary(named.Flags, true), "ancestor-unsupported");
                var child = Open(handle, part, true);
                handle.Dispose();
                handle = child;
                ReadBasic(handle, true);
                var id = ReadId(handle);
                Expect(id.Volume == volume && id.Low == named!.Id, "ancestor-changed");
            }
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private sealed record Entry(string Name, ulong Id, FileAttributes Flags, long Size, long Written, long Changed);

    private static IEnumerable<Entry> List(SafeFileHandle directory, string? exact = null)
    {
        var buffer = new byte[16 * 1024];
        bool first = true, extended = true;
        do
        {
            Expect(Fetch(directory, buffer, exact, ref extended, first, out int bytes) == Issue.None &&
                extended, "extended-enumeration");
            if (bytes == 0) yield break;
            first = false;
            int offset = 0;
            while (true)
            {
                var entry = Parse(buffer.AsSpan(offset, bytes - offset), out int step);
                if (entry.Name is not ("." or ".."))
                {
                    Expect(ValidName(entry.Name), "unsafe-name");
                    yield return entry;
                }
                if (step == 0) break;
                offset += step;
            }
        } while (exact == null);
    }

    private static Entry Parse(ReadOnlySpan<byte> row, out int step)
    {
        Expect(row.Length >= 88, "short-row");
        step = ReadInt32LittleEndian(row);
        int bytes = ReadInt32LittleEndian(row[60..]);
        Expect(bytes is > 0 and <= 510 && (bytes & 1) == 0 && bytes <= row.Length - 88 &&
            (step == 0 || (step >= 88 + bytes && (step & 7) == 0 && step <= row.Length - 88)), "row-layout");
        Expect(ReadUInt64LittleEndian(row[80..]) == 0 && ReadUInt32LittleEndian(row[68..]) == 0, "special-row");
        string name = Utf16.GetString(row.Slice(88, bytes));
        return new Entry(name, ReadUInt64LittleEndian(row[72..]), (FileAttributes)ReadUInt32LittleEndian(row[56..]),
            ReadInt64LittleEndian(row[40..]), ReadInt64LittleEndian(row[24..]), ReadInt64LittleEndian(row[32..]));
    }

    internal static (ulong Volume, ulong File) Identity(TestScope scope)
    {
        using var root = Anchor(scope);
        var id = ReadId(root);
        return (id.Volume, id.Low);
    }

    internal static IndexData Read(TestScope scope, JournalState state, IndexData? previous,
        Changes changes, CancellationToken token, out int reopened, int auditWorkers=1,Action? beforeAuditBatch=null)
    {
        using var root = Anchor(scope);
        var identity = ReadId(root);
        Expect(state.Volume == identity.Volume, "different-volume");
        Expect(previous == null || previous.RootId == identity.Low, "different-root");
        var cached = previous?.Rows.ToDictionary(r => r.Id);
        var rows = new List<Row>();
        var slots = new HashSet<ulong> { identity.Low & 0x0000_FFFF_FFFF_FFFFUL };
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int rechecks = 0, chars = 0;
        var stamp = ReadBasic(root, true);
        Walk(root, "", identity.Low, stamp, 0);
        reopened = rechecks;
        return new IndexData(state, identity.Low, stamp.Changed, rows.ToArray());

        void Walk(SafeFileHandle directory, string parent, ulong parentId, Basic start, int depth)
        {
            Expect(depth <= 64, "depth-limit");
            string expected=parent.Length==0?scope.Root:Path.Join(scope.Root,parent);
            Expect(CheckLocation(directory,expected)==Issue.None,"directory-location");
            List<(Entry Entry,string Relative,int Position)>? batch =
                previous==null && auditWorkers is >1 and <=4 ? new() : null;
            foreach (var child in List(directory))
            {
                token.ThrowIfCancellationRequested();
                string rel = Path.Join(parent, child.Name);
                chars += rel.Length;
                Expect(rows.Count < Limit && chars <= 1_048_576 && rel.Length <= 32000, "inventory-limit");
                Expect(child.Id != 0 && slots.Add(child.Id & 0x0000_FFFF_FFFF_FFFFUL), "duplicate-or-hardlink");
                Expect(names.Add(rel), "name-collision");
                bool folder = (child.Flags & FileAttributes.Directory) != 0;
                Expect(Ordinary(child.Flags, folder), "special-entry");
                if (folder)
                {
                    using var subdirectory = Open(directory, child.Name, true);
                    var current = ReadId(subdirectory);
                    Expect(current.Low == child.Id && current.Volume == state.Volume, "directory-replaced");
                    var b = ReadBasic(subdirectory, true);
                    rows.Add(new Row(rel, child.Id, parentId, b.Flags, b.Written, b.Changed, 0, 0));
                    Walk(subdirectory, rel, child.Id, b, depth+1);
                    continue;
                }
                if (cached != null && cached.TryGetValue(child.Id, out var saved) && !changes.Dirty(child.Id))
                {
                    Expect(!saved.Directory && saved.Relative == rel && saved.Parent == parentId &&
                        saved.Written == child.Written && saved.Changed == child.Changed && saved.Size == child.Size &&
                        saved.Flags == child.Flags, "unreported-change");
                    rows.Add(saved);
                    continue;
                }
                rechecks++;
                if (batch != null)
                {
                    batch.Add((child,rel,rows.Count));
                    rows.Add(null!); // private placeholder, never visible outside a completed walk
                    continue;
                }
                rows.Add(Inspect(child,rel));
            }
            if(batch is { Count: >0 })
            {
                // Workers use only the current pinned directory; publish in enumeration order.
                beforeAuditBatch?.Invoke();
                Expect(CheckLocation(directory,expected)==Issue.None,"audit-location");
                var verified = new Row[batch.Count];
                try
                {
                    Parallel.For(0,batch.Count,new ParallelOptions {
                        MaxDegreeOfParallelism=auditWorkers, CancellationToken=token
                    },i=>verified[i]=Inspect(batch[i].Entry,batch[i].Relative));
                }
                catch(AggregateException ex)
                {
                    token.ThrowIfCancellationRequested();
                    if(ex.Flatten().InnerExceptions.All(e=>e is Rebuild or IOException or UnauthorizedAccessException))
                        throw new Rebuild("audit-unavailable");
                    throw;
                }
                Expect(CheckLocation(directory,expected)==Issue.None,"audit-location");
                for(int i=0;i<batch.Count;i++)rows[batch[i].Position]=verified[i];
            }
            Row Inspect(Entry child,string rel)
            {
                token.ThrowIfCancellationRequested();
                using var file = Open(directory, child.Name, false);
                var before = ReadBasic(file, false);
                var values = Info<Standard>(file, 1);
                var id = ReadId(file);
                var after = ReadBasic(file, false);
                Expect(values.Links == 1, "hard-link");
                Expect(id.Volume == state.Volume && id.Low == child.Id && values.Directory == 0 &&
                    values.DeletePending == 0 && values.EndOfFile >= 0 && values.AllocationSize >= 0 &&
                    before.Flags == after.Flags && before.Written == after.Written && before.Changed == after.Changed &&
                    child.Flags == after.Flags && child.Size == values.EndOfFile && child.Written == after.Written &&
                    child.Changed == after.Changed, "file-unstable");
                return new Row(rel, id.Low, parentId, after.Flags, after.Written, after.Changed,
                    values.EndOfFile, values.AllocationSize);
            }
            Expect(CheckLocation(directory,expected)==Issue.None,"directory-location");
            var end = ReadBasic(directory, true);
            Expect(start.Changed == end.Changed && start.Written == end.Written && start.Flags == end.Flags,
                "directory-unstable");
        }
    }
}
