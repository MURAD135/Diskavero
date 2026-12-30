using Masaha.Core;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Masaha.MftLab;

// Two identical OS responses plus pinned-handle state at each side of the read.
// Never pass restored bytes through the on-disk parser without checking both tails.
internal static class LiveRecord
{
    internal static Segment Decode(ReadOnlySpan<byte> a,ReadOnlySpan<byte> b,ulong id,ulong parent,
        string name,long logical,long allocated,long written)
    {
        const ulong mask=0xffffffffffff;
        Reject.Require(id>>48!=0 && (id&mask) is >0 and <=uint.MaxValue && parent!=0 &&
            a.Length is >=1036 and <=1040 && a.Length==b.Length &&
            a[..1036].SequenceEqual(b[..1036]),Issue.Changed);
        ulong returned=ReadUInt64LittleEndian(a);
        Reject.Require((returned==id || returned==(id&mask)) && ReadUInt32LittleEndian(a[8..])==1024,
            Issue.Changed);
        var r=a.Slice(12,1024);
        Reject.Require(r[..4].SequenceEqual("FILE"u8) && ReadUInt32LittleEndian(r[44..])==(id&mask) &&
            ReadUInt16LittleEndian(r[16..])==id>>48 && ReadUInt16LittleEndian(r[22..])==1 &&
            ReadUInt16LittleEndian(r[18..])==1 && ReadUInt64LittleEndian(r[32..])==0,Issue.Changed);
        ulong lsn=ReadUInt64LittleEndian(r[8..]);
        int usa=ReadUInt16LittleEndian(r[4..]);
        Reject.Require(lsn!=0 && usa is >=48 and <=504 && usa%2==0 && usa+6<=ReadUInt16LittleEndian(r[20..]) &&
            ReadUInt16LittleEndian(r[6..])==3);
        ushort marker=ReadUInt16LittleEndian(r[usa..]);
        Reject.Require(marker is >0 and <65535);
        bool raw=true,restored=true;
        for(int k=1;k<=2;k++)
        {
            var end=ReadUInt16LittleEndian(r[(k*512-2)..]);
            raw &= end==marker;
            restored &= end==ReadUInt16LittleEndian(r[(usa+k*2)..]);
        }
        Reject.Require(raw||restored);
        byte[] copy=r.ToArray();
        if(!raw)for(int k=1;k<=2;k++)WriteUInt16LittleEndian(copy.AsSpan(k*512-2),marker);
        var entry=FileRecord.Parse(new Frame((uint)(id&mask),copy,lsn))??throw new Reject(Issue.Changed);
        var names=entry.Names.Where(n=>n.Namespace!=2).ToArray();
        Reject.Require(entry.Reference==id && !entry.Directory && entry.Owner==0 && entry.Index==null &&
            entry.Tag==null && entry.Links==1 && names.Length==1 && names[0].Name==name &&
            entry.Names.Count is 1 or 2 && entry.Names.All(n=>n.Parent==parent) &&
            entry.Data.Count==1 && entry.Fields.Count(f=>f.Type==0x80)==1 &&
            entry.Data[0].Logical==logical && entry.Data[0].Allocated==allocated &&
            entry.Modified?.ToFileTimeUtc()==written && MftSource.Validate(entry,4096)==Issue.None,Issue.Conflict);
        return entry;
    }
}
