using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Masaha.IncrementalLab;

// Exact packed pages from the controlled port or generated fixtures only. Live token windows use LiveFeed and a distinct admission path.
internal interface IChangeFeed
{
    JournalState Poll();
    Page Read(long cursor);
}
internal readonly record struct JournalState(ulong Volume, ulong Journal, long First, long LowestValid,
    long Next, bool Complete = true);
internal readonly record struct Page(long Start, byte[] Bytes, bool Complete = true);
internal sealed class Rebuild(string reason) : Exception(reason);

internal readonly record struct Change(ulong File, ulong Parent, string Name, uint Reason);
internal sealed class Changes
{
    private const uint Close = 0x80000000, HardLink = 0x10000;
    private const uint Create = 0x100, Delete = 0x200, OldName = 0x1000, NewName = 0x2000;
    private const uint SizeOrAttributes = 0x7 | 0x8000;
    private const uint Structural = Create | Delete | OldName | NewName;
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);
    private readonly HashSet<ulong> touched = [];
    private readonly Dictionary<(ulong Id, ulong Parent, string Name),uint> events = [];

    internal int Count { get; private set; }
    internal bool Dirty(ulong id) => touched.Contains(id);

    internal static Changes Parse(JournalState previous, JournalState now, Page page, CancellationToken token,bool binary=false)
        => ParseCore(previous,now,page,token,binary,false);

    // A positive 64-byte admission exists only during an exact, independently
    // witnessed replay. The live entry point above never receives that capability.
    internal static Changes Replay(JournalState previous,JournalState now,byte[] packed,
        ReadOnlySpan<byte> journal,CancellationToken token,out int gaps)
    {
        var page=WindowProof.Match(previous.Next,now.Next,packed,journal,out gaps);
        return ParseCore(previous,now,page,token,true,true);
    }

    private static Changes ParseCore(JournalState previous, JournalState now, Page page,
        CancellationToken token,bool binary,bool witnessed)
    {
        if (!previous.Complete || !now.Complete || !page.Complete) throw new Rebuild("incomplete-feed");
        if (previous.Volume != now.Volume) throw new Rebuild("different-volume");
        if (previous.Journal != now.Journal) throw new Rebuild("different-journal");
        if (previous.Next < now.First || previous.Next < now.LowestValid || previous.Next > now.Next ||
            previous.Next != page.Start || now.First < previous.First || now.LowestValid != previous.LowestValid)
            throw new Rebuild("journal-gap");
        ReadOnlySpan<byte> bytes = page.Bytes;
        if (bytes.Length is < 8 or > 1_048_576 || ReadInt64LittleEndian(bytes) != now.Next)
            throw new Rebuild("page-boundary");
        var result = new Changes();
        bytes = bytes[8..];
        long cursor = page.Start;
        var pending=new Dictionary<(ulong,ulong,string),uint>();
        int records=0;
        while (bytes.Length != 0)
        {
            token.ThrowIfCancellationRequested();
            // A short, verified zero tail in the sealed disk capture cannot contain
            // a full record. No journal-provider gap is manufactured or interpolated.
            if(binary && bytes.Length>=4 && ReadInt32LittleEndian(bytes)==0)
            {
                int pad=4096-(int)(cursor%4096);
                if((pad>=64 && !(witnessed && pad==64)) || pad%8!=0 || bytes.Length<pad+64 || bytes[..pad].ContainsAnyExcept((byte)0))
                    throw new Rebuild("padding");
                cursor+=pad;bytes=bytes[pad..];
            }
            if (bytes.Length < 64 || ++records > 4096) throw new Rebuild("record-limit");
            int length = ReadInt32LittleEndian(bytes);
            if (length < 64 || length > bytes.Length || (length & 7) != 0 ||
                ReadUInt16LittleEndian(bytes[4..]) is not (2 or 3) || ReadUInt16LittleEndian(bytes[6..]) != 0)
                throw new Rebuild("record-layout");
            var row = bytes[..length];
            bool v3=ReadUInt16LittleEndian(row[4..])==3;
            int shift=v3?16:0;
            if(length<64+shift) throw new Rebuild("record-layout");
            // The NTFS lab indexes 64-bit references. Never truncate an extended ID.
            if(v3 && (ReadUInt64LittleEndian(row[16..])!=0 || ReadUInt64LittleEndian(row[32..])!=0))
                throw new Rebuild("extended-reference");
            ulong file=ReadUInt64LittleEndian(row[8..]), parent=ReadUInt64LittleEndian(row[(v3?24:16)..]);
            var tail=row[shift..];
            uint reason = ReadUInt32LittleEndian(tail[40..]);
            int nameLength = ReadUInt16LittleEndian(tail[56..]), offset = ReadUInt16LittleEndian(tail[58..]);
            // A stronger contract than arbitrary real-world journal pages. Our provider packs
            // every record without skips or holes. The bounded transport rejects noncontiguous offsets.
            if (ReadInt64LittleEndian(tail[24..]) != cursor || cursor > now.Next - length)
                throw new Rebuild("missing-record");
            if (file == 0 || parent == 0 || offset != 60+shift || nameLength is < 2 or > 510 ||
                (nameLength & 1) != 0 || length != ((offset + nameLength + 7) & ~7))
                throw new Rebuild("record-name");
            string name;
            try { name = Utf16.GetString(row.Slice(offset, nameLength)); }
            catch (DecoderFallbackException) { throw new Rebuild("record-encoding"); }
            if (!Native.ValidName(name)) throw new Rebuild("record-name");
            if ((reason & HardLink) != 0) throw new Rebuild("hard-link-change");
            if ((!binary && (reason & Close) == 0) || (reason & ~(Close | Structural | SizeOrAttributes)) != 0 ||
                reason is 0 or Close || ReadUInt32LittleEndian(tail[44..]) != 0 ||
                !Native.Ordinary((FileAttributes)ReadUInt32LittleEndian(tail[52..]), false))
                throw new Rebuild("unsupported-event");
            var key=(file,parent,name);
            if((reason&Close)==0)
            {
                // Repeated size notifications are admitted only if the final reason
                // covers them all for this exact file, parent and leaf.
                if((reason&Structural) is not (0 or Create))throw new Rebuild("open-structural");
                pending[key]=pending.GetValueOrDefault(key)|reason;
            }
            else
            {
                if(pending.Remove(key,out uint earlier) && (reason&earlier)!=earlier)
                    throw new Rebuild("reason-loss");
                result.Add(new Change(file,parent,name,reason&~Close));
            }
            cursor += length;
            bytes = bytes[length..];
        }
        if(pending.Count!=0)throw new Rebuild("pending-close");
        if (cursor != now.Next) throw new Rebuild("incomplete-page");
        return result;
    }

    private void Add(Change change)
    {
        uint action = change.Reason & Structural;
        if (action != 0 && (action & (action - 1)) != 0) throw new Rebuild("ambiguous-change");
        var key = (change.File, change.Parent, change.Name);
        events.TryGetValue(key, out uint old);
        if ((old & Structural) != 0 && action != 0) throw new Rebuild("ambiguous-change");
        events[key] = old | change.Reason;
        touched.Add(change.File);
        Count++;
    }

    // Match both the previous and observed directory views. Never resolve an event's name as a path.
    internal void Verify(IndexData before, IndexData after)
    {
        var old = before.Rows.ToDictionary(r => r.Id);
        var current = after.Rows.ToDictionary(r => r.Id);
        var bySlot = before.Rows.ToDictionary(r => r.Slot, r => r.Id);
        foreach (var row in after.Rows)
            if (bySlot.TryGetValue(row.Slot, out ulong earlier) && earlier != row.Id)
                throw new Rebuild("reused-record");
        foreach (var row in before.Rows)
        {
            uint flags = Flags(row);
            if (!current.TryGetValue(row.Id, out var next))
            {
                if (row.Directory || (flags & Structural) != Delete) throw new Rebuild("unproven-delete");
                continue;
            }
            if (row.Directory != next.Directory) throw new Rebuild("type-change");
            if (row.Relative != next.Relative)
            {
                if (row.Directory || (flags & Structural) != OldName || (Flags(next) & Structural) != NewName)
                    throw new Rebuild("unpaired-rename");
            }
            else if ((flags & Structural) != 0 || (!row.Directory && row != next && flags == 0))
                throw new Rebuild("unreported-change");
        }
        foreach (var row in after.Rows)
            if (!old.ContainsKey(row.Id) && (row.Directory || (Flags(row) & Structural) != Create))
                throw new Rebuild("unproven-create");
        foreach (var key in events.Keys)
            if (!(old.TryGetValue(key.Id, out var first) && !first.Directory && first.Parent == key.Parent && first.Name == key.Name) &&
                !(current.TryGetValue(key.Id, out var last) && !last.Directory && last.Parent == key.Parent && last.Name == key.Name))
                throw new Rebuild("foreign-event");
    }

    private uint Flags(Row row) => events.GetValueOrDefault((row.Id, row.Parent, row.Name));
}
