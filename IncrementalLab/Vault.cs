using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Masaha.Core;
using Microsoft.Win32.SafeHandles;

namespace Masaha.IncrementalLab;

internal sealed class Vault : IDisposable
{
    // Default off. Callers opt into either memory or an authenticated lab-owned file,
    // provide a key out of band and retain their own copy if they want to reopen it.
    internal const int DefaultLimit = 2 * 1024 * 1024;
    private const int Tag = 16, Nonce = 12;
    private readonly int limit;
    private readonly byte[] key;
    private readonly Guid id;
    private FileStream? file;
    private byte[]? memory;
    private bool writable, empty, closed;
    internal bool Enabled => !closed && limit != 0;
    internal Guid Ticket => id;
    internal long Bytes => file?.Length ?? memory?.Length ?? 0;
    internal string? Location { get; }
    private Vault(int limit, byte[] key, Guid id, bool create, bool disk)
    {
        this.limit = limit; this.id = id;
        this.key = key.ToArray();
        writable = empty = create;
        if (!disk) return;
        Location = Path.Combine(TestScope.LocalDirectory(), "usn-index-" + id.ToString("N") + ".enc");
        var handle = CreateFileW(@"\\?\" + Location, 0xC0010000, 0, 0, create ? 1u : 3u, 0x00300080, 0);
        try
        {
            if (!handle.IsInvalid && WindowsNative.Query(handle, 0, out WindowsNative.Basic b) == Issue.None &&
                Native.Ordinary(b.Flags, false) &&
                WindowsNative.Query(handle, 1, out WindowsNative.Standard s) == Issue.None &&
                s.Links == 1 && s.Directory == 0 && s.DeletePending == 0)
            {
                file = new FileStream(handle, FileAccess.ReadWrite);
                return;
            }
            writable = empty = false;
        }
        finally { if (file == null) handle.Dispose(); }
    }

    internal static Vault Off() => new(0, [], Guid.Empty, false, false);
    internal static Vault Memory(int limit = DefaultLimit) =>
        new(Limit(limit), RandomNumberGenerator.GetBytes(32), Guid.NewGuid(), true, false);
    internal static Vault Local(byte[] key, int limit = DefaultLimit, Guid? reopen = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32 || reopen == Guid.Empty) throw new ArgumentException("Invalid private index parameters");
        return new Vault(Limit(limit), key, reopen ?? Guid.NewGuid(), !reopen.HasValue, true);
    }

    private static int Limit(int n) => n is >= 128 and <= 8 * 1048576 ? n :
        throw new ArgumentOutOfRangeException(nameof(n));

    internal IndexData? Load()
    {
        if (!Enabled || empty) return null;
        if (Bytes < Nonce + Tag || Bytes > limit) throw new Rebuild("invalid-index-size");
        var encrypted = memory ?? new byte[checked((int)Bytes)];
        if (file != null)
        {
            file.Position = 0;
            file.ReadExactly(encrypted);
        }
        byte[] plain = new byte[encrypted.Length - Nonce - Tag];
        try
        {
            using var aes = new AesGcm(key, Tag);
            aes.Decrypt(encrypted.AsSpan(0,Nonce), encrypted.AsSpan(Nonce + Tag),
                encrypted.AsSpan(Nonce,Tag), plain, id.ToByteArray());
            if (plain.Length == 0)
            {
                writable = empty = true;
                return null;
            }
            using var input = new MemoryStream(plain, false);
            using var reader = new BinaryReader(input, new UTF8Encoding(false,true));
            if (reader.ReadUInt32() != 0x3149534D) throw new Rebuild("index-version");
            var state = new JournalState(reader.ReadUInt64(), reader.ReadUInt64(),
                reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64());
            if (!Runner.Valid(state)) throw new Rebuild("invalid-index-cursor");
            ulong root = reader.ReadUInt64();
            long stamp = reader.ReadInt64();
            int count = reader.ReadInt32();
            if (root == 0 || stamp <= 0 || count is < 0 or > 8192) throw new Rebuild("invalid-index");
            var rows = new Row[count];
            for (int i = 0; i < count; i++)
            {
                var row = new Row(reader.ReadString(), reader.ReadUInt64(), reader.ReadUInt64(),
                    (FileAttributes)reader.ReadInt32(), reader.ReadInt64(), reader.ReadInt64(),
                    reader.ReadInt64(), reader.ReadInt64());
                if (row.Id == 0 || row.Parent == 0 || row.Relative.Length is 0 or > 32000 ||
                    row.Relative.Split('\\').Any(part => !Native.ValidName(part)) ||
                    !Native.Ordinary(row.Flags, row.Directory) || row.Changed <= 0 || row.Written <= 0 ||
                    row.Allocation < 0 || row.Size < 0) throw new Rebuild("invalid-row");
                rows[i] = row;
            }
            if (input.Position != input.Length) throw new Rebuild("index-trailing-data");
            writable = true;
            return new IndexData(state, root, stamp, rows);
        }
        catch (CryptographicException) { throw new Rebuild("index-authentication"); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal bool Save(IndexData data)
    {
        if (!Enabled || !writable) return false;
        using var buffer = new MemoryStream();
        try
        {
            using var writer = new BinaryWriter(buffer, new UTF8Encoding(false,true), true);
            writer.Write(0x3149534Du);
            writer.Write(data.State.Volume);
            writer.Write(data.State.Journal);
            writer.Write(data.State.First);
            writer.Write(data.State.LowestValid);
            writer.Write(data.State.Next);
            writer.Write(data.RootId);
            writer.Write(data.RootChanged);
            writer.Write(data.Rows.Length);
            foreach (var row in data.Rows)
            {
                writer.Write(row.Relative);
                writer.Write(row.Id);
                writer.Write(row.Parent);
                writer.Write((int)row.Flags);
                writer.Write(row.Written);
                writer.Write(row.Changed);
                writer.Write(row.Size);
                writer.Write(row.Allocation);
                if (buffer.Length > limit - Nonce - Tag) { Invalidate(); return false; }
            }
            writer.Flush();
            var encrypted = new byte[checked((int)buffer.Length + Nonce + Tag)];
            if (encrypted.Length > limit) { Invalidate(); return false; }
            RandomNumberGenerator.Fill(encrypted.AsSpan(0,Nonce));
            using var aes = new AesGcm(key,Tag);
            aes.Encrypt(encrypted.AsSpan(0,Nonce), buffer.GetBuffer().AsSpan(0,(int)buffer.Length),
                encrypted.AsSpan(Nonce + Tag), encrypted.AsSpan(Nonce,Tag), id.ToByteArray());
            if (file == null) memory = encrypted;
            else
            {
                // A partial write cannot authenticate. Never accept it on a later run.
                file.Position = 0;
                file.Write(encrypted);
                file.SetLength(encrypted.Length);
                file.Flush(true);
            }
            empty = false;
            return true;
        }
        finally { CryptographicOperations.ZeroMemory(buffer.GetBuffer()); }
    }

    internal void Invalidate()
    {
        empty = true;
        memory = null;
        if (!writable || file == null) return;
        // An authenticated empty envelope permits its owner to reopen or purge after a fallback.
        byte[] marker = new byte[Nonce + Tag];
        RandomNumberGenerator.Fill(marker.AsSpan(0,Nonce));
        using var aes = new AesGcm(key,Tag);
        aes.Encrypt(marker.AsSpan(0,Nonce), ReadOnlySpan<byte>.Empty, Span<byte>.Empty,
            marker.AsSpan(Nonce,Tag), id.ToByteArray());
        file.Position = 0;
        file.Write(marker);
        file.SetLength(marker.Length);
        file.Flush(true);
    }

    internal bool Purge()
    {
        if (!Enabled || !writable) return false;
        if (file != null)
        {
            // Delete only the exact object opened exclusively by this vault, never a path.
            byte delete = 1;
            if (!SetFileInformationByHandle(file.SafeFileHandle, 4, ref delete, 1)) return false;
        }
        Dispose();
        return true;
    }

    public void Dispose()
    {
        closed = true;
        memory = null;
        CryptographicOperations.ZeroMemory(key);
        file?.Dispose();
        file = null;
    }

    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share,
        nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling=true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref byte delete, int bytes);
}
