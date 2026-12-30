using System.Text;
using Masaha.Core;

namespace Masaha.MftLab;

// This experimental adapter has no device, file or volume API. Its only caller is
// MftChecks. Fixed logical roots label either sample, never OS inputs.
internal sealed partial class MftSource(Frame[] frames, ulong volume, ulong anchor) : ISource
{
    internal const string Root = @"Q:\SyntheticMft";
    private const string OfflineRoot = @"Q:\ArchivedMft";
    private int ImageClusters { get; init; }
    private int ImageClusterSize { get; init; } = FileRecord.Cluster;
    private string Label => ImageClusters == 0 ? Root : OfflineRoot;
    internal const int MaxRecords = 16_384;
    private const int MaxRows = 32_768, MaxPathChars = 4_194_304;

    public IEnumerable<Observation> Read(string root, CancellationToken token)
    {
        Issue reason;
        try
        {
            token.ThrowIfCancellationRequested();
            Reject.Require(root == Label && volume != 0 && anchor >> 48 != 0 &&
                (anchor & 0x0000ffffffffffff) != 0, Issue.Unsupported);
            return Build(token);
        }
        catch (Reject rejected) { reason = rejected.Reason; }
        catch (DecoderFallbackException) { reason = Issue.Conflict; }
        catch (OverflowException) { reason = Issue.Overflow; }
        // Batch integrity comes first. Never publish names or a subtotal from a
        // partially validated graph after an orphan, torn write or identity change.
        return [new Observation(root, true, Issue: reason)];
    }

    private List<Observation> Build(CancellationToken token)
    {
        Reject.Require(frames.Length is > 0 and <= MaxRecords, Issue.Unsupported);
        var slots = new HashSet<ulong> { anchor & 0x0000ffffffffffff };
        var bases = new Dictionary<ulong, Segment>();
        var extensions = new List<Segment>();
        foreach (Frame frame in frames)
        {
            token.ThrowIfCancellationRequested();
            Reject.Require(slots.Add(frame.Ordinal), Issue.Changed);
            var segment = FileRecord.Parse(frame, ImageClusters);
            if (segment == null) continue;
            if (segment.Owner == 0) bases.Add(segment.Reference, segment);
            else extensions.Add(segment);
        }
        foreach (var part in extensions)
        {
            token.ThrowIfCancellationRequested();
            if (!bases.TryGetValue(part.Owner, out var owner)) throw new Reject(Issue.Changed);
            Reject.Require(owner.Index != null && part.Links == 0 && part.Directory == owner.Directory &&
                part.Attributes == null && part.Tag == null && part.Fields.Count > 0 &&
                owner.Fields.Count + part.Fields.Count <= owner.Index!.Count + 1);
            owner.Fields.AddRange(part.Fields);
            owner.Names.AddRange(part.Names);
            owner.Data.AddRange(part.Data);
        }

        var children = new Dictionary<ulong, List<(string Name, Segment Entry, Issue State)>>();
        var namespaces = new Dictionary<ulong, HashSet<string>>();
        int links = 0;
        foreach (var item in bases.Values)
        {
            token.ThrowIfCancellationRequested();
            var state = Validate(item, ImageClusterSize);
            if (ImageClusters != 0 && !item.Directory)
            {
                Reject.Require(state == Issue.None && item.Data.Count == 1, Issue.Unsupported);
                if (item.Data[0].Resident)
                {
                    ++residentFiles;
                    residentBytes += item.Data[0].Allocated;
                }
                else
                {
                    foreach (var (start, end) in item.Data[0].Runs)
                        dataClusterBytes += (end - start) * ImageClusterSize;
                }
            }
            int count = 0;
            foreach (var link in item.Names)
            {
                // Suppressing a DOS alias must not hide a collision, either with
                // another alias or a visible name of a different file.
                if (!namespaces.TryGetValue(link.Parent, out var seen))
                    namespaces.Add(link.Parent, seen = new(StringComparer.OrdinalIgnoreCase));
                Reject.Require(seen.Add(link.Name));
                if (link.Namespace == 2)
                {
                    Reject.Require(item.Names.Count(n => n.Parent == link.Parent && n.Namespace == 1) == 1);
                    Reject.Require(item.Names.Count(n => n.Parent == link.Parent && n.Namespace == 2) == 1,
                        Issue.Unsupported);
                    continue;
                }
                if (link.Parent != anchor)
                {
                    if (!bases.TryGetValue(link.Parent, out var parent)) throw new Reject(Issue.Changed);
                    Reject.Require(parent.Directory && parent.Tag == null);
                }
                if (!children.TryGetValue(link.Parent, out var names)) children.Add(link.Parent, names = []);
                names.Add((link.Name, item, state));
                ++count;
                Reject.Require(++links <= MaxRows, Issue.Unsupported);
            }
            Reject.Require(count > 0 && count == item.Links && (!item.Directory || count == 1));
        }

        var ready = new List<Observation>(links);
        var folders = new Queue<(ulong Reference, string Path)>();
        folders.Enqueue((anchor, Label));
        int totalChars = 0;
        while (folders.TryDequeue(out var parent))
        {
            if (!children.TryGetValue(parent.Reference, out var names)) continue;
            foreach (var (name, item, state) in names)
            {
                token.ThrowIfCancellationRequested();
                int length = parent.Path.Length + 1 + name.Length;
                totalChars += length;
                Reject.Require(length <= 32767 && totalChars <= MaxPathChars, Issue.Unsupported);
                string path = Path.Join(parent.Path, name);
                FileAttributes attributes = item.Attributes!.Value;
                if (item.Directory)
                {
                    ready.Add(new Observation(path, true, ModifiedUtc: item.Modified,
                        Issue: state, Attributes: attributes | FileAttributes.Directory));
                    if (state == Issue.None) folders.Enqueue((item.Reference, path));
                }
                else
                {
                    var metric = item.Data.Count == 0 ? null : item.Data[0];
                    ready.Add(state == Issue.None
                        ? new Observation(path, false, metric!.Logical, metric.Allocated,
                            new FileKey(volume, item.Reference, 0), item.Links, item.Modified, state, attributes)
                        : new Observation(path, false, state == Issue.Cloud ? metric?.Logical : null,
                            ModifiedUtc: item.Modified, Issue: state, Attributes: attributes));
                }
            }
        }
        Reject.Require(ready.Count == links); // unreachable directory cycle or skipped ancestor
        return ready;
    }

    internal static Issue Validate(Segment item, int bytesPerCluster)
    {
        if (item.Index != null)
        {
            var required = new HashSet<Field>(item.Index);
            Reject.Require(required.Count == item.Index.Count);
            foreach (var field in item.Fields)
                if (field.Type != 0x20) Reject.Require(required.Remove(field));
            Reject.Require(required.Count == 0);
        }
        if (item.Attributes is not FileAttributes attributes) throw new Reject(Issue.Conflict);
        Reject.Require(!attributes.HasFlag(FileAttributes.Encrypted), Issue.Unsupported);
        Reject.Require(attributes.HasFlag(FileAttributes.ReparsePoint) == item.Tag.HasValue);
        var state = Classify(attributes, item.Tag);
        if (item.Directory)
        {
            Reject.Require(item.Data.Count == 0, Issue.Unsupported);
            return state;
        }
        Reject.Require((attributes & FileAttributes.Directory) == 0);
        if (item.Data.Count == 0)
        {
            Reject.Require(state != Issue.None, Issue.Unsupported);
            return state;
        }

        item.Data.Sort((a, b) => a.First.CompareTo(b.First));
        var first = item.Data[0];
        Reject.Require(first.First == 0);
        Reject.Require(attributes.HasFlag(FileAttributes.SparseFile) == ((first.Flags & 0x8000) != 0) &&
            attributes.HasFlag(FileAttributes.Compressed) == ((first.Flags & 1) != 0), Issue.Unsupported);
        if (first.Resident)
        {
            Reject.Require(item.Data.Count == 1);
            return state;
        }
        long next = 0, used = 0;
        var runs = new List<(long Start, long End)>();
        foreach (var extent in item.Data)
        {
            Reject.Require(extent.Last!=-1 || item.Data.Count==1);
            Reject.Require(!extent.Resident && extent.First == next &&
                extent.Flags == first.Flags && extent.Unit == first.Unit);
            next = checked(extent.Last + 1);
            runs.AddRange(extent.Runs);
        }
        runs.Sort((a, b) => a.Start.CompareTo(b.Start));
        long previousEnd = 0;
        foreach (var (start, end) in runs)
        {
            Reject.Require(start >= previousEnd);
            used = checked(used + (end - start));
            previousEnd = end;
        }
        Reject.Require(first.Mapped == checked(next * bytesPerCluster) &&
            first.Allocated == checked(used * bytesPerCluster));
        return state;
    }

    private static Issue Classify(FileAttributes attributes, uint? tag) => tag switch
    {
        0xA0000003 => Issue.Mount,
        0xA000000C => Issue.Link,
        0x80000021 or 0x80000015 => Issue.Cloud,
        uint value when (value & ~0xf000u) == 0x9000001a => Issue.Cloud,
        _ when (attributes & (FileAttributes.Offline | (FileAttributes)0x440000)) != 0 => Issue.Cloud,
        not null => Issue.Reparse,
        _ => Issue.None
    };
}
