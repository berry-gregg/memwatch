// Win32 interop: memory status, process tree (Toolhelp), process cwd (PEB), DWM, hotkeys.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MemWatch
{
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public class MEMSTATUS
        {
            public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMSTATUS));
            public uint dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }
        [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx([In, Out] MEMSTATUS m);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
        [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);
        [DllImport("kernel32.dll")] public static extern bool SetProcessWorkingSetSize(IntPtr p, IntPtr min, IntPtr max);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);
        [DllImport("kernel32.dll")] static extern bool ProcessIdToSessionId(int pid, out int session);
        [DllImport("kernel32.dll")] static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr read);
        [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr h, int cls, ref PBI pbi, int len, out int ret);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr h, ref PE32 e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr h, ref PE32 e);

        [StructLayout(LayoutKind.Sequential)]
        struct PBI { public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PE32
        {
            public uint dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID;
            public uint th32ModuleID, cntThreads, th32ParentProcessID; public int pcPriClassBase; public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }

        public struct ProcNode { public int Parent; public string Exe; }

        /// pid -> (parent pid, exe name) for every process, in one cheap kernel snapshot.
        public static Dictionary<int, ProcNode> ProcessTree()
        {
            var map = new Dictionary<int, ProcNode>();
            IntPtr snap = CreateToolhelp32Snapshot(0x2, 0);
            if (snap == IntPtr.Zero || snap == (IntPtr)(-1)) return map;
            try
            {
                var e = new PE32 { dwSize = (uint)Marshal.SizeOf(typeof(PE32)) };
                if (Process32FirstW(snap, ref e))
                    do { map[(int)e.th32ProcessID] = new ProcNode { Parent = (int)e.th32ParentProcessID, Exe = e.szExeFile }; }
                    while (Process32NextW(snap, ref e));
            }
            finally { CloseHandle(snap); }
            return map;
        }

        public static string PathOf(int pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return null;
            try { var sb = new StringBuilder(1024); int n = sb.Capacity; return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : null; }
            finally { CloseHandle(h); }
        }

        /// Current directory of another (same-user, 64-bit) process, read from its PEB.
        public static string CwdOf(int pid)
        {
            IntPtr h = OpenProcess(0x0410, false, pid);           // QUERY_INFORMATION | VM_READ
            if (h == IntPtr.Zero) return null;
            try
            {
                var pbi = new PBI(); int ret; IntPtr rd;
                if (NtQueryInformationProcess(h, 0, ref pbi, Marshal.SizeOf(typeof(PBI)), out ret) != 0) return null;
                var ptr = new byte[8];
                if (!ReadProcessMemory(h, IntPtr.Add(pbi.PebBaseAddress, 0x20), ptr, (IntPtr)8, out rd)) return null;   // PEB.ProcessParameters
                var prm = (IntPtr)BitConverter.ToInt64(ptr, 0);
                var us = new byte[16];
                if (!ReadProcessMemory(h, IntPtr.Add(prm, 0x38), us, (IntPtr)16, out rd)) return null;          // CurrentDirectory.DosPath
                int len = BitConverter.ToUInt16(us, 0);
                if (len <= 0 || len > 8192) return null;
                var buf = new byte[len];
                if (!ReadProcessMemory(h, (IntPtr)BitConverter.ToInt64(us, 8), buf, (IntPtr)len, out rd)) return null;
                string s = Encoding.Unicode.GetString(buf);
                return s.Length > 3 ? s.TrimEnd('\\') : s;
            }
            catch { return null; }
            finally { CloseHandle(h); }
        }

        public static int CurrentSession() { int s; ProcessIdToSessionId(Process.GetCurrentProcess().Id, out s); return s; }
        public static void Trim() { SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1)); }
    }
}
