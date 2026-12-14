using System.Runtime.InteropServices;
using PulseBar.Models;

namespace PulseBar.Services.Cleaner;

/// <summary>The current user's Recycle Bin on all drives, only through the shell; its folders are never touched.</summary>
public interface IRecycleBin
{
    /// <summary>Size and item count, or null if Windows can't tell (shown as N/A).</summary>
    RecycleBinInfo? Query();

    /// <summary>Empties it without confirmation, progress UI or sound. Returns null on success, else why it failed.</summary>
    string? Empty();
}

/// <summary>SHQueryRecycleBin / SHEmptyRecycleBin (shell32). Never reads or deletes $Recycle.Bin folders directly.</summary>
public sealed class ShellRecycleBin : IRecycleBin
{
    private const uint SherbNoConfirmation = 0x1;
    private const uint SherbNoProgressUi = 0x2;
    private const uint SherbNoSound = 0x4;

    public RecycleBinInfo? Query()
    {
        try
        {
            // shellapi.h packs this struct to 1 byte on 32-bit and to 8 on 64-bit
            if (Environment.Is64BitProcess)
            {
                var info = new QueryInfo64 { Size = Marshal.SizeOf<QueryInfo64>() };
                return SHQueryRecycleBinW(null, ref info) == 0 ? Info(info.Bytes, info.Items) : null;
            }
            else
            {
                var info = new QueryInfo32 { Size = Marshal.SizeOf<QueryInfo32>() };
                return SHQueryRecycleBinW(null, ref info) == 0 ? Info(info.Bytes, info.Items) : null;
            }
        }
        catch
        {
            return null;
        }
    }

    public string? Empty()
    {
        try
        {
            int hr = SHEmptyRecycleBinW(IntPtr.Zero, null, SherbNoConfirmation | SherbNoProgressUi | SherbNoSound);
            return hr == 0 ? null : $"SHEmptyRecycleBin failed (0x{hr:X8})";
        }
        catch (Exception ex)
        {
            return $"SHEmptyRecycleBin failed ({ex.GetType().Name})";
        }
    }

    private static RecycleBinInfo? Info(long bytes, long items) =>
        bytes < 0 || items < 0 ? null : new RecycleBinInfo((ulong)bytes, items);

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct QueryInfo64
    {
        public int Size;
        public long Bytes;
        public long Items;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct QueryInfo32
    {
        public int Size;
        public long Bytes;
        public long Items;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? rootPath, ref QueryInfo64 info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? rootPath, ref QueryInfo32 info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? rootPath, uint flags);
}
