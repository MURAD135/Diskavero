using System.Diagnostics;
using System.IO;
using Masaha.Core;

namespace Masaha.Desktop;

internal static class FileActions
{
    // Explorer receives a selection, never a verb for the file itself.
    public static void Reveal(Node entry)
    {
        var ancestors = new Stack<string>();
        for (string? path = entry.Path; path != null; path = Path.GetDirectoryName(path)) ancestors.Push(path);
        foreach (string path in ancestors)
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | (FileAttributes)0x440000)) != 0 ||
                path.EndsWith(' ') || path.EndsWith('.') || path.Contains('"')) throw new IOException();
        }
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        using var process = Process.Start(new ProcessStartInfo(explorer)
        {
            UseShellExecute = false, Arguments = "/select,\"" + entry.Path + "\""
        });
    }
}
