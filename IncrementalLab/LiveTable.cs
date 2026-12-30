using Masaha.Core;
using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;
using static Masaha.Core.WindowsNative;

namespace Masaha.IncrementalLab;

internal static partial class Native
{
    // Controlled fixture only. A journal name is never passed to the namespace APIs.
    internal static void WalkBound(TestScope scope, IndexData manifest, CancellationToken stop,
        Action<Row> read)
    {
        using var root=Anchor(scope);
        var id=ReadId(root);
        Expect(id.Low==manifest.RootId && id.Volume==manifest.State.Volume &&
            ReadBasic(root,true).Changed==manifest.RootChanged,"root-window");
        var parents=manifest.Rows.Where(r=>r.Directory).ToDictionary(r=>r.Id);
        Expect(parents.Count==32 && manifest.Rows.Length==4128,"tree-profile");
        var seen=new HashSet<ulong>();
        foreach(var group in manifest.Rows.Where(x=>!x.Directory).GroupBy(x=>x.Parent))
        {
            stop.ThrowIfCancellationRequested();
            if(!parents.TryGetValue(group.Key,out var dir) || dir.Parent!=id.Low ||
               !ValidName(dir.Relative) || group.Count()!=128) throw new Rebuild("unbound-parent");
            using var parent=Open(root,dir.Relative,true);
            void Confirm(SafeFileHandle h,Row item)
            {
                var key=ReadId(h);
                var b=ReadBasic(h,item.Directory);
                Expect(key.Low==item.Id && key.Volume==id.Volume && b.Changed==item.Changed &&
                    b.Written==item.Written && b.Flags==item.Flags &&
                    CheckLocation(h,Path.Join(scope.Root,item.Relative))==Issue.None,"unstable-location");
                if(!item.Directory){
                    var value=Info<Standard>(h,1);
                    Expect(value.Links==1 && value.Directory==0 && value.DeletePending==0 &&
                        value.AllocationSize==item.Allocation && value.EndOfFile==item.Size,"unstable-file");
                }
            }
            Confirm(parent,dir);
            foreach(var row in group)
            {
                stop.ThrowIfCancellationRequested();
                Expect(ValidName(row.Name) && row.Relative==Path.Join(dir.Relative,row.Name) &&
                    row.Id>>48!=0 && row.Slot is >0 and <=uint.MaxValue && seen.Add(row.Slot),"unbound-id");
                using var held=Open(parent,row.Name,false);
                Confirm(held,row);
                read(row);
                Confirm(held,row);
            }
            Confirm(parent,dir);
        }
        Expect(seen.Count==4096 && ReadBasic(root,true).Changed==manifest.RootChanged &&
            CheckLocation(root,scope.Root)==Issue.None,"unstable-root");
    }
}

internal sealed partial class GuestPort
{
    internal void ReadTable(TestScope scope,IndexData manifest,CancellationToken stop,
        Action<Row,byte[],byte[]> verify)
    {
        if(Volume!=manifest.State.Volume || !scope.Root.StartsWith(@"T:\DiskaveroFixture\masaha-usn-",StringComparison.Ordinal))
            throw new Rebuild("batch-volume");
        byte[] id=new byte[8],a=new byte[1040],b=new byte[1040];
        Native.WalkBound(scope,manifest,stop,row=>{
            WriteUInt64LittleEndian(id,row.Id);
            int Read(byte[] data)
            {
                if(!DeviceIoControl(handle,0x90068,id,id.Length,data,data.Length,out var n,0) ||
                    n is <1036 or >1040)throw new Rebuild("record-io");
                return n;
            }
            int first=Read(a);
            stop.ThrowIfCancellationRequested();
            if(Read(b)!=first || !a.AsSpan(0,1036).SequenceEqual(b.AsSpan(0,1036)))
                throw new Rebuild("inconsistent-record");
            verify(row,a,b);
        });
    }
}
