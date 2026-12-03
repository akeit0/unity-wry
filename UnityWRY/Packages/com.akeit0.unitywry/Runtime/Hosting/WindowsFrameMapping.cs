#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
#nullable enable
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace UnityWry
{
    /// <summary>
    /// Unnamed shared memory for frames from the Windows browser host. Only a handle that
    /// Unity duplicates into the host process can open it, so other processes cannot
    /// read or replace the frames.
    /// </summary>
    internal sealed class WindowsFrameMapping : IDisposable
    {
        private const uint PageReadWrite = 0x04;
        private const uint FileMapWrite = 0x02;
        private const uint FileMapRead = 0x04;
        private static readonly IntPtr InvalidHandle = new IntPtr(-1);

        private IntPtr _mapping;

        /// <summary>The mapped frame, readable while this object is alive.</summary>
        public IntPtr Pixels { get; private set; }

        private WindowsFrameMapping(IntPtr mapping, IntPtr pixels)
        {
            _mapping = mapping;
            Pixels = pixels;
        }

        public static WindowsFrameMapping Create(long capacity)
        {
            IntPtr mapping = CreateFileMappingW(InvalidHandle, IntPtr.Zero, PageReadWrite,
                (uint)(capacity >> 32), (uint)capacity, IntPtr.Zero);
            if (mapping == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            IntPtr pixels = MapViewOfFile(mapping, FileMapRead, 0, 0, (UIntPtr)(ulong)capacity);
            if (pixels == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                CloseHandle(mapping);
                throw new Win32Exception(error);
            }
            return new WindowsFrameMapping(mapping, pixels);
        }

        /// <summary>Gives the started host a write handle and returns its value for the open message.</summary>
        public string? ShareWith(Process host)
        {
            if (_mapping == IntPtr.Zero) return null;
            if (!DuplicateHandle(GetCurrentProcess(), _mapping, host.Handle, out IntPtr remote, FileMapWrite, false, 0))
                return null;
            return remote.ToInt64().ToString(CultureInfo.InvariantCulture);
        }

        public void Dispose()
        {
            if (Pixels != IntPtr.Zero) UnmapViewOfFile(Pixels);
            if (_mapping != IntPtr.Zero) CloseHandle(_mapping);
            Pixels = IntPtr.Zero;
            _mapping = IntPtr.Zero;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateFileMappingW(IntPtr file, IntPtr attributes, uint protect,
            uint maximumSizeHigh, uint maximumSizeLow, IntPtr name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint offsetHigh, uint offsetLow, UIntPtr bytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnmapViewOfFile(IntPtr address);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr source, IntPtr targetProcess,
            out IntPtr target, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
    }
}
#endif
