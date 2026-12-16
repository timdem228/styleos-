using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace StyleOS
{
    /// <summary>
    /// OS-level limits for a module's Python process, on Windows, via a Job Object:
    ///   - the process dies with StyleOS (kill-on-close) instead of lingering
    ///   - a per-process memory cap, so a runaway allocation can't take the machine down
    ///   - UI restrictions: no clipboard access, no reaching other windows' handles, no
    ///     changing system parameters or display settings, no logging off / shutting down
    ///
    /// It deliberately does NOT claim to stop a module from drawing its own window (that
    /// needs a separate desktop or an AppContainer) - the audit-hook sandbox in styleos.py
    /// is what blocks GUI toolkits.
    ///
    /// Failing to set this up never prevents a module from running; the caller is told why
    /// so it can say so, rather than quietly pretending the limits are in place.
    /// </summary>
    internal sealed class ProcessJail : IDisposable
    {
        private IntPtr _job;

        private const int JobObjectBasicUIRestrictions = 4;
        private const int JobObjectExtendedLimitInformation = 9;

        private const uint JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x00000100;
        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

        // DESKTOP | DISPLAYSETTINGS | EXITWINDOWS | GLOBALATOMS | HANDLES |
        // READCLIPBOARD | SYSTEMPARAMETERS | WRITECLIPBOARD
        private const uint UiLimitsAll = 0x40 | 0x10 | 0x80 | 0x20 | 0x01 | 0x02 | 0x08 | 0x04;

        [StructLayout(LayoutKind.Sequential)]
        internal struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct JOBOBJECT_BASIC_UI_RESTRICTIONS
        {
            public uint UIRestrictionsClass;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpInfo, uint cbInfo);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>Sizes the Windows x64 API documents; used by a test to catch a layout slip.</summary>
        internal static (int Extended, int Basic, int Ui) StructSizes() => (
            Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(),
            Marshal.SizeOf<JOBOBJECT_BASIC_LIMIT_INFORMATION>(),
            Marshal.SizeOf<JOBOBJECT_BASIC_UI_RESTRICTIONS>());

        /// <summary>Returns a jail holding the process, or null with <paramref name="problem"/> set.</summary>
        public static ProcessJail TryAttach(Process process, int memoryMb, out string problem)
        {
            problem = null;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                problem = "OS-level limits are only available on Windows";
                return null;
            }

            IntPtr job = IntPtr.Zero;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                job = CreateJobObjectW(IntPtr.Zero, null);
                if (job == IntPtr.Zero) { problem = $"CreateJobObject failed ({Marshal.GetLastWin32Error()})"; return null; }

                var extended = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                extended.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_PROCESS_MEMORY;
                extended.ProcessMemoryLimit = (UIntPtr)((ulong)memoryMb * 1024UL * 1024UL);

                int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                buffer = Marshal.AllocHGlobal(size);
                Marshal.StructureToPtr(extended, buffer, false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, buffer, (uint)size))
                {
                    problem = $"setting memory/kill limits failed ({Marshal.GetLastWin32Error()})";
                    CloseHandle(job);
                    return null;
                }
                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;

                var ui = new JOBOBJECT_BASIC_UI_RESTRICTIONS { UIRestrictionsClass = UiLimitsAll };
                int uiSize = Marshal.SizeOf<JOBOBJECT_BASIC_UI_RESTRICTIONS>();
                buffer = Marshal.AllocHGlobal(uiSize);
                Marshal.StructureToPtr(ui, buffer, false);
                if (!SetInformationJobObject(job, JobObjectBasicUIRestrictions, buffer, (uint)uiSize))
                {
                    problem = $"setting UI restrictions failed ({Marshal.GetLastWin32Error()})";
                    CloseHandle(job);
                    return null;
                }

                if (!AssignProcessToJobObject(job, process.Handle))
                {
                    problem = $"could not put the process in the job ({Marshal.GetLastWin32Error()})";
                    CloseHandle(job);
                    return null;
                }

                return new ProcessJail { _job = job };
            }
            catch (Exception ex)
            {
                problem = ex.Message;
                if (job != IntPtr.Zero) CloseHandle(job);
                return null;
            }
            finally
            {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>Closing the job handle is what triggers kill-on-close for anything still in it.</summary>
        public void Dispose()
        {
            if (_job != IntPtr.Zero)
            {
                CloseHandle(_job);
                _job = IntPtr.Zero;
            }
        }
    }
}
