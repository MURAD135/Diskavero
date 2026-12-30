using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Masaha.IncrementalLab;

// This transport has two journal control codes and a volume identity check. No path argument, journal writes or raw disk I/O.
internal interface IJournalPort
{
    ulong Volume { get; }
    int Call(uint code, byte[]? input, byte[] output);
}

internal sealed partial class GuestPort : IJournalPort, IDisposable
{
    private readonly SafeFileHandle handle;
    public ulong Volume { get; }
    private GuestPort(SafeFileHandle h,ulong volume){handle=h;Volume=volume;}
    public void Dispose()=>handle.Dispose();

    internal static GuestPort Open(TestScope scope)
    {
        // Dedicated disposable guest fixture only. No fall-through to the OS volume.
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess ||
            Environment.UserName!="WDAGUtilityAccount" ||
            !scope.Root.StartsWith(@"T:\DiskaveroFixture\masaha-usn-",StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Environment.GetEnvironmentVariable("SystemDrive"),"C:",StringComparison.OrdinalIgnoreCase))
            throw new Rebuild("guest-only");
        var d=new DriveInfo("T");
        if(d.DriveFormat!="NTFS" || d.VolumeLabel!="DVLAB051" || d.TotalSize is < 100L*1048576 or > 128L*1048576)
            throw new Rebuild("fixture-volume");
        var identity=Native.Identity(scope);
        var h=CreateFileW(@"\\.\T:",0x80000000,7,0,3,0,0);
        try
        {
            var geometry=new byte[128];
            if(h.IsInvalid || !DeviceIoControl(h,0x90064,null,0,geometry,geometry.Length,out var length,0) ||
               length<96 || ReadUInt64LittleEndian(geometry)!=identity.Volume ||
               ReadUInt32LittleEndian(geometry.AsSpan(44))!=4096 || ReadUInt32LittleEndian(geometry.AsSpan(48))!=1024 ||
               identity!=Native.Identity(scope))
                throw new Rebuild("volume-binding");
            return new GuestPort(h,identity.Volume);
        }
        catch{h.Dispose();throw;}
    }
    // Bind to the sole ordinary sample in this disposable scope before and after.
    internal byte[] SampleRecord(TestScope scope,JournalState header,Row expected)
    {
        var anchored=Native.Read(scope,header,null,new Changes(),default,out int count);
        if(count!=1 || anchored.Rows.Length!=1 || expected!=anchored.Rows[0] || expected.Relative!="dv.bin" ||
           expected.Parent!=anchored.RootId || expected.Size is not (0 or 3 or 4097 or 8193 or 524288 or 2097169) || expected.Directory ||
           expected.Id>>48==0 || (expected.Id&0xffffffffffff) is 0 or >uint.MaxValue ||
           header.Volume!=Volume)throw new Rebuild("record-scope");
        var id=new byte[8];
        WriteUInt64LittleEndian(id,expected.Id);
        var output=new byte[1040];
        if(!DeviceIoControl(handle,0x90068,id,id.Length,output,output.Length,out int n,0) ||
           n is <1036 or >1040 || ReadUInt32LittleEndian(output.AsSpan(8))!=1024 ||
           (ReadUInt64LittleEndian(output)!=expected.Id && ReadUInt64LittleEndian(output)!=(expected.Id&0xffffffffffff)) ||
           ReadUInt16LittleEndian(output.AsSpan(28))!=expected.Id>>48 ||
           ReadUInt32LittleEndian(output.AsSpan(56))!=(expected.Id&0xffffffffffff))
            throw new Rebuild("file-record");
        var check=Native.Read(scope,header,null,new Changes(),default,out count);
        if(count!=1 || !anchored.Rows.SequenceEqual(check.Rows) || anchored.RootChanged!=check.RootChanged ||
            anchored.RootId!=check.RootId)throw new Rebuild("moved-record");
        return output[..1036];
    }

    public int Call(uint code,byte[]? input,byte[] output)
    {
        if(code==BinaryFeed.Query && input==null)
        {
            if(!DeviceIoControl(handle,code,null,0,output,output.Length,out int n,0)) throw new Rebuild("journal-io");
            return n;
        }
        if(code!=BinaryFeed.ReadCode || input is not {Length:48})throw new Rebuild("binary-request");
        int Fetch(ushort version,byte[] data)
        {
            var request=input.ToArray();
            WriteUInt16LittleEndian(request.AsSpan(40),version);
            WriteUInt16LittleEndian(request.AsSpan(42),version);
            if(!DeviceIoControl(handle,code,request,request.Length,data,data.Length,out int got,0) ||
                got<8 || got>data.Length)throw new Rebuild("journal-io");
            Console.WriteLine($"binaryVersion={version} bytes={got-8} delta={ReadInt64LittleEndian(data)-ReadInt64LittleEndian(input)} firstVersion={(got>=16?ReadUInt16LittleEndian(data.AsSpan(12)):0)}");
            return got;
        }
        // Windows can expand each 64-bit on-disk record into a wider wire reply.
        // Cross-check both complete replies before using the exact original V2 boundaries.
        int small=Fetch(2,output);
        var wide=new byte[131072];
        int large=Fetch(3,wide);
        int records=CompareVersions(output.AsSpan(0,small),wide.AsSpan(0,large));
        Console.WriteLine($"binaryMatched={records}");
        return small;
    }

    internal static int CompareVersions(ReadOnlySpan<byte> a,ReadOnlySpan<byte> b)
    {
        if(a.Length<8 || b.Length<8 || !a[..8].SequenceEqual(b[..8]))throw new Rebuild("cursor-diverged");
        a=a[8..];b=b[8..];int records=0;
        while(!a.IsEmpty || !b.IsEmpty)
        {
            if(a.Length<64 || b.Length<80)throw new Rebuild("incomplete-pair");
            int x=ReadInt32LittleEndian(a),y=ReadInt32LittleEndian(b), len=ReadUInt16LittleEndian(a[56..]);
            if(x<64 || x>a.Length || y>b.Length || len is <2 or >510 || (len&1)!=0 ||
                x!=((60+len+7)&~7) || y!=x+16 ||
                ReadUInt32LittleEndian(a[4..])!=2 || ReadUInt32LittleEndian(b[4..])!=3 ||
                ReadUInt64LittleEndian(b[16..])!=0 || ReadUInt64LittleEndian(b[32..])!=0 ||
                !a.Slice(8,8).SequenceEqual(b.Slice(8,8)) || !a.Slice(16,8).SequenceEqual(b.Slice(24,8)) ||
                !a.Slice(24,34).SequenceEqual(b.Slice(40,34)) ||
                ReadUInt16LittleEndian(a[58..])!=60 || ReadUInt16LittleEndian(b[74..])!=76 ||
                !a.Slice(60,len).SequenceEqual(b.Slice(76,len)))
                throw new Rebuild("record-diverged");
            records++;a=a[x..];b=b[y..];
        }
        return records;
    }
    [DllImport("kernel32.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint share,nint security,uint disposition,uint flags,nint template);
    [DllImport("kernel32.dll",ExactSpelling=true)]
    static extern bool DeviceIoControl(SafeFileHandle h,uint code,byte[]? input,int size,[Out]byte[] output,int capacity,out int returned,nint overlap);
}

// Admit only exact, closed windows. Gaps can be legal on NTFS, but remain unproved
// here. Never invent missing records, rewrite USNs, or treat an empty retry as EOF.
internal sealed class BinaryFeed(IJournalPort port,CancellationToken token) : IChangeFeed
{
    internal const uint Query=0x900f4, ReadCode=0x900bb;
    private JournalState? last;
    internal int Pages { get; private set; }
    private JournalState Snapshot()
    {
        token.ThrowIfCancellationRequested();
        var b=new byte[128];
        int n=port.Call(Query,null,b);
        if(n<60 || n>b.Length || ReadUInt16LittleEndian(b.AsSpan(56)) is 0 or >2 || ReadUInt16LittleEndian(b.AsSpan(58))<3)
            throw new Rebuild("binary-header");
        var state=new JournalState(port.Volume,ReadUInt64LittleEndian(b),ReadInt64LittleEndian(b.AsSpan(8)),
            ReadInt64LittleEndian(b.AsSpan(24)),ReadInt64LittleEndian(b.AsSpan(16)));
        if(!Runner.Valid(state) || state.Next>ReadInt64LittleEndian(b.AsSpan(32)))throw new Rebuild("binary-range");
        return state;
    }
    public JournalState Poll(){last=Snapshot();return last.Value;}
    public Page Read(long cursor)
    {
        var target=last??throw new Rebuild("unbound");
        if(cursor<target.First || cursor<target.LowestValid || cursor>target.Next || target.Next-cursor>1048568)
            throw new Rebuild("binary-window");
        long start=cursor;
        byte[] output=new byte[checked((int)(target.Next-start)+8)];
        WriteInt64LittleEndian(output,target.Next);
        var buffer=new byte[65536];
        Pages=0;
        while(cursor<target.Next)
        {
            token.ThrowIfCancellationRequested();
            if(++Pages>256)throw new Rebuild("binary-budget");
            var request=new byte[48];
            WriteInt64LittleEndian(request,cursor);
            WriteUInt32LittleEndian(request.AsSpan(8),uint.MaxValue);
            // ReturnOnlyOnClose, Timeout, BytesToWaitFor are all zero. No filtering.
            WriteUInt64LittleEndian(request.AsSpan(32),target.Journal);
            WriteUInt16LittleEndian(request.AsSpan(40),2);
            WriteUInt16LittleEndian(request.AsSpan(42),3);
            int n=port.Call(ReadCode,request,buffer);
            if(n<=8 || n>buffer.Length)throw new Rebuild("binary-read");
            long next=ReadInt64LittleEndian(buffer);
            if(next<=cursor || next>target.Next || next-cursor!=n-8)
                throw new Rebuild("binary-cursor");
            int offset=8;
            while(offset<n)
            {
                var row=buffer.AsSpan(offset,n-offset);
                if(row.Length>=4 && ReadInt32LittleEndian(row)==0)
                {
                    int pad=4096-(int)((cursor+offset-8)%4096);
                    if(pad>=64 || pad%8!=0 || row.Length<pad+64 || row[..pad].ContainsAnyExcept((byte)0))
                        throw new Rebuild("binary-padding");
                    offset+=pad;continue;
                }
                if(row.Length<64)throw new Rebuild("binary-truncated");
                int length=ReadInt32LittleEndian(row);
                int version=ReadUInt16LittleEndian(row[4..]);
                int shift=version==3?16:0;
                if(version is not (2 or 3) || length<64+shift || length>row.Length || (length&7)!=0 ||
                   ReadInt64LittleEndian(row[(24+shift)..])!=cursor+offset-8)
                    throw new Rebuild("binary-record");
                offset+=length;
            }
            buffer.AsSpan(8,n-8).CopyTo(output.AsSpan(8+(int)(cursor-start)));
            cursor=next;
        }
        if(Snapshot()!=target)throw new Rebuild("binary-moving");
        return new Page(start,output);
    }
}
