using System.Globalization;

namespace Masaha.Core;

public static class Query
{
    public static bool Matches(Node node, Filter filter)
    {
        const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
        if (filter.Name.Length != 0 && !node.Name.Contains(filter.Name, cmp)) return false;
        if (filter.Extension.Length != 0 && (node.IsDirectory ||
            !Path.GetExtension(node.Name).AsSpan().TrimStart('.').Equals(filter.Extension.AsSpan().TrimStart('.'), cmp))) return false;
        if (filter.Min.HasValue && !(node.Logical >= filter.Min)) return false;
        if (filter.Max.HasValue && !(node.Logical <= filter.Max)) return false;
        if (filter.FromUtc.HasValue && !(node.ModifiedUtc >= filter.FromUtc)) return false;
        if (filter.UntilUtc.HasValue && !(node.ModifiedUtc < filter.UntilUtc)) return false;
        return filter.Path.Length == 0 || node.Path.Contains(filter.Path, cmp);
    }

    public static string Bytes(long? size)
    {
        if (size == null) return "—";
        decimal value = size.Value;
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
        int i = 0;
        while (Math.Abs(value) >= 1024 && i < units.Length - 1) { value /= 1024; i++; }
        return value.ToString("0.##", CultureInfo.InvariantCulture) + " " + units[i];
    }
    public static decimal? Share(long? bytes, long? total) => bytes.HasValue && total > 0
        ? 100m * bytes / total : null;
}
