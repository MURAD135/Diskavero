using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Masaha.Core;

/// <summary>Export is explicit and never overwrites an existing file or named stream.</summary>
public static class Report
{
    public static void Write(string path, Snapshot scan, bool redact, bool json)
    {
        string full = Path.GetFullPath(path);
        if (!Path.GetExtension(full).Equals(json ? ".json" : ".csv", StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(full) || full.StartsWith(@"\\", StringComparison.Ordinal) ||
            full.AsSpan(2).Contains(':'))
            throw new IOException("Invalid report destination.");
        if (new DriveInfo(Path.GetPathRoot(full)!).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("A local volume is required.");
        var ancestors = new Stack<DirectoryInfo>();
        for (var dir = Directory.GetParent(full); dir != null; dir = dir.Parent) ancestors.Push(dir);
        while (ancestors.TryPop(out var dir))
        {
            const FileAttributes recall = (FileAttributes)(0x40000 | 0x400000);
            if ((File.GetAttributes(dir.FullName) & (FileAttributes.ReparsePoint | FileAttributes.Offline | recall)) != 0)
                throw new IOException("Choose a local folder without redirections.");
        }
        using var output = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
        if (json) WriteJson(output, scan, redact);
        else WriteCsv(output, scan, redact);
        output.Flush(true);
    }

    private static void WriteJson(Stream stream, Snapshot scan, bool redact)
    {
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        writer.WriteNumber("schema", 2);
        writer.WriteString("unit", "byte");
        writer.WriteString("application",Identity.Product);
        writer.WriteString("version",typeof(Report).Assembly.GetName().Version?.ToString());
        writer.WriteString("informationalVersion",System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(Report).Assembly.Location).ProductVersion);
        writer.WriteString("developer",Identity.Author);
        writer.WriteString("softwareCopyright",Identity.Copyright);
        writer.WriteString("requested",scan.Requested.ToString());
        writer.WriteString("engine",scan.Engine.ToString());
        writer.WriteBoolean("labUnavailable",scan.LabUnavailable);
        writer.WriteString("fallback",scan.Fallback.ToString());
        writer.WriteNumber("measuredFiles",scan.Measured);
        writer.WriteNumber("unmeasuredFiles",scan.Coverage.Unmeasured);
        writer.WriteNumber("cloudDirectoryZeroHints",scan.Coverage.CloudZeroHints);
        writer.WriteNumber("cloudDirectoryPositiveHints",scan.Coverage.CloudPositiveHints);
        writer.WriteStartArray("coverageByReason");
        foreach(var reason in scan.Coverage.Reasons)
        {
            var c=scan.Coverage[reason];
            writer.WriteStartObject();
            writer.WriteString("reason",reason.ToString());
            writer.WriteNumber("files",c.Files);
            writer.WriteNumber("folders",c.Folders);
            writer.WriteNumber("knownLengths",c.KnownLengths);
            writer.WriteString("knownLogicalBytes",c.KnownLengths==0 ? null : c.Logical.ToString(CultureInfo.InvariantCulture));
            writer.WriteNumber("knownAllocations",c.KnownAllocations);
            writer.WriteString("knownAllocatedBytes",c.KnownAllocations==0 ? null : c.Allocated.ToString(CultureInfo.InvariantCulture));
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteBoolean("defaultStreamOnly", true);
        writer.WriteBoolean("redacted", redact);
        writer.WriteBoolean("cancelled", scan.Cancelled);
        writer.WriteNumber("issues", scan.Issues);
        writer.WriteNumber("files", scan.Files);
        writer.WriteNumber("folders", scan.Folders);
        writer.WriteString("attribution", "first-observed-in-scope");
        writer.WritePropertyName("root");
        WriteRow(scan.Root);
        writer.WriteStartArray("entries");
        foreach (Node n in scan.Nodes)
        {
            if (n == scan.Root) continue;
            WriteRow(n);
            if (writer.BytesPending >= 65536) writer.Flush();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();

        void WriteRow(Node node)
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", node.Id);
            if (node.Parent != null) writer.WriteNumber("parent", node.Parent.Id);
            writer.WriteBoolean("directory", node.IsDirectory);
            if (!redact)
            {
                writer.WriteString("name", node.Name);
                writer.WriteString("path", node.Path);
                if (node.ModifiedUtc is DateTime time) writer.WriteString("modifiedUtc", time);
            }
            if (node.Owner != null) writer.WriteNumber("owner", node.Owner.Id);
            if (node.Links > 0) writer.WriteNumber("links", node.Links);
            Number("logical", node.Logical);
            Number("allocated", node.Allocated);
            Number("counted", node.Counted);
            writer.WriteBoolean("partial", node.Partial);
            writer.WriteString("issue", node.Issue.ToString());
            writer.WriteString("countedQuality", node.CountedQuality.ToString());
            writer.WriteEndObject();
        }

        void Number(string key, long? n)
        {
            if (n is long value) writer.WriteNumber(key, value);
            else writer.WriteNull(key);
        }
    }

    private static string Literal(string text)
    {
        string value = text.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
        string first = value.TrimStart();
        if (first.Length > 0 && "=+-@＝＋－＠".Contains(first[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private static void WriteCsv(Stream stream, Snapshot scan, bool redact)
    {
        using var output = new StreamWriter(stream, new UTF8Encoding(true), 65536, true);
        output.WriteLine("Id,Parent,Directory,Name,Path,LogicalBytes,AllocatedBytes,CountedBytes,Owner,Links,ModifiedUTC,Issue,Partial,ScanPartial,Cancelled,Application,Developer,SoftwareCopyright,Engine");
        foreach (Node n in scan.Nodes)
        {
            // A failed/empty scan still needs one record to carry its coverage state.
            if (n == scan.Root && scan.Nodes.Count > 1) continue;
            string name = redact ? "" : Literal(n.Name);
            string path = redact ? "" : Literal(n.Path);
            string? date = redact ? "" : n.ModifiedUtc?.ToString("O", CultureInfo.InvariantCulture);
            output.WriteLine(FormattableString.Invariant($"{n.Id},{n.Parent?.Id},{n.IsDirectory},{name},{path},{n.Logical},{n.Allocated},{n.Counted},{n.Owner?.Id},{(n.Links == 0 ? null : (uint?)n.Links)},{date},{n.Issue},{n.Partial},{scan.Root.Partial},{scan.Cancelled},{Identity.Product},{Identity.Author},{Identity.Copyright},{scan.Engine}"));
        }
    }
}
