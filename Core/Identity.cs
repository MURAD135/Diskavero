using System.Reflection;
namespace Masaha.Core;

// The desktop, exports and compiled file metadata use Brand/Identity.props.
public static class Identity
{
    private static readonly Assembly Core=typeof(Identity).Assembly;
    private static readonly Dictionary<string,string?> Metadata=Core.GetCustomAttributes<AssemblyMetadataAttribute>()
        .ToDictionary(x=>x.Key,x=>x.Value);
    public static string Product {get;}=Core.GetCustomAttribute<AssemblyProductAttribute>()!.Product;
    public static string Author {get;}=Core.GetCustomAttribute<AssemblyCompanyAttribute>()!.Company;
    public static string Copyright {get;}=Core.GetCustomAttribute<AssemblyCopyrightAttribute>()!.Copyright;
    public static string ArabicProduct=>Metadata[nameof(ArabicProduct)]!;
    public static string ArabicAuthor=>Metadata[nameof(ArabicAuthor)]!;
    public static string ArabicCopyright=>Metadata[nameof(ArabicCopyright)]!;
    public static string Summary=>Metadata["ProductSummary"]!;
    public static string Tagline=>Metadata["ProductTagline"]!;
    public static string Profile=>Metadata["AuthorProfile"]!;
}
