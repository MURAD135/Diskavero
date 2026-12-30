using System.Text;
using Masaha.MftLab;

namespace Masaha.MftChecks;

// An independent encoder writes small binary FILE samples in memory.
// All record numbers, names, LSNs and cluster addresses are fabricated.
internal static class Fixture
{
    public const ulong Volume = 0x6A10011, Root = (3UL << 48) | 5;
    public const ulong Stamp = 9988123456;
    public static ulong Id(uint slot, ushort generation = 9) => ((ulong)generation << 48) | slot;

    private static int Pad(int length) => (length + 7) & ~7;
    public static void Word(byte[] b, int at, ushort value) => BitConverter.TryWriteBytes(b.AsSpan(at), value);
    public static void Dword(byte[] b, int at, uint value) => BitConverter.TryWriteBytes(b.AsSpan(at), value);
    public static void Qword(byte[] b, int at, ulong value) => BitConverter.TryWriteBytes(b.AsSpan(at), value);

    public static Frame Make(uint slot, byte[][] fields, ushort links = 1, bool folder = false,
        ulong owner = 0, bool deleted = false, ushort generation = 9)
    {
        var b = new byte[1024];
        "FILE"u8.CopyTo(b);
        Word(b, 4, 48);
        Word(b, 6, 3);
        Qword(b, 8, Stamp);
        Word(b, 16, generation);
        Word(b, 18, links);
        Word(b, 20, 56);
        Word(b, 22, deleted ? (ushort)0 : folder ? (ushort)3 : (ushort)1);
        Dword(b, 28, 1024);
        Qword(b, 32, owner);
        Word(b, 40, 21);
        Dword(b, 44, slot);
        int cursor = 56;
        foreach (var field in fields)
        {
            field.CopyTo(b, cursor);
            cursor += field.Length;
        }
        Dword(b, cursor, uint.MaxValue);
        Dword(b, 24, (uint)cursor + 8);
        Word(b, 48, 0xbeef);
        foreach (int sector in new[] { 1, 2 })
        {
            int end = sector * 512 - 2;
            Word(b, 48 + sector * 2, BitConverter.ToUInt16(b, end));
            Word(b, end, 0xbeef);
        }
        return new Frame(slot, b, Stamp);
    }

    public static byte[] Resident(uint type, ushort instance, byte[] value, string stream = "")
    {
        int start = Pad(24 + 2 * stream.Length);
        var b = new byte[start + Pad(value.Length)];
        Dword(b, 0, type);
        Dword(b, 4, (uint)b.Length);
        b[9] = (byte)stream.Length;
        Word(b, 10, 24);
        Word(b, 14, instance);
        Dword(b, 16, (uint)value.Length);
        Word(b, 20, (ushort)start);
        if (type == 0x30) b[22] = 1;
        Encoding.Unicode.GetBytes(stream).CopyTo(b, 24);
        value.CopyTo(b, start);
        return b;
    }

    public static byte[] Info(FileAttributes flags = FileAttributes.Archive)
    {
        var value = new byte[72];
        Qword(value, 8, (ulong)DateTime.UnixEpoch.ToFileTimeUtc());
        Dword(value, 32, (uint)flags);
        return Resident(0x10, 0, value);
    }

    public static byte[] Name(string name, ulong parent = Root, ushort instance = 1, byte space = 1)
    {
        var value = new byte[66 + name.Length * 2];
        Qword(value, 0, parent);
        Qword(value, 40, 991232); // wrong on purpose
        Qword(value, 48, 887766);
        value[64] = (byte)name.Length;
        value[65] = space;
        Encoding.Unicode.GetBytes(name).CopyTo(value, 66);
        return Resident(0x30, instance, value);
    }

    public static Frame Small(uint slot, string name, int length = 3, ulong parent = Root) =>
        Make(slot, [Info(), Name(name, parent), Resident(0x80, 2, new byte[length])]);

    public static Frame Dir(uint slot, string name, ulong parent = Root)
    {
        var index = new byte[48];
        Dword(index, 0, 0x30);
        Dword(index, 4, 1);
        Dword(index, 8, 4096);
        index[12] = 1;
        Dword(index, 16, 16);
        Dword(index, 20, 32);
        Dword(index, 24, 32);
        Word(index, 40, 16);
        Word(index, 44, 2);
        return Make(slot, [Info(FileAttributes.Directory), Name(name, parent),
            Resident(0x90, 2, index, "$I30")], folder: true);
    }

    public static byte[] Chain(ushort instance, ulong first, ulong last, ulong mapped,
        ulong logical, byte[] runs, ushort flags = 0, ulong physical = 0)
    {
        int offset = flags == 0 ? 64 : 72;
        var b = new byte[Pad(offset + runs.Length)];
        Dword(b, 0, 0x80);
        Dword(b, 4, (uint)b.Length);
        b[8] = 1;
        Word(b, 12, flags);
        Word(b, 14, instance);
        Qword(b, 16, first);
        Qword(b, 24, last);
        Word(b, 32, (ushort)offset);
        b[34] = (byte)(flags == 0 ? 0 : 4);
        Qword(b, 40, mapped);
        Qword(b, 48, logical);
        Qword(b, 56, logical);
        if (flags != 0) Qword(b, 64, physical);
        runs.CopyTo(b, offset);
        return b;
    }

    public static byte[] SplitList()
    {
        var entries = new byte[5 * 32];
        void Add(int slot, uint type, uint id, ushort instance, ulong vcn = 0)
        {
            int at = slot * 32;
            Dword(entries, at, type);
            Word(entries, at + 4, 32);
            Qword(entries, at + 8, vcn);
            Qword(entries, at + 16, Id(id));
            Word(entries, at + 24, instance);
        }
        Add(0, 0x10, 55, 0);
        Add(1, 0x30, 55, 2);
        Add(2, 0x30, 61, 0);
        Add(3, 0x80, 55, 3);
        Add(4, 0x80, 61, 1, 2);
        return Resident(0x20, 1, entries);
    }

    public static Frame[] Sample()
    {
        // Continuation's cached sizes are deliberately wrong, only VCN 0 is authoritative.
        var extension = Make(61, [Name("رابط.bin", Id(21), 0),
            Chain(1, 2, 2, 88888, 77777, [0x11, 1, 90, 0])], 0, owner: Id(55));
        var primary = Make(55, [Info(), SplitList(), Name("blocks.bin", Root, 2),
            Chain(3, 0, 1, 12288, 8193, [0x11, 2, 77, 0])], 2);
        return [extension, primary, Small(41, "فارغ", 0), Small(44, "نص.txt"), Dir(21, "مجلد")];
    }

    public static Frame Special(uint id, string name, FileAttributes flags, uint tag)
    {
        var data = new byte[8];
        Dword(data, 0, tag);
        return Make(id, [Info(flags | FileAttributes.ReparsePoint), Name(name),
            Resident(0x80, 2, new byte[7]), Resident(0xc0, 3, data)]);
    }
}
