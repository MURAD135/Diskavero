using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Masaha.Core;

namespace Masaha.MftLab;

// Nothing outside the lab receives a path, record, security descriptor, volume
// identifier or resident file contents. Failure never supplies a partial total.
internal sealed record ImageResult(Issue Issue, int? Slots = null, int? Fragments = null,
    int? Files = null, int? Folders = null, long? Logical = null, long? Counted = null,
    int? Resident = null, long? ResidentCapacity = null, long? DataClusterBytes = null,
    int? Sparse = null, int? Compressed = null, string? ProjectionHash = null)
{
    internal int VerifiedReads {get;init;}
}

internal sealed partial class MftSource
{
    // Only two reviewed, non-personal test fixtures. No general disk image reader.
    internal const int ImageLength = 2 * 1024 * 1024;
    internal const string ImageDigest = "E3612C182B8010E3599B5EB93BFF427C7D824E85BDC2DDBE46E378E3BA814EB9";
    internal const int ArchiveLength = 1_237_941;
    internal const string ArchiveDigest = "5D79E77C896F87496FCB1FD5A4DCA10F217614F4D1D774A9D38FAFA7167DE41A";
    private const int DecodedLength = 133_103_616;
    internal const string DecodedDigest = "BE5061D3B3D24139B31596216E0A3A240BFABD8908C61FE8811F3C363D5C75D5";
    private const int Sector = 512, Block = FileRecord.RecordBytes;
    private int residentFiles;
    private long residentBytes, dataClusterBytes;

    private static ushort Word(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b[at..]);
    private static uint Dword(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);
    private static ulong Qword(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt64LittleEndian(b[at..]);

    internal static ImageResult InspectImage(ReadOnlySpan<byte> input, bool windows = false,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (input.Length != (windows ? ArchiveLength : ImageLength)) return new ImageResult(Issue.Unsupported);
        // Copy before authenticating so even a concurrently replaced caller buffer
        // cannot change the accepted data during parsing.
        byte[] copy = input.ToArray();
        try
        {
            if (Convert.ToHexString(SHA256.HashData(copy)) != (windows ? ArchiveDigest : ImageDigest))
                return new ImageResult(Issue.Conflict);
            if (!windows) return InspectPinned(copy, false, token);

            token.ThrowIfCancellationRequested();
            byte[] decoded = new byte[DecodedLength];
            try
            {
                using var source = new MemoryStream(copy, writable: false);
                using var decoder = new GZipStream(source, CompressionMode.Decompress);
                for (int at = 0; at < decoded.Length; at += 1 << 20)
                {
                    token.ThrowIfCancellationRequested();
                    decoder.ReadExactly(decoded, at, Math.Min(1 << 20, decoded.Length - at));
                }
                Reject.Require(decoder.ReadByte() == -1 &&
                    Convert.ToHexString(SHA256.HashData(decoded)) == DecodedDigest);
                return InspectPinned(decoded, true, token);
            }
            finally { CryptographicOperations.ZeroMemory(decoded); }
        }
        catch (Reject error) { return new ImageResult(error.Reason); }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
        { return new ImageResult(Issue.Conflict); }
        catch (OverflowException) { return new ImageResult(Issue.Overflow); }
        finally { CryptographicOperations.ZeroMemory(copy); }
    }

    private static ImageResult InspectPinned(ReadOnlySpan<byte> image, bool windows, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Reject.Require(image[..Sector].SequenceEqual(image[^Sector..]) &&
            image.Slice(3, 8).SequenceEqual("NTFS    "u8) && Word(image, 510) == 0xaa55 &&
            Word(image, 11) == Sector && image[13] == (windows ? 8 : 1) &&
            image[64] == (windows ? 246 : 2), Issue.Unsupported); // -10 => 2^10 or 2 sectors
        int sectors = checked((int)Qword(image, 40));
        Reject.Require(sectors == image.Length / Sector - 1);
        int clusters = sectors / image[13], cluster = Sector * image[13];
        int mirrored = (4 * Block) / cluster;
        ulong volumeSerial = Qword(image, 72);
        int first = checked((int)Qword(image, 48)), mirror = checked((int)Qword(image, 56));
        Reject.Require(volumeSerial != 0 && first > 0 && mirror > 0 &&
            first <= clusters - mirrored && mirror <= clusters - mirrored && Math.Abs(first - mirror) >= mirrored);
        var head = image.Slice(first * cluster, Block).ToArray();
        VerifyHeader(head, 0, directory: false);
        var data = MetadataExtent(Pick(head, 0x80), cluster);
        var map = MetadataExtent(Pick(head, 0xb0), cluster);
        Reject.Require(data.Runs[0].Start == first && data.Logical % Block == 0 &&
            data.Logical / Block is >= 68 and <= MaxRecords);
        int slots = checked((int)(data.Logical / Block));
        Reject.Require(map.Logical >= (slots + 7) / 8 &&
            (windows ? map.Logical == 4104 : map.Logical <= MaxRecords / 8));
        // Each run list is interpreted in virtual order. No assumption of a
        // contiguous MFT, even for a very small image.
        var claimed = new HashSet<int>();
        var table = Gather(image, data, clusters, cluster, claimed);
        var bitmap = Gather(image, map, clusters, cluster, claimed);
        try
        {
            Reject.Require(table.AsSpan(0, 4 * Block).SequenceEqual(image.Slice(mirror * cluster, 4 * Block)));
            var version = table.AsSpan(3 * Block, Block).ToArray();
            VerifyHeader(version, 3, directory: false);
            var info = Pick(version, 0x70);
            int value = Word(info, 20);
            Reject.Require(info[8] == 0 && info[9] == 0 && Dword(info, 16) == 12 &&
                value >= 24 && value <= info.Length - 12 && info[value + 8] == 3 &&
                info[value + 9] == 1 && Word(info, value + 10) == (windows ? 0x80 : 0), Issue.Unsupported);
            var root = table.AsSpan(5 * Block, Block).ToArray();
            VerifyHeader(root, 5, directory: true);
            ulong reference = ((ulong)Word(root, 16) << 48) | 5UL;
            Reject.Require(IsUsed(bitmap, 0) && IsUsed(bitmap, 3) && IsUsed(bitmap, 5));

            // Only the records from the two upstream test workloads. These
            // offsets must never be generalized to arbitrary volumes.
            int begin = windows ? 38 : 64, end = windows ? 68 : slots;
            var samples = new List<Frame>(end - begin);
            try
            {
                for (int i = begin; i < end; ++i)
                {
                    token.ThrowIfCancellationRequested();
                    var row = table.AsSpan(i * Block, Block);
                    bool active = IsUsed(bitmap, i);
                    Reject.Require(active == ((Word(row, 22) & 1) != 0));
                    if (active) samples.Add(new Frame((uint)i, row.ToArray(), Qword(row, 8)));
                }
                // Compare again in reverse ordinal order using the original image,
                // independent of the sequential gather and its table cursor.
                for(int n=samples.Count-1;n>=0;n--)
                {
                    token.ThrowIfCancellationRequested();
                    var sample=samples[n];
                    RecordMap.Verify(image,cluster,data.Runs,(int)sample.Ordinal,sample.Bytes);
                }
                for (int i = slots; i < bitmap.Length * 8; ++i) Reject.Require(!IsUsed(bitmap, i));
                var reader = new MftSource(samples.ToArray(), volumeSerial, reference)
                    { ImageClusters = clusters, ImageClusterSize = cluster };
                var result = new Scanner(reader).Scan(OfflineRoot, token);
                token.ThrowIfCancellationRequested();
                Reject.Require(!result.Cancelled && !result.Root.Partial && result.Issues == 0 &&
                    result.Root.Counted.HasValue && result.Root.Counted == result.Root.Allocated &&
                    result.Root.Counted == checked(reader.residentBytes + reader.dataClusterBytes),
                    result.Root.Issue == Issue.None ? Issue.Conflict : result.Root.Issue);
                return new ImageResult(Issue.None, slots, data.Runs.Count, result.Files, result.Folders,
                    result.Root.Logical, result.Root.Counted, reader.residentFiles, reader.residentBytes,
                    reader.dataClusterBytes, result.Nodes.Count(n => n.Attributes.HasFlag(FileAttributes.SparseFile)),
                    result.Nodes.Count(n => !n.IsDirectory && n.Attributes.HasFlag(FileAttributes.Compressed)),
                    Projection(result, windows)) {VerifiedReads=samples.Count};
            }
            finally { foreach (var frame in samples) CryptographicOperations.ZeroMemory(frame.Bytes); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(table);
            CryptographicOperations.ZeroMemory(bitmap);
        }
    }

    private static bool IsUsed(byte[] bitmap, int bit) => (bitmap[bit / 8] & (1 << (bit % 8))) != 0;

    private static void VerifyHeader(Span<byte> record, uint ordinal, bool directory)
    {
        FileRecord.Restore(record);
        Reject.Require(Word(record, 22) == (directory ? 3 : 1) &&
            Word(record, 16) != 0 && Dword(record, 44) == ordinal && Qword(record, 32) == 0);
    }

    private static ReadOnlySpan<byte> Pick(ReadOnlySpan<byte> page, uint type)
    {
        int used = checked((int)Dword(page, 24));
        ReadOnlySpan<byte> found = default;
        for (int p = Word(page, 20); p <= used - 8;)
        {
            uint kind = Dword(page, p);
            if (kind == uint.MaxValue)
            {
                Reject.Require(p + 8 == used && !found.IsEmpty);
                return found;
            }
            Reject.Require(kind != 0x20, Issue.Unsupported); // no bootstrap attribute-list recursion
            int length = checked((int)Dword(page, p + 4));
            Reject.Require(length >= 24 && length % 8 == 0 && length <= used - p);
            if (kind == type)
            {
                Reject.Require(found.IsEmpty);
                found = page.Slice(p, length);
            }
            p += length;
        }
        throw new Reject(Issue.Conflict);
    }

    private static Extent MetadataExtent(ReadOnlySpan<byte> row, int cluster)
    {
        Reject.Require(row.Length >= 64 && row[8] == 1 && row[9] == 0 && Word(row, 12) == 0);
        var attr = FileRecord.DecodeExtent(row, Word(row, 32), 0);
        Reject.Require(attr.First == 0 && attr.Runs.Count > 0 &&
            attr.Mapped == checked((attr.Last + 1) * cluster) &&
            attr.Logical == checked((long)Qword(row, 56)));
        return attr;
    }

    private static byte[] Gather(ReadOnlySpan<byte> image, Extent stream, int clusters, int cluster,
        HashSet<int> claimed)
    {
        var result = new byte[checked((int)stream.Logical)];
        int copied = 0;
        foreach (var (first, end) in stream.Runs)
        {
            Reject.Require(0 < first && first < end && end <= clusters);
            for (int index = (int)first; index < end; ++index)
            {
                Reject.Require(claimed.Add(index));
                int bytes = Math.Min(cluster, result.Length - copied);
                if (bytes > 0)
                    image.Slice(index * cluster, bytes).CopyTo(result.AsSpan(copied));
                copied += bytes;
            }
        }
        Reject.Require(copied == result.Length);
        return result;
    }

    private static string Projection(Snapshot scan, bool windows)
    {
        var rows = scan.Nodes.Skip(1).Where(n => !windows || !n.IsDirectory).Select(n =>
        {
            string relative = n.Path[(OfflineRoot.Length + 1)..].Replace('\\', '/');
            if (windows) return string.Create(CultureInfo.InvariantCulture, $"{relative}|{n.Logical}");
            string kind = n.IsDirectory ? "D" : "F";
            return string.Create(CultureInfo.InvariantCulture, $"{relative}|{kind}|{n.Logical}|{n.Allocated}");
        }).Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', rows))));
    }
}
