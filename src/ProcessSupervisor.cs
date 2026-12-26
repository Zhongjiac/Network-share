using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace LanFastShare {
    /**
     * @brief 基于 Win32 Job Object 的 dufs.exe 无黑框生命周期托管器
     * @details 通过 JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE 将 dufs.exe 绑定到当前主控进程，
     *          即使主控进程异常崩溃或被任务管理器强杀，操作系统内核也会同步回收 dufs.exe，彻底杜绝孤儿进程。
     */
    public sealed class ProcessSupervisor : IDisposable {
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x2000;

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation {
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
        private struct JobObjectExtendedLimitInfo {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(
            IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength
        );

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private IntPtr jobHandle = IntPtr.Zero;
        private Process dufsProcess;
        private bool disposed;

        /** 当前托管的 dufs 进程 ID（未运行返回 0） */
        public int DufsPid {
            get {
                try {
                    return (dufsProcess != null && !dufsProcess.HasExited) ? dufsProcess.Id : 0;
                } catch (Exception) {
                    return 0;
                }
            }
        }

        /** dufs 子进程是否仍在存活运行 */
        public bool IsRunning {
            get {
                try {
                    return dufsProcess != null && !dufsProcess.HasExited;
                } catch (Exception) {
                    return false;
                }
            }
        }

        /**
         * @brief 构造进程托管器并初始化内核 Job Object
         */
        public ProcessSupervisor() {
            InitializeJobObject();
        }

        private void InitializeJobObject() {
            try {
                jobHandle = CreateJobObject(IntPtr.Zero, null);
                if (jobHandle == IntPtr.Zero) return;

                var info = new JobObjectExtendedLimitInfo();
                info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
                int size = Marshal.SizeOf(typeof(JobObjectExtendedLimitInfo));
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try {
                    Marshal.StructureToPtr(info, ptr, false);
                    SetInformationJobObject(jobHandle, JobObjectExtendedLimitInformation, ptr, (uint)size);
                } finally {
                    Marshal.FreeHGlobal(ptr);
                }
            } catch (Exception) {
                /* 极少数受限环境下 Job Object 创建失败不影响正常启停 */
                if (jobHandle != IntPtr.Zero) {
                    CloseHandle(jobHandle);
                    jobHandle = IntPtr.Zero;
                }
            }
        }

        /**
         * @brief 隐藏黑框启动 dufs.exe 并将其绑定至内核 Job Object
         * @param[in] dufsExePath dufs.exe 完整路径
         * @param[in] sharedDir   共享根目录完整路径
         * @param[in] webDir      前端静态资产目录完整路径
         * @param[in] port        监听端口 (1~65535)
         */
        public void StartDufs(string dufsExePath, string sharedDir, string webDir, int port) {
            StopDufs();

            if (!File.Exists(dufsExePath)) {
                throw new FileNotFoundException("未找到核心文件传输引擎 bin\\dufs.exe", dufsExePath);
            }

            string args = string.Format(
                "\"{0}\" -A --allow-hash -b 0.0.0.0 -p {1} --assets \"{2}\"",
                sharedDir.TrimEnd('\\'),
                port,
                webDir.TrimEnd('\\')
            );

            var psi = new ProcessStartInfo {
                FileName = dufsExePath,
                Arguments = args,
                WorkingDirectory = Path.GetDirectoryName(dufsExePath),
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            dufsProcess = Process.Start(psi);
            if (dufsProcess == null) {
                throw new InvalidOperationException("启动 dufs.exe 失败");
            }

            if (jobHandle != IntPtr.Zero) {
                try { AssignProcessToJobObject(jobHandle, dufsProcess.Handle); } catch (Exception) {}
            }
        }

        /**
         * @brief 安全终止当前托管的 dufs.exe 子进程并等待其退出
         */
        public void StopDufs() {
            Process p = dufsProcess;
            dufsProcess = null;
            if (p == null) return;
            try {
                if (!p.HasExited) {
                    p.Kill();
                    p.WaitForExit(3000);
                }
            } catch (Exception) {
            } finally {
                try { p.Dispose(); } catch (Exception) {}
            }
        }

        /**
         * @brief 释放 Job Object 句柄与子进程资源
         */
        public void Dispose() {
            if (disposed) return;
            disposed = true;
            StopDufs();
            if (jobHandle != IntPtr.Zero) {
                try { CloseHandle(jobHandle); } catch (Exception) {}
                jobHandle = IntPtr.Zero;
            }
        }
    }
}
