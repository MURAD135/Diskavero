using System.Buffers.Binary;
using System.Text;
using Masaha.Core;

namespace Masaha.MftLab;

// The synthetic fixture supplies a second stamp. The immutable offline image
// uses its exact, pinned digest as the integrity boundary, not a live LSN check.
internal readonly record struct Frame(uint Ordinal, byte[] Bytes, ulong VerifiedLsn);
internal readonly record struct Link(ulong Parent, string Name, byte Namespace);
internal readonly record struct Field(uint Type, ushort Instance, string Stream, long Vcn, ulong Reference);
internal sealed record Extent(long First, long Last, long Logical, long Allocated, long Mapped,
    ushort Flags, byte Unit, bool Resident, List<(long Start, long End)> Runs);

internal sealed class Segment(ulong reference, ulong owner, ushort links, bool directory)
{
    public readonly ulong Reference = reference, Owner = owner;
    public readonly ushort Links = links;
    public readonly bool Directory = directory;
    public readonly List<Link> Names = [];
    public readonly List<Field> Fields = [];
    public readonly List<Extent> Data = [];
    public List<Field>? Index;
    public FileAttributes? Attributes;
    public DateTime? Modified;
    public uint? Tag;
}

internal sealed class Reject(Issue reason) : Exception
{
    public readonly Issue Reason = reason;
    public static void Require(bool valid, Issue issue = Issue.Conflict)
    {
        if (!valid) throw new Reject(issue);
    }
}

// A restricted NTFS 3.1 profile. No volume access, content reads or callbacks.
internal static class FileRecord
{
    private const uint Standard = 0x10, ListType = 0x20, FileName = 0x30, Data = 0x80,
        IndexRoot = 0x90, Reparse = 0xc0;
    public const int RecordBytes = 1024, Cluster = 4096;
    private const int Stride = 512;
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);
    private static ushort U16(ReadOnlySpan<byte> row, int i) => BinaryPrimitives.ReadUInt16LittleEndian(row[i..]);
    private static uint U32(ReadOnlySpan<byte> row, int i) => BinaryPrimitives.ReadUInt32LittleEndian(row[i..]);
    private static ulong U64(ReadOnlySpan<byte> row, int i) => BinaryPrimitives.ReadUInt64LittleEndian(row[i..]);
    private static long I64(ReadOnlySpan<byte> row, int i) => BinaryPrimitives.ReadInt64LittleEndian(row[i..]);
    private static int Length(ReadOnlySpan<byte> row, int i) => checked((int)U32(row, i));

    internal static (int First, int Used) Restore(Span<byte> page)
    {
        Reject.Require(page.Length == RecordBytes && page[..4].SequenceEqual("FILE"u8));
        int first = U16(page, 20), used = Length(page, 24), usa = U16(page, 4);
        Reject.Require(U32(page, 28) == RecordBytes && used <= RecordBytes && used % 8 == 0 &&
            first % 8 == 0 && first + 8 <= used && usa >= 48 && usa % 2 == 0 &&
            usa + 6 <= first && usa + 6 <= Stride - 2 && U16(page, 6) == 3);
        ushort marker = U16(page, usa);
        Reject.Require(marker is > 0 and < ushort.MaxValue);
        for (int sector = 1; sector <= 2; ++sector)
        {
            int tail = sector * Stride - 2;
            Reject.Require(U16(page, tail) == marker);
            page.Slice(usa + sector * 2, 2).CopyTo(page[tail..]);
        }

        return (first, used);
    }

    public static Segment? Parse(Frame frame, int imageClusters = 0)
    {
        Reject.Require(frame.Bytes is { Length: RecordBytes });
        Span<byte> page = stackalloc byte[RecordBytes];
        frame.Bytes.AsSpan().CopyTo(page);
        var (first, used) = Restore(page);
        int flags = U16(page, 22);
        if ((flags & 1) == 0) return null; // deleted slot, never inspect former names
        Reject.Require((flags & ~3) == 0, Issue.Unsupported);
        Reject.Require(frame.Ordinal > 0 && U32(page, 44) == frame.Ordinal &&
            U64(page, 8) == frame.VerifiedLsn, Issue.Changed);
        ushort sequence = U16(page, 16);
        Reject.Require(sequence != 0, Issue.Unsupported);
        var result = new Segment(((ulong)sequence << 48) | frame.Ordinal, U64(page, 32),
            U16(page, 18), (flags & 2) != 0);
        var seen = new HashSet<ushort>();
        for (int p = first; p <= used - 8;)
        {
            uint type = U32(page, p);
            if (type == uint.MaxValue)
            {
                Reject.Require(p + 8 == used);
                return result;
            }
            int size = Length(page, p + 4);
            Reject.Require(size >= 24 && size % 8 == 0 && size <= used - p);
            var attribute = page.Slice(p, size);
            Reject.Require(seen.Add(U16(attribute, 14)));
            ParseAttribute(attribute, type, result, imageClusters);
            p += size;
        }
        throw new Reject(Issue.Conflict); // missing terminator
    }

    private static string Text(ReadOnlySpan<byte> row, int start, int characters)
    {
        Reject.Require(characters > 0 && start <= row.Length - characters * 2);
        string value = Utf16.GetString(row.Slice(start, characters * 2));
        Reject.Require(value is not ("." or "..") && value.AsSpan().IndexOfAny("\\/:\0<>\"|?*") < 0 &&
            !value.Any(char.IsControl) && !value.EndsWith('.') && !value.EndsWith(' '), Issue.Unsupported);
        return value;
    }

    private static void ParseAttribute(ReadOnlySpan<byte> row, uint type, Segment segment, int imageClusters)
    {
        bool archived = imageClusters > 0;
        Reject.Require(row[8] <= 1);
        bool external = row[8] == 1;
        int chars = row[9], offset = U16(row, 10);
        ushort flags = U16(row, 12);
        Reject.Require(flags is 0 or 1 or 0x8000 || archived && external && type == Data &&
            flags == 0x8001, Issue.Unsupported);
        int header = external ? (flags == 0 ? 64 : 72) : 24;
        Reject.Require(row.Length >= header && (chars == 0 || offset >= header && offset % 2 == 0));
        string stream = chars == 0 ? "" : Text(row, offset, chars);
        int start = U16(row, external ? 32 : 20);
        Reject.Require(start >= header && start <= row.Length && start % 8 == 0 &&
            (chars == 0 || start >= offset + chars * 2));
        segment.Fields.Add(new Field(type, U16(row, 14), stream, external ? I64(row, 16) : 0, segment.Reference));
        if (external)
        {
            bool directoryIndex = archived && segment.Directory && type == 0xa0 && stream == "$I30" && flags == 0;
            Reject.Require(type == Data || directoryIndex, Issue.Unsupported);
            var extent = DecodeExtent(row, start, flags);
            if (archived)
                Reject.Require(extent.Runs.All(run => run.End <= imageClusters));
            if (directoryIndex) return; // metadata only, never add index storage to file totals
            if (chars == 0) segment.Data.Add(extent); // ADS never contribute bytes
            return;
        }

        int valueSize = Length(row, 16);
        bool compressedIndex = archived && segment.Directory && type == IndexRoot && flags == 1;
        Reject.Require((flags == 0 || compressedIndex) && valueSize <= row.Length - start);
        var value = row.Slice(start, valueSize);
        Reject.Require(chars == 0 || type is Data or IndexRoot || archived && type == 0xb0, Issue.Unsupported);
        switch (type)
        {
            case Standard:
                Reject.Require(segment.Attributes == null && (value.Length == 72 || archived && value.Length == 48));
                long ticks = I64(value, 8);
                Reject.Require(ticks is >= 0 and <= 2650467743999999999L);
                segment.Modified = ticks == 0 ? null : DateTime.FromFileTimeUtc(ticks);
                segment.Attributes = (FileAttributes)U32(value, 32);
                break;
            case FileName:
                Reject.Require(value.Length >= 66 && value.Length == 66 + value[64] * 2 && value[65] <= 3);
                // Offsets 40 and 48 duplicate stale sizes. Never use them for accounting.
                segment.Names.Add(new Link(U64(value, 0), Text(value, 66, value[64]), value[65]));
                break;
            case Data:
                if (chars != 0) break;
                int capacity = row.Length - start;
                // Require canonical 8-byte storage. Extra slack needs an independent reading.
                Reject.Require(capacity == (valueSize + 7 & ~7), Issue.Unsupported);
                segment.Data.Add(new Extent(0, 0, valueSize, capacity, 0, 0, 0, true, []));
                break;
            case ListType:
                Reject.Require(segment.Index == null && segment.Owner == 0);
                segment.Index = DecodeList(value);
                break;
            case Reparse:
                Reject.Require(segment.Tag == null && value.Length >= 8 && U16(value, 4) == value.Length - 8);
                segment.Tag = U32(value, 0);
                Reject.Require(segment.Tag != 0);
                break;
            case IndexRoot:
                // Directory relationships come from FILE_NAME, not index key copies.
                Reject.Require(segment.Directory && stream == "$I30" && value.Length >= 32 &&
                    U32(value, 0) == FileName, Issue.Unsupported);
                break;
            case 0x50 when archived:
                // The pinned fixture's resident security descriptor has no bearing
                // on size. Never interpret its presence as permission to read a path.
                Reject.Require(value.Length >= 20);
                break;
            case 0xb0 when archived:
                Reject.Require(segment.Directory && stream == "$I30" && value.Length > 0);
                break;
            default: throw new Reject(Issue.Unsupported);
        }
    }

    private static List<Field> DecodeList(ReadOnlySpan<byte> input)
    {
        var result = new List<Field>();
        while (!input.IsEmpty)
        {
            Reject.Require(input.Length >= 26);
            int length = U16(input, 4);
            Reject.Require(length >= 26 && length <= input.Length && length % 8 == 0);
            int chars = input[6];
            Reject.Require(chars == 0 || input[7] >= 26 && input[7] % 2 == 0);
            string stream = chars == 0 ? "" : Text(input[..length], input[7], chars);
            var field = new Field(U32(input, 0), U16(input, 24), stream, I64(input, 8), U64(input, 16));
            Reject.Require(field.Type != ListType && (result.Count == 0 || field.Type >= result[^1].Type));
            result.Add(field);
            input = input[length..];
        }
        Reject.Require(result.Count > 0);
        return result;
    }

    internal static Extent DecodeExtent(ReadOnlySpan<byte> row, int start, ushort flags)
    {
        Reject.Require(start >= (flags == 0 ? 64 : 72) && start % 8 == 0 && start < row.Length);
        long first = I64(row, 16), last = I64(row, 24);
        if(first==0 && last==-1)
        {
            // NTFS can keep the nonresident form after truncating a stream to zero.
            // No mapping, initialized bytes, compression or slack are inferred.
            Reject.Require(U32(row,0)==Data && row[8]==1 && row[9]==0 && flags==0 &&
                U16(row,12)==0 && U16(row,32)==start && row[34]==0 && start<row.Length &&
                row[start]==0 && I64(row,40)==0 && I64(row,48)==0 && I64(row,56)==0);
            return new Extent(0,-1,0,0,0,0,0,false,[]);
        }
        Reject.Require(first >= 0 && last >= first && start < row.Length);
        byte unit = row[34];
        Reject.Require(flags switch
        {
            0 => unit == 0,
            1 or 0x8001 => unit == 4,
            _ => unit is 0 or 4
        }, Issue.Unsupported);
        var ranges = new List<(long Start, long End)>();
        long position = first, address = 0;
        int at = start;
        while (at < row.Length && row[at] != 0)
        {
            int descriptor = row[at++], count = descriptor & 15, delta = descriptor >> 4;
            Reject.Require(count is >= 1 and <= 8 && delta <= 8 && count + delta <= row.Length - at);
            long clusters = checked((long)Unpack(row.Slice(at, count)));
            Reject.Require(clusters > 0);
            at += count;
            position = checked(position + clusters);
            if (delta == 0) Reject.Require(flags != 0);
            else
            {
                ulong raw = Unpack(row.Slice(at, delta));
                int shift = (8 - delta) * 8;
                long signed = unchecked((long)(raw << shift)) >> shift;
                address = checked(address + signed);
                Reject.Require(address > 0);
                ranges.Add((address, checked(address + clusters)));
                at += delta;
            }
        }
        Reject.Require(at < row.Length && position == checked(last + 1));
        long logical = 0, allocated = 0, mapped = 0;
        if (first == 0)
        {
            mapped = I64(row, 40);
            logical = I64(row, 48);
            long initialized = I64(row, 56);
            allocated = flags == 0 ? mapped : I64(row, 64);
            Reject.Require(logical >= 0 && mapped >= logical && allocated >= 0 &&
                initialized >= 0 && initialized <= logical && allocated <= mapped);
        }
        return new Extent(first, last, logical, allocated, mapped, flags, unit, false, ranges);
    }

    private static ulong Unpack(ReadOnlySpan<byte> bytes)
    {
        ulong value = 0;
        for (int i = 0; i < bytes.Length; ++i) value |= (ulong)bytes[i] << (i * 8);
        return value;
    }
}
