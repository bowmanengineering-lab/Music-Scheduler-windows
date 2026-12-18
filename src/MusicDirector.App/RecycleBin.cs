using System.Runtime.InteropServices;

namespace MusicDirector.App;

/// <summary>Send files to the Windows Recycle Bin (SHFileOperation with FOF_ALLOWUNDO), so a
/// file removed from the Import list can be recovered. Never deletes permanently.</summary>
public static class RecycleBin
{
    // Natural alignment: the packed (Pack = 1) layout applies to 32-bit Windows only.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    private const uint FO_DELETE = 3;
    private const ushort FOF_SILENT = 0x0004, FOF_NOCONFIRMATION = 0x0010, FOF_ALLOWUNDO = 0x0040, FOF_NOERRORUI = 0x0400;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

    /// <summary>Recycle the given files. Returns the paths that could not be recycled with a reason.</summary>
    public static List<string> Delete(IEnumerable<string> paths)
    {
        var failures = new List<string>();
        var existing = new List<string>();
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            if (!File.Exists(p)) { failures.Add($"{p}: file not found"); continue; }
            existing.Add(Path.GetFullPath(p));
        }
        if (existing.Count == 0) return failures;
        if (!OperatingSystem.IsWindows()) { failures.AddRange(existing.Select(p => $"{p}: recycle bin not available on this platform")); return failures; }
        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = string.Join("\0", existing) + "\0\0",   // double-NUL terminated list
            fFlags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI),
        };
        int rc;
        try { rc = SHFileOperation(ref op); }
        catch (Exception e) { failures.AddRange(existing.Select(p => $"{p}: {e.Message}")); return failures; }
        if (rc != 0 || op.fAnyOperationsAborted)
        {
            foreach (var p in existing) if (File.Exists(p)) failures.Add($"{p}: could not move to the Recycle Bin (code {rc})");
        }
        return failures;
    }
}
