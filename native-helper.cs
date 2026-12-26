using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows.Forms;

/** 本机直接复制文件任务对象 */
public sealed class LanCopyJob {
    public string id = "local_" + Guid.NewGuid().ToString("N");
    public string filename, status = "pending", errorMessage = "";
    public long totalBytes, uploadedBytes;
    public bool isDirectory;
    internal string source, destination;
    internal volatile bool cancelled;
    internal long finishedTicks;
}

/** 绑定回环地址的高速文件复制、系统选择器与剪贴板接口（严格 Origin + Token 鉴权） */
public sealed class LanNativeServer {
    private const int MaxHistoryJobs = 200;
    private readonly string shared, token;
    private readonly HashSet<string> allowedOrigins;
    private readonly TcpListener listener;
    private readonly ConcurrentDictionary<string, LanCopyJob> jobs = new ConcurrentDictionary<string, LanCopyJob>();
    private readonly ConcurrentQueue<string> finishedOrder = new ConcurrentQueue<string>();
    private readonly BlockingCollection<LanCopyJob> queue = new BlockingCollection<LanCopyJob>();
    private volatile bool stopped;
    private Thread copyThread;
    private readonly object stopGate = new object();
    private volatile bool finished;
    public bool IsStopped { get { return finished; } }

    private delegate int CopyProgress(long total, long transferred, long streamSize, long streamTransferred,
        uint streamNumber, uint reason, IntPtr source, IntPtr target, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CopyFileEx(string source, string target, CopyProgress progress, IntPtr data, ref int cancel, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private class WindowWrapper : IWin32Window {
        private readonly IntPtr hwnd;
        public WindowWrapper(IntPtr handle) { hwnd = handle; }
        public IntPtr Handle { get { return hwnd; } }
    }

    public LanNativeServer(string sharedDir, int dufsPort, int port)
        : this(sharedDir, dufsPort, port, null) {
    }

    public LanNativeServer(string sharedDir, int dufsPort, int port, string authToken) {
        shared = Path.GetFullPath(sharedDir);
        string root = Path.GetPathRoot(shared);
        if (!string.IsNullOrEmpty(root) && shared.Length > root.Length) {
            shared = shared.TrimEnd(Path.DirectorySeparatorChar);
        }
        token = string.IsNullOrEmpty(authToken) ? Guid.NewGuid().ToString("N") : authToken;
        allowedOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "http://127.0.0.1:" + dufsPort,
            "http://localhost:" + dufsPort,
            "http://127.0.0.1:" + port,
            "http://localhost:" + port
        };
        listener = new TcpListener(IPAddress.Loopback, port);
    }

    public void Start() {
        listener.Start();
        new Thread(AcceptLoop) { IsBackground = true }.Start();
        copyThread = new Thread(CopyLoop) { IsBackground = true };
        copyThread.Start();
    }

    public void Stop() {
        lock (stopGate) {
            if (!stopped) {
                stopped = true;
                foreach (LanCopyJob job in jobs.Values) job.cancelled = true;
                try { listener.Stop(); } catch (Exception) {}
                try { queue.CompleteAdding(); } catch (Exception) {}
            }
        }
        if (copyThread != null && Thread.CurrentThread != copyThread) copyThread.Join();
        finished = true;
    }

    private void AcceptLoop() {
        while (!stopped) {
            try {
                TcpClient client = listener.AcceptTcpClient();
                ThreadPool.QueueUserWorkItem(delegate { Handle(client); });
            } catch (SocketException) {
                if (!stopped) throw;
            } catch (ObjectDisposedException) {
                if (!stopped) throw;
            }
        }
    }

    private static string Line(Stream stream) {
        var bytes = new List<byte>();
        int value;
        while ((value = stream.ReadByte()) >= 0 && value != 10) {
            if (value != 13) bytes.Add((byte)value);
            if (bytes.Count > 65536) throw new IOException("请求头过长");
        }
        if (value < 0 && bytes.Count == 0) return null;
        return Encoding.ASCII.GetString(bytes.ToArray());
    }

    private bool IsOriginAllowed(string originHeader) {
        if (string.IsNullOrEmpty(originHeader)) return false;
        return allowedOrigins.Contains(originHeader.Trim());
    }

    private bool IsTokenValid(string provided) {
        if (string.IsNullOrEmpty(provided) || string.IsNullOrEmpty(token)) return false;
        byte[] a = Encoding.UTF8.GetBytes(provided.Trim());
        byte[] b = Encoding.UTF8.GetBytes(token);
        if (a.Length != b.Length) return false;
        int diff = 0;
        for (int i = 0; i < a.Length; i++) diff |= (a[i] ^ b[i]);
        return diff == 0;
    }

    private static string GetReasonPhrase(int status) {
        switch (status) {
            case 200: return "OK";
            case 204: return "No Content";
            case 400: return "Bad Request";
            case 403: return "Forbidden";
            case 404: return "Not Found";
            case 500: return "Internal Server Error";
            default: return "Response";
        }
    }

    private static void Reply(Stream output, int status, string content, string type, string allowOrigin) {
        byte[] bytes = Encoding.UTF8.GetBytes(content ?? "");
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(GetReasonPhrase(status)).Append("\r\n");
        sb.Append("Content-Type: ").Append(type).Append("\r\n");
        sb.Append("Content-Length: ").Append(bytes.Length).Append("\r\n");
        if (!string.IsNullOrEmpty(allowOrigin)) {
            sb.Append("Access-Control-Allow-Origin: ").Append(allowOrigin).Append("\r\n");
            sb.Append("Vary: Origin\r\n");
            sb.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
            sb.Append("Access-Control-Allow-Headers: Content-Type, X-Lan-Token\r\n");
            sb.Append("Access-Control-Max-Age: 600\r\n");
        }
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        sb.Append("Connection: close\r\n\r\n");
        byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
        output.Write(head, 0, head.Length);
        if (bytes.Length > 0) output.Write(bytes, 0, bytes.Length);
    }

    private void Handle(TcpClient client) {
        using (client) {
            client.ReceiveTimeout = 120000;
            client.SendTimeout = 120000;
            Stream stream = client.GetStream();
            string matchedOrigin = null;
            try {
                string requestLine = Line(stream);
                if (string.IsNullOrEmpty(requestLine)) return;
                string[] request = requestLine.Split(' ');
                if (request.Length < 2) return;
                string method = request[0];
                string rawTarget = request[1];
                int qIdx = rawTarget.IndexOf('?');
                string path = qIdx >= 0 ? rawTarget.Substring(0, qIdx) : rawTarget;

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string line;
                while ((line = Line(stream)) != null && line.Length > 0) {
                    int colon = line.IndexOf(':');
                    if (colon > 0) headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
                }

                string reqOrigin = headers.ContainsKey("Origin") ? headers["Origin"] : null;
                if (!IsOriginAllowed(reqOrigin)) {
                    Reply(stream, 403, "{\"ok\":false,\"message\":\"Origin not allowed\"}", "application/json; charset=utf-8", null);
                    return;
                }
                matchedOrigin = reqOrigin.Trim();

                if (string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase)) {
                    Reply(stream, 204, "", "text/plain", matchedOrigin);
                    return;
                }

                string reqToken = headers.ContainsKey("X-Lan-Token") ? headers["X-Lan-Token"] : null;
                if (!IsTokenValid(reqToken)) {
                    Reply(stream, 403, "{\"ok\":false,\"message\":\"Invalid token\"}", "application/json; charset=utf-8", matchedOrigin);
                    return;
                }

                if (!path.StartsWith("/__local/", StringComparison.Ordinal)) {
                    Reply(stream, 404, "{\"ok\":false,\"message\":\"Not found\"}", "application/json; charset=utf-8", matchedOrigin);
                    return;
                }

                long length = 0;
                if (headers.ContainsKey("Content-Length")) {
                    if (!long.TryParse(headers["Content-Length"], out length) || length < 0 || length > 16384) {
                        Reply(stream, 400, "{\"ok\":false,\"message\":\"Invalid content length\"}", "application/json; charset=utf-8", matchedOrigin);
                        return;
                    }
                }
                byte[] body = new byte[(int)length];
                if (length > 0) ReadExactly(stream, body, body.Length);

                var json = new JavaScriptSerializer();
                object result;
                if (method == "GET" && path == "/__local/info") {
                    result = new { local = true };
                } else if (method == "GET" && path == "/__local/tasks") {
                    result = Snapshot();
                } else if (method == "POST" && (path == "/__local/select_files" || path == "/__local/select")) {
                    var args = ParseJsonDict(json, body);
                    string target = Destination(args.ContainsKey("directory") ? args["directory"] : "/");
                    string[] files = ShowSelectFilesDialog();
                    int count = 0;
                    if (files != null && files.Length > 0) {
                        foreach (string file in files) {
                            if (File.Exists(file)) {
                                Enqueue(file, Path.Combine(target, Path.GetFileName(file)));
                                count++;
                            }
                        }
                    }
                    result = new { ok = count > 0, count = count, cancelled = (files == null || files.Length == 0) };
                } else if (method == "POST" && path == "/__local/select_folder") {
                    var args = ParseJsonDict(json, body);
                    string target = Destination(args.ContainsKey("directory") ? args["directory"] : "/");
                    string folder = ShowSelectFolderDialog();
                    int count = 0;
                    if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder)) {
                        count = EnqueueDirectoryRecursive(folder, target);
                    }
                    result = new { ok = count > 0, count = count, cancelled = string.IsNullOrEmpty(folder) };
                } else if (method == "POST" && path == "/__local/paste") {
                    var args = ParseJsonDict(json, body);
                    string target = Destination(args.ContainsKey("directory") ? args["directory"] : "/");
                    int count = PasteFilesFromClipboard(target);
                    result = new { ok = count > 0, count = count };
                } else if (method == "POST" && path == "/__local/cancel") {
                    var args = ParseJsonDict(json, body);
                    LanCopyJob job;
                    if (args.ContainsKey("id") && jobs.TryGetValue(args["id"], out job)) job.cancelled = true;
                    result = new { ok = true };
                } else if (method == "POST" && path == "/__local/shutdown") {
                    Stop();
                    result = new { ok = true };
                } else {
                    Reply(stream, 404, "{\"ok\":false,\"message\":\"未识别接口\"}", "application/json; charset=utf-8", matchedOrigin);
                    return;
                }
                Reply(stream, 200, json.Serialize(result), "application/json; charset=utf-8", matchedOrigin);
            } catch (Exception error) {
                try {
                    Reply(stream, 500, error.Message, "text/plain; charset=utf-8", matchedOrigin);
                } catch (IOException) {}
            }
        }
    }

    private static Dictionary<string, string> ParseJsonDict(JavaScriptSerializer json, byte[] body) {
        if (body == null || body.Length == 0) return new Dictionary<string, string>();
        var dict = json.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(body));
        return dict != null ? dict : new Dictionary<string, string>();
    }

    private string[] ShowSelectFilesDialog() {
        string[] selected = null;
        var thread = new Thread(delegate() {
            try {
                using (var dlg = new OpenFileDialog()) {
                    dlg.Multiselect = true;
                    dlg.Title = "选择要上传的文件 (本地物理极速复制)";
                    dlg.CheckFileExists = true;
                    dlg.RestoreDirectory = true;
                    IntPtr foreground = GetForegroundWindow();
                    IWin32Window owner = foreground != IntPtr.Zero ? new WindowWrapper(foreground) : null;
                    if (dlg.ShowDialog(owner) == DialogResult.OK) {
                        selected = dlg.FileNames;
                    }
                }
            } catch (Exception) {}
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(300000)) {
            try { thread.Abort(); } catch (Exception) {}
        }
        return selected;
    }

    private string ShowSelectFolderDialog() {
        string selected = null;
        var thread = new Thread(delegate() {
            try {
                using (var dlg = new FolderBrowserDialog()) {
                    dlg.Description = "选择要上传的文件夹 (本地物理极速复制)";
                    dlg.ShowNewFolderButton = false;
                    IntPtr foreground = GetForegroundWindow();
                    IWin32Window owner = foreground != IntPtr.Zero ? new WindowWrapper(foreground) : null;
                    if (dlg.ShowDialog(owner) == DialogResult.OK) {
                        selected = dlg.SelectedPath;
                    }
                }
            } catch (Exception) {}
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(300000)) {
            try { thread.Abort(); } catch (Exception) {}
        }
        return selected;
    }

    private object Snapshot() {
        var list = new List<object>();
        foreach (LanCopyJob j in jobs.Values) {
            list.Add(new {
                j.id, j.filename, j.status, j.errorMessage,
                j.totalBytes, j.uploadedBytes, j.isDirectory
            });
        }
        return new { tasks = list };
    }

    /** 规范化前端传入的逻辑目录路径（不做 URI 解码，避免 %/# 被误解析） */
    private string Destination(string directory) {
        if (string.IsNullOrEmpty(directory)) return shared;
        string normalized = directory.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        if (normalized.IndexOf(':') >= 0) throw new IOException("非法目标路径");
        string[] segments = normalized.Split(new char[] { Path.DirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments) {
            if (seg == "..") throw new IOException("目标目录不在共享根目录内");
        }
        string combined = segments.Length == 0 ? shared : Path.Combine(shared, string.Join(Path.DirectorySeparatorChar.ToString(), segments));
        string target = Path.GetFullPath(combined);
        string sharedPrefix = shared.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!target.Equals(shared, StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith(sharedPrefix, StringComparison.OrdinalIgnoreCase)) {
            throw new IOException("目标目录不在共享根目录内");
        }
        return target;
    }

    /** 安全递归入队目录内容，防止单个无权限子目录阻断整个文件夹复制 */
    private int EnqueueDirectoryRecursive(string folder, string target) {
        string source = Path.GetFullPath(folder);
        string sourcePrefix = source.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string folderName = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar)).TrimEnd(':');
        if (string.IsNullOrEmpty(folderName)) return 0;
        string dest = Path.Combine(target, folderName);
        string destFull = Path.GetFullPath(dest);
        if (destFull.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase)) return 0;

        int fileCount = 0;
        var pendingDirs = new Stack<string>();
        pendingDirs.Push(source);
        while (pendingDirs.Count > 0) {
            string currentDir = pendingDirs.Pop();
            string relDir = currentDir.Length <= sourcePrefix.Length ? "" : currentDir.Substring(sourcePrefix.Length);
            string targetDir = string.IsNullOrEmpty(relDir) ? destFull : Path.Combine(destFull, relDir);
            string[] entries;
            try {
                entries = Directory.GetFileSystemEntries(currentDir);
            } catch (Exception) {
                continue;
            }
            if (entries.Length == 0) {
                EnqueueDirectory(currentDir, targetDir);
                continue;
            }
            foreach (string entry in entries) {
                try {
                    if (Directory.Exists(entry)) {
                        pendingDirs.Push(entry);
                    } else if (File.Exists(entry)) {
                        string relFile = entry.Substring(sourcePrefix.Length);
                        Enqueue(entry, Path.Combine(destFull, relFile));
                        fileCount++;
                    }
                } catch (Exception) {}
            }
        }
        return fileCount;
    }

    /** 在独立 STA 线程中读取系统剪贴板文件路径列表 (CF_HDROP) */
    private int PasteFilesFromClipboard(string target) {
        int count = 0;
        var thread = new Thread(delegate() {
            try {
                if (!Clipboard.ContainsFileDropList()) return;
                var dropList = Clipboard.GetFileDropList();
                if (dropList == null || dropList.Count == 0) return;
                foreach (string item in dropList) {
                    if (string.IsNullOrEmpty(item)) continue;
                    if (Directory.Exists(item)) {
                        int added = EnqueueDirectoryRecursive(item, target);
                        if (added > 0) count++;
                        else count++;
                    } else if (File.Exists(item)) {
                        Enqueue(item, Path.Combine(target, Path.GetFileName(item)));
                        count++;
                    }
                }
            } catch (Exception) {}
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(3000);
        return count;
    }

    private void MarkJobFinished(LanCopyJob job, string status) {
        job.status = status;
        job.finishedTicks = DateTime.UtcNow.Ticks;
        finishedOrder.Enqueue(job.id);
        TrimFinishedJobs();
    }

    private void TrimFinishedJobs() {
        while (finishedOrder.Count > MaxHistoryJobs) {
            string oldId;
            if (!finishedOrder.TryDequeue(out oldId)) break;
            LanCopyJob oldJob;
            if (jobs.TryGetValue(oldId, out oldJob)) {
                if (oldJob.status == "completed" || oldJob.status == "cancelled" || oldJob.status == "error") {
                    jobs.TryRemove(oldId, out oldJob);
                }
            }
        }
    }

    internal LanCopyJob Enqueue(string source, string destination) {
        var job = new LanCopyJob {
            source = source,
            destination = destination,
            filename = Path.GetFileName(source),
            totalBytes = new FileInfo(source).Length
        };
        jobs[job.id] = job;
        queue.Add(job);
        return job;
    }

    internal LanCopyJob EnqueueDirectory(string source, string destination) {
        var job = new LanCopyJob {
            source = source,
            destination = destination,
            filename = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar)).TrimEnd(':'),
            isDirectory = true
        };
        jobs[job.id] = job;
        queue.Add(job);
        return job;
    }

    private void CopyLoop() {
        foreach (LanCopyJob job in queue.GetConsumingEnumerable()) Copy(job);
    }

    private static string FindNonConflictingPath(string destination) {
        string dir = Path.GetDirectoryName(destination);
        string nameOnly = Path.GetFileNameWithoutExtension(destination);
        string ext = Path.GetExtension(destination);
        int idx = 1;
        string candidate;
        do {
            candidate = Path.Combine(dir, String.Format("{0} ({1}){2}", nameOnly, idx++, ext));
        } while (File.Exists(candidate) || Directory.Exists(candidate));
        return candidate;
    }

    private void Copy(LanCopyJob job) {
        string temporary = job.destination + ".lan-part-" + job.id;
        try {
            if (job.cancelled) throw new OperationCanceledException();
            if (job.isDirectory) {
                if (!Path.GetFullPath(job.source).Equals(Path.GetFullPath(job.destination), StringComparison.OrdinalIgnoreCase)) {
                    if (!Directory.Exists(job.destination)) {
                        if (File.Exists(job.destination)) throw new IOException("目标路径已有同名文件");
                        Directory.CreateDirectory(job.destination);
                    }
                }
                MarkJobFinished(job, "completed");
                return;
            }
            var before = new FileInfo(job.source);
            long size = before.Length;
            job.totalBytes = size;
            bool same = Path.GetFullPath(job.source).Equals(Path.GetFullPath(job.destination), StringComparison.OrdinalIgnoreCase);
            if (!same) {
                if (File.Exists(job.destination)) {
                    var destInfo = new FileInfo(job.destination);
                    if (destInfo.Length == size) {
                        try {
                            if (IsSameFileFast(job.source, job.destination, size)) {
                                job.uploadedBytes = size;
                                MarkJobFinished(job, "completed");
                                return;
                            }
                        } catch (Exception) {}
                    }
                    job.destination = FindNonConflictingPath(job.destination);
                    job.filename = Path.GetFileName(job.destination);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(job.destination));
                job.status = "running";
                int cancel = 0;
                CopyProgress progress = delegate(long total, long transferred, long s, long st, uint sn, uint r, IntPtr a, IntPtr b, IntPtr c) {
                    job.uploadedBytes = transferred;
                    return job.cancelled ? 1 : 0;
                };
                if (!CopyFileEx(job.source, temporary, progress, IntPtr.Zero, ref cancel, 1)) {
                    GC.KeepAlive(progress);
                    if (job.cancelled) throw new OperationCanceledException();
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                }
                GC.KeepAlive(progress);
            }
            if (job.cancelled) throw new OperationCanceledException();
            if (!same) {
                /* 绝不删除已有目标文件；若复制期间出现并发同名冲突则自动顺延重命名 */
                if (File.Exists(job.destination) || Directory.Exists(job.destination)) {
                    job.destination = FindNonConflictingPath(job.destination);
                    job.filename = Path.GetFileName(job.destination);
                }
                File.Move(temporary, job.destination);
            }
            job.uploadedBytes = size;
            MarkJobFinished(job, "completed");
        } catch (OperationCanceledException) {
            MarkJobFinished(job, "cancelled");
        } catch (Exception error) {
            job.errorMessage = error.Message;
            MarkJobFinished(job, "error");
        } finally {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception) {}
        }
    }

    /**
     * @brief 分级漏斗文件一致性极速查重
     * @param[in] path1 源文件路径
     * @param[in] path2 目标已存在同名文件路径
     * @param[in] size  文件精确大小（单位：Bytes）
     * @return 两个文件内容判定一致返回 true，否则返回 false
     * @details <= 32 MiB 文件在首尾 64 KiB 快速排除后执行流式全文 SHA-256 精确比对；
     *          > 32 MiB 超大文件采用首尾 64 KiB + 中间 8 区段动态随机偏移 16 KiB 微切片采样，
     *          避免跨移动硬盘或机械盘复制数 GB 文件时双倍全盘读盘阻塞。
     */
    private static bool IsSameFileFast(string path1, string path2, long size) {
        if (size == 0) return true;
        using (var f1 = new FileStream(path1, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var f2 = new FileStream(path2, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
            int headSize = (int)Math.Min(65536L, size);
            byte[] b1 = new byte[headSize];
            byte[] b2 = new byte[headSize];

            /* 第一级：首尾 64 KiB 微切片快速排除 */
            int r1 = f1.Read(b1, 0, headSize);
            int r2 = f2.Read(b2, 0, headSize);
            if (r1 != r2) return false;
            for (int i = 0; i < r1; i++) if (b1[i] != b2[i]) return false;

            if (size > headSize) {
                int tailSize = (int)Math.Min(65536L, size - headSize);
                f1.Seek(-tailSize, SeekOrigin.End);
                f2.Seek(-tailSize, SeekOrigin.End);
                r1 = f1.Read(b1, 0, tailSize);
                r2 = f2.Read(b2, 0, tailSize);
                if (r1 != r2) return false;
                for (int i = 0; i < r1; i++) if (b1[i] != b2[i]) return false;
            }

            /* 第二级：超大文件 (> 32 MiB) 执行 8 区段随机偏移 16 KiB 微切片比对 (< 10 ms) */
            if (size > 32 * 1024 * 1024) {
                long innerStart = headSize;
                long innerEnd = Math.Max(innerStart, size - headSize);
                long innerRange = innerEnd - innerStart;
                const int spotCount = 8;
                const int spotBytes = 16384;
                if (innerRange <= spotBytes) return true;

                byte[] randBytes = new byte[spotCount * 4];
                using (var rng = new RNGCryptoServiceProvider()) {
                    rng.GetBytes(randBytes);
                }
                long segSize = innerRange / spotCount;
                for (int s = 0; s < spotCount; s++) {
                    long segStart = innerStart + s * segSize;
                    long segEnd = (s == spotCount - 1) ? innerEnd : (segStart + segSize);
                    long maxJitter = Math.Max(1L, segEnd - segStart - spotBytes);
                    uint rnd = BitConverter.ToUInt32(randBytes, s * 4);
                    long off = segStart + (long)(rnd % (ulong)maxJitter);
                    int want = (int)Math.Min((long)spotBytes, size - off);
                    f1.Seek(off, SeekOrigin.Begin);
                    f2.Seek(off, SeekOrigin.Begin);
                    r1 = f1.Read(b1, 0, want);
                    r2 = f2.Read(b2, 0, want);
                    if (r1 != r2) return false;
                    for (int i = 0; i < r1; i++) if (b1[i] != b2[i]) return false;
                }
                return true;
            }

            /* 第三级：<= 32 MiB 中小文件流式完整 SHA-256 精确确认 */
            f1.Seek(0, SeekOrigin.Begin);
            f2.Seek(0, SeekOrigin.Begin);
            using (var sha = SHA256.Create()) {
                byte[] h1 = sha.ComputeHash(f1);
                byte[] h2 = sha.ComputeHash(f2);
                for (int i = 0; i < h1.Length; i++) if (h1[i] != h2[i]) return false;
                return true;
            }
        }
    }

    private static void ReadExactly(Stream input, byte[] buffer, int length) {
        int offset = 0;
        while (offset < length) {
            int count = input.Read(buffer, offset, length - offset);
            if (count == 0) throw new EndOfStreamException();
            offset += count;
        }
    }
}
