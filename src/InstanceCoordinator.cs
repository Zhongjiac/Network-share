using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace LanFastShare {
    /**
     * @brief 当前运行中的服务实例状态快照
     */
    public sealed class RunningInstanceInfo {
        /** 主控程序进程 ID（孤儿 dufs 模式下为 0） */
        public int pid { get; set; }
        /** 主控进程启动时间戳 (UTC Ticks)，用于防止 PID 复用误判 */
        public long start_ticks { get; set; }
        /** 主控 EXE 路径 */
        public string exe_path { get; set; }
        /** 当前共享目录路径 */
        public string shared_dir { get; set; }
        /** dufs.exe 子进程 ID */
        public int dufs_pid { get; set; }
        /** dufs.exe 启动时间戳 (UTC Ticks) */
        public long dufs_start_ticks { get; set; }
        /** dufs.exe 监听端口号 */
        public int dufs_port { get; set; }
        /** 服务端下载进度通道端口号 */
        public int download_port { get; set; }
        /** 本机复制辅助服务端口号 */
        public int helper_port { get; set; }
        /** 局域网首选访问地址 */
        public string primary_url { get; set; }
        /** 本机回环访问地址 */
        public string local_url { get; set; }
        /** 实例控制监听端口（仅回环） */
        public int control_port { get; set; }
        /** 实例控制随机鉴权令牌 */
        public string control_token { get; set; }
        /** 是否为未受主控托管的孤儿 dufs.exe 残留进程 */
        public bool is_orphan_dufs { get; set; }
    }

    /**
     * @brief 跨进程单实例检测、前台唤醒与强制终止重启协调器
     * @details 使用 %LOCALAPPDATA%\LAN-Fast-Share\instance.json 记录当前实例元数据，
     *          辅以命名互斥体与回环控制端口，实现重复双击时的零冲突接管与强制重启。
     */
    public sealed class InstanceCoordinator : IDisposable {
        private const string StartupMutexName = @"Local\LAN_Fast_Share_Startup_Mutex_v1";
        private readonly string stateFilePath;
        private readonly Action onActivate;
        private readonly Action onShutdown;
        private TcpListener controlListener;
        private volatile bool stopped;
        private int controlPort;
        private string controlToken;
        private bool disposed;

        /** 当前实例控制回环端口 */
        public int ControlPort { get { return controlPort; } }
        /** 当前实例控制鉴权令牌 */
        public string ControlToken { get { return controlToken; } }

        /**
         * @brief 获取全局实例状态快照文件路径
         * @return %LOCALAPPDATA%\LAN-Fast-Share\instance.json 完整路径
         */
        public static string GetStateFilePath() {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(localAppData)) {
                localAppData = Path.GetTempPath();
            }
            return Path.Combine(localAppData, "LAN-Fast-Share", "instance.json");
        }

        /**
         * @brief 构造实例协调器
         * @param[in] activateCallback 收到外部唤醒指令时的回调
         * @param[in] shutdownCallback 收到外部关闭指令时的回调
         */
        public InstanceCoordinator(Action activateCallback, Action shutdownCallback) {
            stateFilePath = GetStateFilePath();
            onActivate = activateCallback;
            onShutdown = shutdownCallback;
        }

        /**
         * @brief 在全局启动互斥体保护下执行操作（避免连续双击竞态启动两个服务）
         * @param[in] timeoutMs 获取互斥体最长等待时间，单位：ms
         * @param[in] action    临界区内要执行的动作
         */
        public static void RunWithStartupLock(int timeoutMs, Action action) {
            bool acquired = false;
            Mutex mutex = null;
            try {
                mutex = new Mutex(false, StartupMutexName);
                try {
                    acquired = mutex.WaitOne(timeoutMs, false);
                } catch (AbandonedMutexException) {
                    acquired = true;
                }
                if (action != null) action();
            } finally {
                if (mutex != null) {
                    if (acquired) {
                        try { mutex.ReleaseMutex(); } catch (Exception) {}
                    }
                    try { mutex.Dispose(); } catch (Exception) {}
                }
            }
        }

        /**
         * @brief 生成随机 128-bit 十六进制安全令牌
         * @return 32 位小写十六进制字符串
         */
        public static string GenerateRandomToken() {
            byte[] bytes = new byte[16];
            using (var rng = new RNGCryptoServiceProvider()) {
                rng.GetBytes(bytes);
            }
            var sb = new StringBuilder(32);
            for (int i = 0; i < bytes.Length; i++) {
                sb.Append(bytes[i].ToString("x2"));
            }
            return sb.ToString();
        }

        /**
         * @brief 安全获取指定进程的启动时间戳 (UTC Ticks)
         * @param[in] pid 进程 ID
         * @return 进程存在返回其 UTC Ticks，否则返回 0
         */
        public static long TryGetProcessStartTicks(int pid) {
            if (pid <= 0) return 0;
            try {
                using (Process p = Process.GetProcessById(pid)) {
                    if (p.HasExited) return 0;
                    return p.StartTime.ToUniversalTime().Ticks;
                }
            } catch (Exception) {
                return 0;
            }
        }

        private static bool IsProcessAliveMatch(int pid, long expectedStartTicks) {
            if (pid <= 0) return false;
            try {
                using (Process p = Process.GetProcessById(pid)) {
                    if (p.HasExited) return false;
                    if (expectedStartTicks > 0) {
                        long actual = p.StartTime.ToUniversalTime().Ticks;
                        /* 允许极小时间精度误差 (10 ms) */
                        if (Math.Abs(actual - expectedStartTicks) > 100000L) return false;
                    }
                    return true;
                }
            } catch (Exception) {
                return false;
            }
        }

        /**
         * @brief 检测当前系统是否已有运行中的局域网快传服务（含未托管的同目录 dufs.exe）
         * @param[in] currentBaseDir 当前程序所在根目录
         * @param[in] currentPid     当前进程 ID（用于排除自身）
         * @return 检测到运行实例则返回状态对象，否则返回 null
         */
        public static RunningInstanceInfo DetectRunningInstance(string currentBaseDir, int currentPid) {
            string path = GetStateFilePath();
            if (File.Exists(path)) {
                try {
                    string raw = File.ReadAllText(path, Encoding.UTF8);
                    var serializer = new JavaScriptSerializer();
                    RunningInstanceInfo info = serializer.Deserialize<RunningInstanceInfo>(raw);
                    if (info != null && info.pid != currentPid && info.pid > 0) {
                        if (IsProcessAliveMatch(info.pid, info.start_ticks)) {
                            return info;
                        }
                    }
                } catch (Exception) {
                    /* 状态文件损坏时忽略并继续探测孤儿 dufs 进程 */
                }
            }

            /* 兜底扫描：检查是否存在同目录残留运行的 dufs.exe */
            string expectedDufs = Path.GetFullPath(Path.Combine(currentBaseDir, "bin", "dufs.exe"));
            try {
                Process[] dufsList = Process.GetProcessesByName("dufs");
                for (int i = 0; i < dufsList.Length; i++) {
                    Process p = dufsList[i];
                    try {
                        if (p.HasExited) continue;
                        string modPath = null;
                        try { modPath = p.MainModule.FileName; } catch (Exception) {}
                        if (!string.IsNullOrEmpty(modPath) &&
                            Path.GetFullPath(modPath).Equals(expectedDufs, StringComparison.OrdinalIgnoreCase)) {
                            return new RunningInstanceInfo {
                                pid = 0,
                                dufs_pid = p.Id,
                                dufs_start_ticks = p.StartTime.ToUniversalTime().Ticks,
                                dufs_port = 5000,
                                primary_url = "http://127.0.0.1:5000",
                                local_url = "http://127.0.0.1:5000",
                                shared_dir = Path.Combine(currentBaseDir, "shared_files"),
                                is_orphan_dufs = true
                            };
                        }
                    } catch (Exception) {
                    } finally {
                        p.Dispose();
                    }
                }
            } catch (Exception) {}

            return null;
        }

        /**
         * @brief 向已运行实例发送唤醒命令，使其恢复并置顶主控窗口
         * @param[in] info 目标实例信息
         * @return 唤醒命令发送成功返回 true，否则返回 false
         */
        public static bool SendActivate(RunningInstanceInfo info) {
            if (info == null || info.control_port <= 0 || string.IsNullOrEmpty(info.control_token)) {
                return false;
            }
            return SendControlCommand(info.control_port, info.control_token, "/activate", 1500);
        }

        /**
         * @brief 优雅通知或强制终止已运行服务实例，并等待其端口完全释放
         * @param[in] info           目标实例信息
         * @param[in] currentBaseDir 当前程序根目录（用于同步清理同目录残留 dufs.exe）
         * @return 旧实例已彻底退出返回 true，否则返回 false
         */
        public static bool StopExistingInstance(RunningInstanceInfo info, string currentBaseDir) {
            if (info != null) {
                /* 1. 优先通过回环控制端口通知优雅退出 */
                if (!info.is_orphan_dufs && info.control_port > 0 && !string.IsNullOrEmpty(info.control_token)) {
                    SendControlCommand(info.control_port, info.control_token, "/shutdown", 1200);
                    DateTime graceDeadline = DateTime.UtcNow.AddMilliseconds(2000);
                    while (DateTime.UtcNow < graceDeadline) {
                        if (!IsProcessAliveMatch(info.pid, info.start_ticks)) break;
                        Thread.Sleep(80);
                    }
                }

                /* 2. 优雅退出超时后，强制结束旧主控进程 */
                if (info.pid > 0 && IsProcessAliveMatch(info.pid, info.start_ticks)) {
                    try {
                        using (Process p = Process.GetProcessById(info.pid)) {
                            p.Kill();
                            p.WaitForExit(3000);
                        }
                    } catch (Exception) {}
                }

                /* 3. 强制结束记录的 dufs.exe 子进程 */
                if (info.dufs_pid > 0 && IsProcessAliveMatch(info.dufs_pid, info.dufs_start_ticks)) {
                    try {
                        using (Process dp = Process.GetProcessById(info.dufs_pid)) {
                            if (dp.ProcessName.Equals("dufs", StringComparison.OrdinalIgnoreCase)) {
                                dp.Kill();
                                dp.WaitForExit(3000);
                            }
                        }
                    } catch (Exception) {}
                }
            }

            /* 4. 兜底清理同目录任何残留 dufs.exe */
            string expectedDufs = Path.GetFullPath(Path.Combine(currentBaseDir, "bin", "dufs.exe"));
            try {
                Process[] dufsList = Process.GetProcessesByName("dufs");
                for (int i = 0; i < dufsList.Length; i++) {
                    Process p = dufsList[i];
                    try {
                        if (p.HasExited) continue;
                        string modPath = null;
                        try { modPath = p.MainModule.FileName; } catch (Exception) {}
                        if (!string.IsNullOrEmpty(modPath) &&
                            Path.GetFullPath(modPath).Equals(expectedDufs, StringComparison.OrdinalIgnoreCase)) {
                            p.Kill();
                            p.WaitForExit(2000);
                        }
                    } catch (Exception) {
                    } finally {
                        p.Dispose();
                    }
                }
            } catch (Exception) {}

            /* 5. 等待旧端口彻底释放（最长 3000 ms） */
            if (info != null && info.dufs_port > 0) {
                DateTime portDeadline = DateTime.UtcNow.AddMilliseconds(3000);
                while (DateTime.UtcNow < portDeadline) {
                    if (NetworkScanner.IsPortAvailable(info.dufs_port)) break;
                    Thread.Sleep(100);
                }
            }

            /* 6. 清除旧状态文件 */
            try {
                string stateFile = GetStateFilePath();
                if (File.Exists(stateFile)) File.Delete(stateFile);
            } catch (Exception) {}

            if (info != null && info.pid > 0) {
                return !IsProcessAliveMatch(info.pid, info.start_ticks);
            }
            return true;
        }

        private static bool SendControlCommand(int port, string token, string path, int timeoutMs) {
            try {
                using (var client = new TcpClient()) {
                    IAsyncResult ar = client.BeginConnect(IPAddress.Loopback, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return false;
                    client.EndConnect(ar);
                    client.SendTimeout = timeoutMs;
                    client.ReceiveTimeout = timeoutMs;

                    string req = "POST " + path + " HTTP/1.1\r\n" +
                                 "Host: 127.0.0.1:" + port + "\r\n" +
                                 "X-Control-Token: " + token + "\r\n" +
                                 "Content-Length: 0\r\n" +
                                 "Connection: close\r\n\r\n";
                    byte[] raw = Encoding.ASCII.GetBytes(req);
                    NetworkStream stream = client.GetStream();
                    stream.Write(raw, 0, raw.Length);
                    stream.Flush();

                    byte[] respBuf = new byte[256];
                    int read = stream.Read(respBuf, 0, respBuf.Length);
                    string resp = read > 0 ? Encoding.ASCII.GetString(respBuf, 0, read) : "";
                    return resp.StartsWith("HTTP/1.1 200", StringComparison.OrdinalIgnoreCase);
                }
            } catch (Exception) {
                return false;
            }
        }

        /**
         * @brief 启动本实例回环控制监听器（供后续双击实例唤醒或关闭当前服务）
         */
        public void StartControlListener() {
            controlToken = GenerateRandomToken();
            controlListener = new TcpListener(IPAddress.Loopback, 0);
            controlListener.Start();
            controlPort = ((IPEndPoint)controlListener.LocalEndpoint).Port;

            var thread = new Thread(AcceptControlLoop) { IsBackground = true, Name = "InstanceControl" };
            thread.Start();
        }

        private void AcceptControlLoop() {
            while (!stopped) {
                try {
                    TcpClient client = controlListener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(delegate { HandleControlClient(client); });
                } catch (SocketException) {
                    if (stopped) return;
                } catch (ObjectDisposedException) {
                    return;
                }
            }
        }

        private void HandleControlClient(TcpClient client) {
            using (client) {
                try {
                    client.ReceiveTimeout = 2000;
                    client.SendTimeout = 2000;
                    NetworkStream stream = client.GetStream();
                    string requestLine = ReadLine(stream);
                    if (string.IsNullOrEmpty(requestLine)) return;
                    string[] parts = requestLine.Split(' ');
                    if (parts.Length < 2) return;
                    string method = parts[0];
                    string path = parts[1];

                    string providedToken = null;
                    string line;
                    while ((line = ReadLine(stream)) != null && line.Length > 0) {
                        int colon = line.IndexOf(':');
                        if (colon > 0) {
                            string name = line.Substring(0, colon).Trim();
                            if (name.Equals("X-Control-Token", StringComparison.OrdinalIgnoreCase)) {
                                providedToken = line.Substring(colon + 1).Trim();
                            }
                        }
                    }

                    if (!IsTokenEqual(providedToken, controlToken) || !method.Equals("POST", StringComparison.OrdinalIgnoreCase)) {
                        WriteSimpleResponse(stream, "403 Forbidden", "forbidden");
                        return;
                    }

                    if (path == "/activate") {
                        WriteSimpleResponse(stream, "200 OK", "ok");
                        if (onActivate != null) ThreadPool.QueueUserWorkItem(delegate { onActivate(); });
                    } else if (path == "/shutdown") {
                        WriteSimpleResponse(stream, "200 OK", "ok");
                        if (onShutdown != null) ThreadPool.QueueUserWorkItem(delegate { onShutdown(); });
                    } else {
                        WriteSimpleResponse(stream, "404 Not Found", "not_found");
                    }
                } catch (Exception) {}
            }
        }

        private static bool IsTokenEqual(string a, string b) {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            byte[] ba = Encoding.UTF8.GetBytes(a);
            byte[] bb = Encoding.UTF8.GetBytes(b);
            if (ba.Length != bb.Length) return false;
            int diff = 0;
            for (int i = 0; i < ba.Length; i++) diff |= (ba[i] ^ bb[i]);
            return diff == 0;
        }

        private static string ReadLine(Stream stream) {
            var bytes = new List<byte>();
            int b;
            while ((b = stream.ReadByte()) >= 0 && b != 10) {
                if (b != 13) bytes.Add((byte)b);
                if (bytes.Count > 4096) break;
            }
            if (b < 0 && bytes.Count == 0) return null;
            return Encoding.ASCII.GetString(bytes.ToArray());
        }

        private static void WriteSimpleResponse(Stream stream, string status, string body) {
            byte[] content = Encoding.ASCII.GetBytes(body);
            string head = "HTTP/1.1 " + status + "\r\n" +
                          "Content-Type: text/plain\r\n" +
                          "Content-Length: " + content.Length + "\r\n" +
                          "Cache-Control: no-store\r\n" +
                          "Connection: close\r\n\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            stream.Write(headBytes, 0, headBytes.Length);
            stream.Write(content, 0, content.Length);
        }

        /**
         * @brief 将当前实例运行状态原子写入全局状态文件
         * @param[in] info 当前实例状态快照对象
         */
        public void WriteState(RunningInstanceInfo info) {
            try {
                info.control_port = controlPort;
                info.control_token = controlToken;
                string dir = Path.GetDirectoryName(stateFilePath);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var serializer = new JavaScriptSerializer();
                string json = serializer.Serialize(info);
                string tmpPath = stateFilePath + ".tmp";
                File.WriteAllText(tmpPath, json, new UTF8Encoding(false));
                if (File.Exists(stateFilePath)) File.Delete(stateFilePath);
                File.Move(tmpPath, stateFilePath);
            } catch (Exception) {}
        }

        /**
         * @brief 仅当状态文件仍属于当前进程时才执行清理
         * @param[in] currentPid 当前进程 ID
         */
        public void ClearStateIfOwner(int currentPid) {
            try {
                if (!File.Exists(stateFilePath)) return;
                string raw = File.ReadAllText(stateFilePath, Encoding.UTF8);
                var serializer = new JavaScriptSerializer();
                RunningInstanceInfo info = serializer.Deserialize<RunningInstanceInfo>(raw);
                if (info != null && info.pid == currentPid) {
                    File.Delete(stateFilePath);
                }
            } catch (Exception) {}
        }

        /**
         * @brief 停止控制监听器并释放资源
         */
        public void Dispose() {
            if (disposed) return;
            disposed = true;
            stopped = true;
            if (controlListener != null) {
                try { controlListener.Stop(); } catch (Exception) {}
                controlListener = null;
            }
        }
    }
}
