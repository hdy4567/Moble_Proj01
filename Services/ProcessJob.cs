using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Moble_Proj01.Services
{
    /// <summary>
    /// Windows Job Object with KILL_ON_JOB_CLOSE: every process assigned to it (and everything those processes start,
    /// e.g. webots -> webots-bin -> python controller) is killed by the OS when the app's handle closes — also when
    /// the app crashes or is killed from Task Manager. This is what makes "one program" possible: the app is the only
    /// thing the user starts and stops; SITL, Webots and the chatbot live and die with it.
    /// </summary>
    public sealed class ProcessJob : IDisposable
    {
        private IntPtr _job;

        public ProcessJob()
        {
            _job = CreateJobObject(IntPtr.Zero, null);
            if (_job == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE },
            };
            int len = Marshal.SizeOf(info);
            IntPtr ptr = Marshal.AllocHGlobal(len);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(_job, JobObjectExtendedLimitInformation, ptr, (uint)len))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { Marshal.FreeHGlobal(ptr); }
        }

        /// <summary>Put a started process in the job. False if Windows refused (the process keeps running unmanaged).</summary>
        public bool Assign(Process p)
        {
            if (_job == IntPtr.Zero) { LastError = "no job"; return false; }
            if (AssignProcessToJobObject(_job, p.Handle)) { LastError = null; return true; }
            LastError = "win32 error " + Marshal.GetLastWin32Error();
            return false;
        }

        /// <summary>Why the last Assign failed (null when it worked).</summary>
        public string? LastError { get; private set; }

        /// <summary>Why the job could not be created (set by the app when the constructor throws).</summary>
        public static string? CreateError { get; set; }

        /// <summary>Kill every process in the job now (including the caller if it is in the job).</summary>
        public bool Terminate() => _job != IntPtr.Zero && TerminateJobObject(_job, 0);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateJobObject(IntPtr job, uint exitCode);

        /// <summary>Closing the handle kills every process in the job.</summary>
        public void Dispose()
        {
            if (_job != IntPtr.Zero) { CloseHandle(_job); _job = IntPtr.Zero; }
        }

        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr attrs, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr h);
    }
}
