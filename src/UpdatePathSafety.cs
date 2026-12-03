using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace RelayDesk
{
    internal static class UpdatePathSafety
    {
        internal static bool IsCloudPlaceholder(uint tag) { return (tag & 0xFFFF0FFFU) == 0x9000001AU; }

        internal static void EnsureSafePath(string path)
        {
            string current = Path.GetFullPath(path);
            while (!String.IsNullOrEmpty(current))
            {
                if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    using (SafeFileHandle handle = CreateFile(current, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero))
                    {
                        AttributeTag value;
                        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 9, out value, 8)) throw new Win32Exception(Marshal.GetLastWin32Error());
                        if (!IsCloudPlaceholder(value.ReparseTag)) throw new IOException("Update paths cannot contain symbolic links, junctions or unsupported reparse points.");
                    }
                }
                current = Path.GetDirectoryName(current);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AttributeTag { internal uint Attributes; internal uint ReparseTag; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int type, out AttributeTag value, uint size);
    }
}
