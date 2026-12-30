using static System.Buffers.Binary.BinaryPrimitives;

namespace Masaha.IncrementalLab;
internal static class WindowProof
{
    // Compare the Windows V2 response to bytes of the exact $J interval in
    // a detached image. No scan-forward, inferred zeros or re-numbered USNs.
    internal static Page Match(long start,long end,ReadOnlySpan<byte> packed,ReadOnlySpan<byte> journal,out int gaps)
    {
        gaps=0;
        if(start<0 || start%8!=0 || end<=start || end>journal.Length || end-start>1048568 ||
           packed.Length<72 || packed.Length>end-start+8 || ReadInt64LittleEndian(packed)!=end)
            throw new Rebuild("evidence-bounds");
        var sealedBytes=new byte[8+(int)(end-start)];
        WriteInt64LittleEndian(sealedBytes,end);
        journal.Slice((int)start,(int)(end-start)).CopyTo(sealedBytes.AsSpan(8));
        var raw=sealedBytes.AsSpan(8);
        var wire=packed[8..];
        int read=0,records=0;
        while(!wire.IsEmpty)
        {
            if(wire.Length<64 || ++records>4096 || ReadUInt32LittleEndian(wire[4..])!=2)
                throw new Rebuild("evidence-record");
            int n=ReadInt32LittleEndian(wire);
            int name=ReadUInt16LittleEndian(wire[56..]);
            if(n>wire.Length || name is <2 or >510 || name%2!=0 || ReadUInt16LittleEndian(wire[58..])!=60 ||
                n!=((60+name+7)&~7))throw new Rebuild("evidence-length");
            long usn=ReadInt64LittleEndian(wire[24..]);
            if(usn<start+read || usn>end-n)throw new Rebuild("evidence-offset");
            int skip=(int)(usn-start-read);
            if(skip!=0)
            {
                if(skip>64 || skip>=n || skip%8!=0 || usn%4096!=0 || read==0 ||
                    raw.Slice(read,skip).ContainsAnyExcept((byte)0))throw new Rebuild("unproved-gap");
                if(skip==64)gaps++;
                read+=skip;
            }
            if(!raw.Slice(read,n).SequenceEqual(wire[..n]))throw new Rebuild("raw-divergence");
            read+=n;
            wire=wire[n..];
        }
        if(read!=raw.Length)throw new Rebuild("unproved-tail");
        return new Page(start,sealedBytes);
    }
}
