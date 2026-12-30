using Masaha.Core;
namespace Masaha.MftLab;

// A second, ordinal-addressed path over immutable, digest-pinned test images.
// Does not request a raw volume, assume record alignment to a run or copy data out.
internal static class RecordMap
{
    internal static void Verify(ReadOnlySpan<byte> media,int cluster,
        IReadOnlyList<(long Start,long End)> runs,int ordinal,ReadOnlySpan<byte> expected)
    {
        Reject.Require(cluster is 512 or 4096 && ordinal>=0 &&
            expected.Length==FileRecord.RecordBytes && runs.Count is >0 and <=16384);
        long cursor=checked((long)ordinal*FileRecord.RecordBytes);
        int read=0;
        foreach(var (start,end) in runs)
        {
            Reject.Require(start>0 && end>start && end<=media.Length/cluster);
            long extent=checked((end-start)*cluster);
            if(cursor>=extent) { cursor-=extent; continue; }
            int take=(int)Math.Min(expected.Length-read,extent-cursor);
            int offset=checked((int)(start*cluster+cursor));
            Reject.Require(media.Slice(offset,take).SequenceEqual(expected.Slice(read,take)),Issue.Changed);
            read+=take;
            if(read==expected.Length)return;
            cursor=0;
        }
        throw new Reject(Issue.Conflict);
    }
}
