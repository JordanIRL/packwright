using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Packwright.Core.Packaging;

/// <summary>
/// The build can't replace the Package folder because a program has it open. Windows Sandbox locks the folders it
/// shares until it closes, which takes a moment after a test finishes.
/// </summary>
public sealed class PackageInUseException(Exception? inner = null)
    : IOException("Windows Sandbox or another program is using the Package folder. Close it and build again.", inner)
{
    private const int AccessDenied = 5;
    private const int SharingViolation = 32;

    /// <summary>Whether a program stops the Package folder in <paramref name="outputPath"/> from being replaced.</summary>
    public static bool IsInUse(string outputPath)
    {
        // Renaming a folder needs this access. Asking for it changes nothing.
        const uint delete = 0x00010000;
        const uint openExisting = 3;
        const uint backupSemantics = 0x02000000;
        using var folder = CreateFile(Path.Combine(Path.GetFullPath(outputPath), "Package"), delete,
            FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
        return folder.IsInvalid && Marshal.GetLastPInvokeError() == SharingViolation;
    }

    internal static bool IsCause(IOException error) => (error.HResult & 0xFFFF) is SharingViolation or AccessDenied;

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, IntPtr security, uint disposition, uint flags, IntPtr template);
}
