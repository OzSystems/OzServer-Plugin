using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace OzServerPlugin;

// What vatSys's GDI objects are. On 27 Dec ML-BLA_CTR's went from 729 to 5,996 in three hours, with
// Windows stopping a process from drawing at 10,000, and the total alone could not say what was
// piling up. This says how many are fonts, bitmaps, brushes and so on, and which are alike: two
// thousand of one font, or of one size of bitmap, points at the code that makes them.
//
// Windows has no call that lists a process's GDI objects. The list is the table GDI itself shares
// with every process, which the process environment block points at. Windows gives a 32-bit
// process such as vatSys two of those blocks, and on current Windows 11 only the 64-bit one has the
// table's address, so that is the one read. All of this is undocumented, so:
//
//  - it is read with calls that fail where a plain read would end vatSys;
//  - only the owner and the handle are taken from it, and what each handle is comes from Windows
//    (GetObjectType, GetObject);
//  - the log line gives the count beside Windows's own total, so a table that has moved shows as
//    two numbers that don't agree rather than as a wrong answer.
//
// Reads only, on the watchdog's thread, once with each memory line.
public static class GdiBreakdown
{
    public sealed class Counts
    {
        public int Total;
        public readonly Dictionary<string, int> ByKind = new(StringComparer.Ordinal);
        // The kind with what tells one from another: a font's face and size, a bitmap's size, a
        // brush's or pen's colour.
        public readonly Dictionary<string, int> Alike = new(StringComparer.Ordinal);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    struct ProcessBasicInformation64
    {
        public long ExitStatus;
        public ulong PebBaseAddress;
        public ulong AffinityMask;
        public long BasePriority;
        public ulong UniqueProcessId;
        public ulong InheritedFromUniqueProcessId;
    }

    // Only the 32-bit ntdll of 64-bit Windows has these two.
    [DllImport("ntdll.dll")]
    static extern int NtWow64QueryInformationProcess64(IntPtr process, int kind, ref ProcessBasicInformation64 info, int size, IntPtr returned);

    [DllImport("ntdll.dll")]
    static extern int NtWow64ReadVirtualMemory64(IntPtr process, ulong address, byte[] buffer, ulong size, out ulong read);

    [DllImport("gdi32.dll")]
    static extern uint GetObjectType(IntPtr handle);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    static extern int GetObject(IntPtr handle, int size, byte[] buffer);

    // Where the 64-bit block keeps the table's address, and the table's shape.
    const int TableOffset = 0xF8;
    const int CellSize = 24;
    const int CellProcessId = 8;
    const int CellUpper = 12;
    const int MaxHandles = 65536;

    // Null when the table can't be read here: another kind of process, or a Windows that has
    // moved it.
    public static Counts? Read()
    {
        if (IntPtr.Size != 4 || !Environment.Is64BitOperatingSystem)
            return null;

        // A real handle: the read refuses the "this process" one that GetCurrentProcess gives.
        using var process = Process.GetCurrentProcess();
        var info = new ProcessBasicInformation64();
        if (NtWow64QueryInformationProcess64(process.Handle, 0, ref info, Marshal.SizeOf(info), IntPtr.Zero) != 0 ||
            info.PebBaseAddress == 0)
            return null;

        var pointer = Bytes(process.Handle, info.PebBaseAddress + TableOffset, 8);
        if (pointer == null)
            return null;
        var address = BitConverter.ToUInt64(pointer, 0);
        var table = address == 0 ? null : Bytes(process.Handle, address, MaxHandles * CellSize);
        if (table == null)
            return null;

        var counts = new Counts();
        var mine = (uint)process.Id;
        var detail = new byte[92]; // LOGFONTW, the largest read below.
        for (var index = 0; index < MaxHandles; index++)
        {
            var cell = index * CellSize;
            // The lowest bit is a lock, not part of the process id.
            if ((BitConverter.ToUInt32(table, cell + CellProcessId) & ~1u) != mine)
                continue;

            var handle = new IntPtr((BitConverter.ToUInt16(table, cell + CellUpper) << 16) | index);
            var kind = Kind(GetObjectType(handle));
            if (kind == null)
                continue; // Freed since the table was copied, or another process's.

            counts.Total++;
            MemoryBreakdown.Add(counts.ByKind, kind, 1);
            MemoryBreakdown.Add(counts.Alike, Describe(kind, handle, detail), 1);
        }
        return counts;
    }

    static byte[]? Bytes(IntPtr process, ulong address, int size)
    {
        var buffer = new byte[size];
        return NtWow64ReadVirtualMemory64(process, address, buffer, (ulong)size, out var read) == 0 && read == (ulong)size
            ? buffer
            : null;
    }

    static string? Kind(uint type) => type switch
    {
        0 => null,
        1 or 11 => "pen",
        2 => "brush",
        3 => "dc",
        5 => "palette",
        6 => "font",
        7 => "bitmap",
        8 => "region",
        10 => "memory dc",
        _ => $"type {type}"
    };

    static string Describe(string kind, IntPtr handle, byte[] detail)
    {
        // Only for the kinds that are plain data. A device context belongs to the thread using it.
        if (kind is not ("font" or "bitmap" or "brush" or "pen"))
            return kind;

        Array.Clear(detail, 0, detail.Length);
        var size = kind switch { "font" => 92, "bitmap" => 24, "brush" => 12, _ => 16 };
        if (GetObject(handle, size, detail) == 0)
            return kind;

        switch (kind)
        {
            case "font":
                var face = Encoding.Unicode.GetString(detail, 28, 64);
                var end = face.IndexOf('\0');
                return $"font {(end >= 0 ? face.Substring(0, end) : face)} {Math.Abs(BitConverter.ToInt32(detail, 0))}px" +
                       (BitConverter.ToInt32(detail, 16) >= 600 ? " bold" : "");
            case "bitmap":
                return $"bitmap {BitConverter.ToInt32(detail, 4)}x{BitConverter.ToInt32(detail, 8)} {BitConverter.ToInt16(detail, 18)}-bit";
            case "brush":
                return $"brush {Colour(detail, 4)}";
            default:
                return $"pen {Colour(detail, 12)}";
        }
    }

    // A COLORREF is stored red first.
    static string Colour(byte[] bytes, int at) => $"#{bytes[at]:X2}{bytes[at + 1]:X2}{bytes[at + 2]:X2}";
}
