using Masaha.Core;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Masaha.MftLab;

// A pure decoder for the restricted 1 KiB specimen profile. No volume I/O.
// Require a second independent handle observation after acquisition. The caller
// must have already verified the scope, ordinary attributes and access rights.
internal readonly record struct Witness(FileKey Key,long Change,long Usn,ulong Lsn,ulong Parent,string Leaf,long Logical,long Allocation);
internal static class RecordReply
{
    internal static Segment Bind(Witness before,Witness after,ReadOnlySpan<byte> reply)
    {
        const ulong mask=0xFFFFFFFFFFFFUL;
        Reject.Require(before==after && before.Usn>=0 && before.Change>0 && before.Lsn!=0,Issue.Changed);
        var id=before.Key;
        Reject.Require(id.Volume!=0 && id.High==0 && (id.Low&mask) is >0 and <=uint.MaxValue &&
            id.Low>>48!=0,Issue.Unsupported);
        Reject.Require(reply.Length==12+FileRecord.RecordBytes && ReadUInt32LittleEndian(reply[8..])==FileRecord.RecordBytes);
        // The API can return an earlier occupied slot. Do not decode its attributes.
        ulong returned=ReadUInt64LittleEndian(reply);
        Reject.Require(returned==id.Low || returned==(id.Low&mask),Issue.Changed);
        var page=reply[12..];
        Reject.Require(ReadUInt16LittleEndian(page[16..])==(id.Low>>48) &&
            ReadUInt32LittleEndian(page[44..])==(id.Low&mask) && ReadUInt64LittleEndian(page[8..])==before.Lsn,
            Issue.Changed);
        var segment=FileRecord.Parse(new Frame((uint)(id.Low&mask),page.ToArray(),before.Lsn));
        if(segment==null || segment.Reference!=id.Low)throw new Reject(Issue.Changed);
        Reject.Require(segment.Owner==0 && !segment.Directory && segment.Links==1 &&
            segment.Index==null && segment.Tag==null && segment.Names.Count==1 &&
            segment.Attributes is FileAttributes.Normal or FileAttributes.Archive &&
            segment.Data.Count==1, Issue.Unsupported);
        Reject.Require(before.Parent!=0 && segment.Names[0].Parent==before.Parent &&
            segment.Names[0].Name==before.Leaf && segment.Names[0].Namespace!=2 &&
            segment.Data[0].First==0 && before.Logical>=0 && before.Allocation>=0 &&
            segment.Data[0].Logical==before.Logical && segment.Data[0].Allocated==before.Allocation,Issue.Changed);
        Reject.Require(MftSource.Validate(segment,FileRecord.Cluster)==Issue.None,Issue.Unsupported);
        return segment;
    }
}
