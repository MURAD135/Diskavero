using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static Masaha.Core.WindowsNative;

namespace Masaha.Core;

/// <summary>Metadata only, anchored to open directories on one local volume.</summary>
public sealed class WindowsSource : ISource
{
    internal ScanDiagnostics Stats { get; } = new();
    private Issue OpenChild(SafeFileHandle parent,string name,bool directory,out SafeFileHandle child)
    {
        using var call=Stats.Time(directory?ScanDiagnostics.Kind.Folder:ScanDiagnostics.Kind.File);
        return WindowsNative.OpenChild(parent,name,directory,out child);
    }
    private Issue Query<T>(SafeFileHandle handle,int kind,out T result) where T:unmanaged
    {
        using var call=Stats.Time(ScanDiagnostics.Kind.Query);
        return WindowsNative.Query(handle,kind,out result);
    }
    internal WindowsSource Fresh()=>new(workers,capacity,window);
    private readonly int workers;
    public WindowsSource() : this(1) { }
    private readonly int capacity, window;
    internal WindowsSource(int workers,int capacity=256,int window=32)
    {
        if(workers is <1 or >32 || capacity is <8 or >1024 || window is <1 or >32) throw new ArgumentOutOfRangeException();
        this.workers=workers;
        this.capacity=capacity;
        this.window=window;
    }

    private const int FileBasicInfo = 0, FileStandardInfo = 1, FileCompressionInfo = 8, FileIdInfo = 18;

    internal static Issue Classify(FileAttributes attributes, uint tag)
    {
        const FileAttributes recall = (FileAttributes)(0x40000 | 0x400000);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            if (tag == 0xA000000C) return Issue.Link;
            if (tag == 0xA0000003) return Issue.Mount;
            if ((tag & ~0xF000u) == 0x9000001A || tag is 0x80000021 or 0x80000015) return Issue.Cloud;
        }
        if ((attributes & (FileAttributes.Offline | recall)) != 0) return Issue.Cloud;
        return (attributes & FileAttributes.ReparsePoint) != 0 ? Issue.Reparse : Issue.None;
    }

    private static DateTime? Utc(long value) =>
        value is > 0 and <= 2650467743999999999L ? DateTime.FromFileTimeUtc(value) : null;

    private readonly record struct Entry(string Name, FileAttributes Attributes, uint Tag,
        long Size, long AllocationHint, long Written, long Changed, ulong Low, ulong High)
    {
        public bool Directory => (Attributes & FileAttributes.Directory) != 0;
        public bool HasId => (Low | High) != 0;
        public bool Replaced(Id id) => HasId && (Low != id.Low || High != id.High);
    }

    // One bounded buffer per active directory, not one allocation per entry.
    private sealed class Cursor(ScanDiagnostics stats, SafeFileHandle handle, string path, Basic basic) : IDisposable
    {
        public readonly SafeFileHandle Handle = handle;
        public readonly string Path = path;
        public readonly long Stamp = basic.Changed;
        public readonly long Written = basic.Written;
        public readonly FileAttributes Flags = basic.Flags;
        private readonly byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
        private int offset, length;
        private bool first = true, extended = true;

        public Queue<Entry>? Ready;
        public Issue? Finished;
        public bool VerifyLocation;
        public Issue Location()
        {
            if(!VerifyLocation) return Issue.None;
            using var call=stats.Time(ScanDiagnostics.Kind.Location);
            return CheckLocation(Handle,Path);
        }
        public Siblings? Pending;
        public Entry? Ahead;
        private Issue terminal;
        private bool done;
        public void Prime()
        {
            terminal=Location();
            if(terminal!=Issue.None){done=true;return;}
            using var call=stats.Time(ScanDiagnostics.Kind.Directory);
            terminal=Fetch(Handle, buffer, null, ref extended, true, out length);
            done=terminal!=Issue.None || length==0;
            first=false;
        }

        public void Dispose()
        {
            Pending?.Dispose();
            Handle.Dispose();
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }

        private bool Stop(){done=true;terminal=Issue.Io;return false;}
        public bool Next(out Entry entry, out Issue error, string? exact = null)
        {
            if(Ahead is Entry saved){entry=saved;Ahead=null;error=Issue.None;return true;}
            if(Ready!=null && Ready.TryDequeue(out entry)){error=Issue.None;return true;}
            entry = default;
            if(done) {error=terminal;return false;}
            error = Issue.None;
            while (true)
            {
                if (offset == length)
                {
                    if(!first && VerifyLocation && (error=Location())!=Issue.None)
                    {
                        done=true;terminal=error;return false;
                    }
                    using var call=stats.Time(ScanDiagnostics.Kind.Directory);
                    error = Fetch(Handle, buffer, exact, ref extended, first, out length);
                    if (error != Issue.None || length == 0) { done=true;terminal=error;return false; }
                    first = false;
                    offset = 0;
                }

                // Both native layouts are checked against IO_STATUS_BLOCK.Information
                // before reading a name, file ID or offset (Windows SDK winbase.h).
                ReadOnlySpan<byte> row = buffer.AsSpan(offset, length - offset);
                int header = extended ? 88 : 68;
                error = Issue.Io;
                if (row.Length < header) return Stop();
                int next = BitConverter.ToInt32(row);
                int bytes = BitConverter.ToInt32(row[60..]);
                if (bytes is <= 0 or > 65534 || (bytes & 1) != 0 || bytes > row.Length - header) return Stop();
                if (next != 0 && ((next & 7) != 0 || next < header + bytes || next > row.Length - header)) return Stop();
                offset = next == 0 ? length : offset + next;
                string name = MemoryMarshal.Cast<byte, char>(row.Slice(header, bytes)).ToString();
                if (name is "." or "..") continue;
                if (!ValidLeaf(name)) return Stop();
                entry = new Entry(name, (FileAttributes)BitConverter.ToUInt32(row[56..]),
                    extended ? BitConverter.ToUInt32(row[68..]) : 0, BitConverter.ToInt64(row[40..]), BitConverter.ToInt64(row[48..]),
                    BitConverter.ToInt64(row[24..]), BitConverter.ToInt64(row[32..]), extended ? BitConverter.ToUInt64(row[72..]) : 0,
                    extended ? BitConverter.ToUInt64(row[80..]) : 0);
                error = Issue.None;
                return true;
            }
        }
    }

    private static bool ValidLeaf(string name) => name.Length is > 0 and <= 32767 &&
        name is not ("." or "..") && name.AsSpan().IndexOfAny("\\/:\0") < 0;

    private Issue OpenFolder(Cursor parent, Entry entry, string path, ulong? volume, out Cursor? folder)
    {
        folder = null;
        var error = Classify(entry.Attributes, entry.Tag);
        if (error != Issue.None) return error;
        if (!entry.Directory) return Issue.Changed;
        error = OpenChild(parent.Handle, entry.Name, true, out var handle);
        if (error != Issue.None) return error;
        try
        {
            error = Query(handle, FileBasicInfo, out Basic basic);
            if (error != Issue.None) return error;
            if (Classify(basic.Flags, 0) != Issue.None || (basic.Flags & FileAttributes.Directory) == 0)
                return Issue.Changed;
            if (volume.HasValue || entry.HasId)
            {
                error = Query(handle, FileIdInfo, out Id id);
                if (error != Issue.None) return error;
                if (entry.Replaced(id)) return Issue.Changed;
                if (volume.HasValue && id.Volume != volume) return Issue.Mount;
            }
            folder = new Cursor(Stats,handle, path, basic){VerifyLocation=parent.VerifyLocation};
            return Issue.None;
        }
        finally { if (folder is null) handle.Dispose(); }
    }

    private Issue Scope(string root, CancellationToken token, out Cursor? scope, out ulong? volume)
    {
        volume = null;
        scope = null;
        if (!OperatingSystem.IsWindows() || root.Length < 3 || !char.IsAsciiLetter(root[0]) ||
            root[1] != ':' || root[2] != '\\') return Issue.Unsupported;
        var error = OpenVolumeRoot(root[..3], out var handle);
        if (error != Issue.None) return error;
        error = Query(handle, FileBasicInfo, out Basic basic);
        if (error != Issue.None || Classify(basic.Flags, 0) != Issue.None)
        {
            handle.Dispose();
            return error != Issue.None ? error : Issue.Reparse;
        }
        var current = new Cursor(Stats,handle, root[..3], basic);
        try
        {
            if (Query(handle, FileIdInfo, out Id id) == Issue.None) volume = id.Volume;
            if (root.Length > 3)
            {
                // An exact query observes recall-on-open before opening each component.
                // Never enumerate the siblings of the user's selected scope.
                foreach (string leaf in root[3..].Split('\\'))
                {
                    token.ThrowIfCancellationRequested();
                    if (!ValidLeaf(leaf) || leaf.AsSpan().IndexOfAny("*?<>\"") >= 0) return Issue.Unsupported;
                    if (!current.Next(out var entry, out error, leaf))
                        return error == Issue.None ? Issue.Missing : error;
                    if (!string.Equals(leaf, entry.Name, StringComparison.OrdinalIgnoreCase)) return Issue.Conflict;
                    error = OpenFolder(current, entry, Path.Join(current.Path, leaf), volume, out var child);
                    if (error != Issue.None) return error;
                    current.Dispose();
                    current = child!;
                }
            }
            current.VerifyLocation=root.Length>3;
            scope = current;
            return Issue.None;
        }
        finally { if (scope is null) current.Dispose(); }
    }

    private Observation Measure(Cursor parent, Entry entry, string path, ulong? volume)
    {
        var pending = new Observation(path, false, ModifiedUtc: Utc(entry.Written), Attributes: entry.Attributes);
        var issue = Classify(entry.Attributes, entry.Tag);
        if (issue != Issue.None)
            return pending with { Issue = issue, DirectoryHint = issue==Issue.Cloud && entry.AllocationHint>=0 ? entry.AllocationHint : null, Logical = issue == Issue.Cloud && entry.Size >= 0 ? entry.Size : null };

        issue = OpenChild(parent.Handle, entry.Name, false, out var file);
        if (issue != Issue.None) return pending with { Issue = issue };
        using (file)
        {
            issue = Query(file, FileBasicInfo, out Basic basic);
            if (issue != Issue.None) return pending with { Issue = issue };
            if (Classify(basic.Flags, 0) != Issue.None) return pending with { Issue = Issue.Changed };
            issue = Query(file, FileStandardInfo, out Standard standard);
            if (issue != Issue.None) return pending with { Issue = issue };
            if (standard.Directory != 0 || standard.DeletePending != 0 || standard.Links == 0)
                return pending with { Issue = Issue.Changed };
            if (standard.EndOfFile < 0) return pending with { Issue = Issue.Conflict };

            FileKey? key = null;
            issue = Query(file, FileIdInfo, out Id id);
            if (issue == Issue.None && (id.Low | id.High) != 0)
            {
                if (volume.HasValue && id.Volume != volume) return pending with { Issue = Issue.Mount };
                if (entry.Replaced(id)) return pending with { Issue = Issue.Changed };
                key = new FileKey(id.Volume, id.Low, id.High);
            }
            else if (issue == Issue.None) issue = Issue.Unsupported;

            long? allocated = standard.AllocationSize;
            if ((basic.Flags & (FileAttributes.Compressed | FileAttributes.SparseFile)) != 0)
            {
                var result = Query(file, FileCompressionInfo, out Compression compression);
                allocated = result == Issue.None ? compression.CompressedSize : null;
                if (result != Issue.None) issue = result;
            }
            if (allocated < 0) { allocated = null; issue = Issue.Conflict; }
            var end = Query(file, FileBasicInfo, out Basic after);
            if (end != Issue.None) return pending with { Issue = end, Key=key, Links=standard.Links };
            if (basic.Changed != after.Changed || basic.Written != after.Written || after.Flags != basic.Flags)
                return pending with { Issue = Issue.Changed, Key=key, Links=standard.Links };
            // Hard-link directory replicas can have stale change times. Preserve the
            // handle result for those, but flag races on ordinary single-link files.
            if (entry.Size != standard.EndOfFile || entry.Written != basic.Written ||
                (standard.Links==1 && entry.HasId && (entry.Attributes!=basic.Flags ||
                    (entry.Changed!=0 && entry.Changed!=basic.Changed)))) issue = Issue.Changed;
            return new Observation(path, false, standard.EndOfFile, allocated, key, standard.Links,
                Utc(basic.Written), issue, basic.Flags);
        }
    }

    private Observation Fast(Cursor parent,Entry entry,string path,ulong? volume,FileBatch batch,int slot)
    {
        if(volume is null || !entry.HasId) throw new BatchFailure(new NotSupportedException(),FallbackReason.Capability);
        if(Classify(entry.Attributes,entry.Tag)!=Issue.None ||
            (entry.Attributes & (FileAttributes.Compressed|FileAttributes.SparseFile|FileAttributes.Encrypted))!=0)
        {
            Interlocked.Increment(ref Stats.special);
            return Measure(parent,entry,path,volume);
        }
        Issue issue;
        Stat stat;
        using(Stats.Time(ScanDiagnostics.Kind.Name)) issue=ByName(parent.Handle,entry.Name,out stat);
        if(issue!=Issue.None)
        {
            Interlocked.Increment(ref Stats.failures);
            if(issue==Issue.Denied) Interlocked.Increment(ref Stats.denied);
            if(issue==Issue.Unsupported) Interlocked.Increment(ref Stats.unsupported);
        }
        if(issue==Issue.Unsupported) throw new BatchFailure(new NotSupportedException(),FallbackReason.Capability);
        if(!batch.Supported)
        {
            if(issue==Issue.Denied) throw new BatchFailure(new UnauthorizedAccessException(),FallbackReason.Access);
            if(issue==Issue.Io) throw new BatchFailure(new IOException());
            if(issue==Issue.None) batch.Supported=true;
        }
        if(issue!=Issue.None) return Measure(parent,entry,path,volume);
        if(stat.Volume!=volume || stat.Low!=entry.Low || stat.High!=entry.High ||
           stat.Flags!=entry.Attributes || stat.Tag!=0 || stat.Links!=1 ||
           stat.Changed!=entry.Changed || stat.End!=entry.Size || stat.Written!=entry.Written || stat.End<0 || stat.Allocation<0)
        {
            if(stat.Links>1) Interlocked.Increment(ref Stats.links);
            else
            {
                Interlocked.Increment(ref Stats.mismatch);
                if(stat.Volume!=volume || stat.Low!=entry.Low || stat.High!=entry.High) Interlocked.Increment(ref Stats.idDifferences);
                if(stat.Flags!=entry.Attributes || stat.Tag!=0) Interlocked.Increment(ref Stats.attributeDifferences);
                if(stat.Written!=entry.Written || stat.Changed!=entry.Changed) Interlocked.Increment(ref Stats.timeDifferences);
                if(stat.End!=entry.Size || stat.End<0 || stat.Allocation<0) Interlocked.Increment(ref Stats.lengthDifferences);
            }
            return Measure(parent,entry,path,volume);
        }
        batch.Hit[slot]=true;
        return new Observation(path,false,stat.End,stat.Allocation,new FileKey(stat.Volume,stat.Low,stat.High),
            stat.Links,Utc(stat.Written),Issue.None,stat.Flags);
    }

    // Only this reader advances the directory cursor. Workers get immutable leaf
    // names and an anchored parent alive through the synchronous join. Ordered
    // drain preserves the first observed hard link across worker schedules.
    private sealed class FileBatch(WindowsSource source,int workers,int Capacity,ulong? volume,CancellationToken token)
    {
        public bool Supported;
        public readonly bool[] Hit=new bool[workers==1?0:Capacity];
        private readonly (Entry Entry,string Path)[] input = new (Entry,string)[workers==1?0:Capacity];
        private readonly Observation[] output = new Observation[workers==1?0:Capacity];
        private readonly ParallelOptions options=new() {CancellationToken=token, MaxDegreeOfParallelism=workers,TaskScheduler=TaskScheduler.Default};
        private int count;
        public bool Full=>count==Capacity;
        public void Discard()=>count=0;
        public void Add(Entry entry,string path) { Hit[count]=false; input[count++]=(entry,path); }
        public void Run(Cursor parent)
        {
            void One(int i)
            {
                token.ThrowIfCancellationRequested();
                var (entry,path)=input[i];
                output[i]=path.Length>32767 ? new Observation(path,false,Issue:Issue.Unsupported)
                    : source.Fast(parent,entry,path,volume,this,i);
            }
            // Probe in traversal order, so the decision cannot depend on racing workers.
            int start=0;
            while(!Supported && start<count) One(start++);
            if(count-start<12)
            {
                for(int i=start;i<count;i++) One(i);
                return;
            }
            try { Parallel.For(start,count,options,One); }
            catch(AggregateException e) when(e.Flatten().InnerExceptions.All(ex=>
                ex is BatchFailure or IOException or TaskSchedulerException or NotSupportedException or EntryPointNotFoundException or OperationCanceledException))
            {
                token.ThrowIfCancellationRequested();
                var cause=e.Flatten().InnerExceptions.OfType<BatchFailure>().FirstOrDefault();
                throw new BatchFailure(e,cause?.Reason??FallbackReason.Error);
            }
            catch(TaskSchedulerException e) { throw new BatchFailure(e); }
        }
        public IEnumerable<Observation> Drain(WindowsSource owner)
        {
            for(int i=0;i<count;i++) {token.ThrowIfCancellationRequested(); if(Hit[i]) owner.FastFiles++; yield return output[i];}
            count=0;
        }
    }

    private sealed class Siblings : IDisposable
    {
        internal readonly Entry[] Input;
        internal readonly Cursor?[] Opened;
        internal readonly Issue[] Errors;
        internal int Count, Index;
        internal Siblings(int capacity)
        {
            Input=new Entry[capacity];
            Opened=new Cursor?[capacity];
            Errors=new Issue[capacity];
        }
        public void Dispose()
        {
            foreach(var child in Opened) child?.Dispose();
        }
    }

    // Re-resolve the single name under the anchored parent after waiting for other
    // subtrees. A live handle alone does not prove that the directory is still there.
    private bool Bound(Cursor parent, Cursor child,Entry entry,ulong? volume)
    {
        if(!entry.HasId || volume==null) return false;
        using var call=Stats.Time(ScanDiagnostics.Kind.Binding);
        return ByName(parent.Handle,entry.Name,out var stat)==Issue.None &&
            stat.Volume==volume && stat.Low==entry.Low && stat.High==entry.High &&
            stat.Flags==child.Flags && stat.Changed==child.Stamp && stat.Tag==0;
    }

    internal static void RequireDirectoryIdentity(ulong? volume,bool hasId)
    {
        if(!volume.HasValue || !hasId)
            throw new BatchFailure(new NotSupportedException(),FallbackReason.Capability);
    }

    private void Prepare(Cursor parent, Siblings siblings, ulong? volume,CancellationToken token)
    {
        // A basic directory listing can lack IDs. Never drop its children just
        // because prefetch cannot prove a binding. Restart the entire pass instead.
        for(int index=0;index<siblings.Count;index++)
            RequireDirectoryIdentity(volume,siblings.Input[index].HasId);
        void One(int i)
        {
            token.ThrowIfCancellationRequested();
            var item=siblings.Input[i];
            var path=Path.Join(parent.Path,item.Name);
            siblings.Errors[i]=path.Length>32767?Issue.Unsupported:
                OpenFolder(parent,item,path,volume,out siblings.Opened[i]);
            var child=siblings.Opened[i];
            if(child==null) return;
            child.Prime();
            Queue<Entry>? page=null;

            // Read up to one small run per independent child. No recursion, no
            // worker queue per file, and no deferred worker can outlive its handle.
            for(int n=0;n<12;n++)
            {
                token.ThrowIfCancellationRequested();
                if(!child.Next(out var file,out var error))
                {
                    if(page==null)
                    {
                        if(error==Issue.None)
                        {
                            error=Query(child.Handle,FileBasicInfo,out Basic after);
                            if(error==Issue.None && after.Changed!=child.Stamp) error=Issue.Changed;
                        }
                        child.Finished=error;
                        child.Handle.Dispose();
                    }
                    break;
                }
                (page??=new(3)).Enqueue(file);
                if(file.Directory)break;
            }
            // Never cache computed file sizes while earlier branches are running.
            // Each listed leaf still goes through Fast or Measure on consumption.
            child.Ready=page;
        }
        try
        {
            if(siblings.Count<4){for(int i=0;i<siblings.Count;i++)One(i);return;}
            Parallel.For(0,siblings.Count,new ParallelOptions
            {
                CancellationToken=token,MaxDegreeOfParallelism=workers,TaskScheduler=TaskScheduler.Default
            },One);
        }
        catch(AggregateException e) when(e.Flatten().InnerExceptions.All(ex=>
            ex is BatchFailure or IOException or TaskSchedulerException or NotSupportedException or EntryPointNotFoundException or OperationCanceledException))
        {
            token.ThrowIfCancellationRequested();
            var cause=e.Flatten().InnerExceptions.OfType<BatchFailure>().FirstOrDefault();
            throw new BatchFailure(e,cause?.Reason??FallbackReason.Error);
        }
        catch(TaskSchedulerException e) { throw new BatchFailure(e); }
    }

    internal int FastFiles { get; private set; }
    // Only the internal reducer accepts segments. Public observations keep absolute paths.
    internal string? CurrentParent { get; private set; }
    public IEnumerable<Observation> Read(string root, CancellationToken token) => Traverse(root,token,false);
    internal IEnumerable<Observation> Traverse(string root,CancellationToken token,bool compact)
    {
        string Listed(Cursor folder, Entry e) =>
            compact && !e.Directory && folder.Path.Length+1+e.Name.Length<=32767
                ? e.Name : Path.Join(folder.Path,e.Name);
        CurrentParent=root;
        token.ThrowIfCancellationRequested();
        root = Path.TrimEndingDirectorySeparator(root);
        FastFiles=0;
        Stats.Workers=workers;Stats.BatchSize=workers>1?capacity:1;
        var error = Scope(root, token, out var scope, out var volume);
        if (error != Issue.None)
        {
            yield return new Observation(root, true, Issue: error);
            yield break;
        }
        var stack = new Stack<Cursor>();
        var batch = new FileBatch(this,workers,capacity,volume,token);
        int reserved=0;
        bool firstFile=true;
        stack.Push(scope!);
        try
        {
            bool saved=false;
            Entry entry=default;
            while (stack.TryPeek(out var parent))
            {
                token.ThrowIfCancellationRequested();
                CurrentParent=parent.Path;
                if(parent.Finished is Issue finish)
                {
                    stack.Pop().Dispose();
                    if(finish!=Issue.None) yield return new Observation(parent.Path,true,Issue:finish);
                    continue;
                }
                // A callback may relocate an already-open directory while its page is buffered.
                // Do not use the old handle for subsequent entries, including prefetched siblings.
                if(parent.VerifyLocation && (error=parent.Location())!=Issue.None)
                {
                    if(parent.Pending is {} pending)reserved-=pending.Count-pending.Index;
                    stack.Pop().Dispose();
                    yield return new Observation(parent.Path,true,Issue:error);
                    saved=false;
                    continue;
                }
                // Only sibling directories are prefetched. Transfer one handle at a time
                // to the DFS stack, so the reducer still observes the original order.
                if(parent.Pending is { } group)
                {
                    int i=group.Index++;
                    reserved--;
                    var child=group.Opened[i];
                    entry=group.Input[i];
                    var listedPath=child?.Path??Path.Join(parent.Path,entry.Name);
                    yield return new Observation(listedPath,true,
                        ModifiedUtc:Utc(child?.Written??entry.Written),Issue:group.Errors[i],
                        Attributes:child?.Flags??entry.Attributes);
                    // Check on resumption, not before the consumer's callback. The
                    // parent still owns the handle if enumeration stops at yield.
                    token.ThrowIfCancellationRequested();
                    if(parent.VerifyLocation && (error=parent.Location())!=Issue.None)
                    {
                        reserved-=group.Count-group.Index;
                        stack.Pop().Dispose();
                        yield return new Observation(parent.Path,true,Issue:error);
                        continue;
                    }
                    if(child!=null && !Bound(parent,child,entry,volume))
                    {
                        // Never traverse a stale handle. The ordinary open revalidates
                        // the listed ID and flags or surfaces the underlying failure.
                        Stats.repeated++;
                        var original=child;
                        child.Dispose();
                        group.Opened[i]=null;
                        group.Errors[i]=OpenFolder(parent,entry,listedPath,volume,out child);
                        group.Opened[i]=child;
                        if(child==null || child.Stamp!=original.Stamp || child.Flags!=original.Flags || child.Written!=original.Written)
                            yield return new Observation(listedPath,true,
                                Issue:group.Errors[i]==Issue.None ? Issue.Changed : group.Errors[i]);
                    }
                    group.Opened[i]=null;
                    if(group.Index==group.Count) parent.Pending=null;
                    if(child!=null) stack.Push(child);
                    continue;
                }
                bool found=saved || parent.Next(out entry, out error);
                saved=false;
                if (!found)
                {
                    if (error == Issue.None)
                    {
                        error = Query(parent.Handle, FileBasicInfo, out Basic after);
                        if (error == Issue.None && after.Changed != parent.Stamp) error = Issue.Changed;
                    }
                    stack.Pop().Dispose();
                    if (error != Issue.None) yield return new Observation(parent.Path, true, Issue: error);
                    continue;
                }
                if(entry.Directory && workers>1 && window>1 && (stack.Count>1 || root.Length>3) && reserved<255)
                {
                    if(!parent.Next(out var second,out error) || !second.Directory)
                    {
                        if(second.Name!=null)parent.Ahead=second;
                    }
                    else
                    {
                        var siblings=new Siblings(Math.Min(window,256-reserved));
                        parent.Pending=siblings;
                        siblings.Input[siblings.Count++]=entry;
                        siblings.Input[siblings.Count++]=second;
                        while(siblings.Count<siblings.Input.Length && parent.Next(out var next,out error))
                        {
                            if(!next.Directory){parent.Ahead=next;break;}
                            siblings.Input[siblings.Count++]=next;
                        }
                        reserved+=siblings.Count;
                        Stats.pending+=siblings.Count;
                        Stats.groups++;
                        Prepare(parent,siblings,volume,token);
                        continue;
                    }
                }
                string path = Listed(parent,entry);
                if (path.Length > 32767)
                    yield return new Observation(path, entry.Directory, Issue: Issue.Unsupported);
                else if (entry.Directory)
                {
                    Stats.direct++;
                    error = OpenFolder(parent, entry, path, volume, out var folder);
                    if (folder != null) stack.Push(folder);
                    yield return new Observation(path, true, ModifiedUtc: Utc(folder?.Written ?? entry.Written), Issue: error,
                        Attributes: folder?.Flags ?? entry.Attributes);
                }
                else if (workers==1 || firstFile)
                {
                    // Publish one result before filling the first batch.
                    firstFile=false;
                    var observed=Measure(parent,entry,path,volume);
                    if(parent.VerifyLocation && (error=parent.Location())!=Issue.None)
                    {
                        stack.Pop().Dispose();
                        yield return new Observation(parent.Path,true,Issue:error);
                        continue;
                    }
                    yield return observed;
                }
                else
                {
                    batch.Add(entry,path);
                    bool ended=false;
                    while(!batch.Full)
                    {
                        token.ThrowIfCancellationRequested();
                        if(!parent.Next(out entry,out error)) {ended=true;break;}
                        if(entry.Directory) {saved=true;break;}
                        batch.Add(entry,Listed(parent,entry));
                    }
                    if(parent.VerifyLocation && parent.Location()!=Issue.None)
                    {
                        stack.Pop().Dispose(); saved=false;
                        yield return new Observation(parent.Path,true,Issue:Issue.Changed);
                        batch.Discard();
                        continue;
                    }
                    batch.Run(parent);
                    if(parent.VerifyLocation && parent.Location()!=Issue.None)
                    {
                        stack.Pop().Dispose(); saved=false;
                        yield return new Observation(parent.Path,true,Issue:Issue.Changed);
                        batch.Discard();
                        continue;
                    }
                    foreach(var result in batch.Drain(this)) yield return result;
                    if(ended)
                    {
                        if (error==Issue.None)
                        {
                            error=Query(parent.Handle,FileBasicInfo,out Basic after);
                            if(error==Issue.None && after.Changed!=parent.Stamp) error=Issue.Changed;
                        }
                        stack.Pop().Dispose();
                        if(error!=Issue.None) yield return new Observation(parent.Path,true,Issue:error);
                    }
                }
            }
        }
        finally
        {
            while (stack.TryPop(out var folder)) folder.Dispose();
        }
    }
}
