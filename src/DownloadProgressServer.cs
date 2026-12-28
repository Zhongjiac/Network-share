using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace LanFastShare {
    /**
     * @brief 单个浏览器原生大文件下载的服务端发送进度追踪项
     */
    internal sealed class DownloadTrackEntry {
        public string id;
        public string relativePath;
        public string status = "downloading";
        public string errorMessage = "";
        public long totalBytes;
        public long sentBytes;
        public long speedBps;
        public long lastSampleTicks;
        public long lastSampleBytes;
        public long lastWriteTicks;
        public long lastActiveTicks;
        public long finishedTicks;
        public int activeRequests;
        public readonly object gate = new object();

        /**
         * @brief 无锁原子更新已发送字节数与最近活跃时间戳
         * @param[in] newSentBytes 当前累计发送字节数，单位：Bytes
         * @param[in] nowTicks     当前 UTC 时间戳，单位：100 ns Ticks
         */
        public void UpdateProgressAtomic(long newSentBytes, long nowTicks) {
            long prev = Interlocked.Read(ref sentBytes);
            while (newSentBytes > prev) {
                long actual = Interlocked.CompareExchange(ref sentBytes, newSentBytes, prev);
                if (actual == prev) break;
                prev = actual;
            }
            Interlocked.Exchange(ref lastActiveTicks, nowTicks);
            Interlocked.Exchange(ref lastWriteTicks, nowTicks);
        }
    }

    /**
     * @brief 单个大文件多路并发分片接收 + 单流严格顺序落盘上传会话
     */
    internal sealed class ParallelUploadSession {
        public string id;
        public string targetPath;
        public string tempPath;
        public long totalBytes;
        public long lastActiveTicks;
        public long nextWriteOffset;
        public long pendingBytes;
        public int activeWriters;
        public bool flushing;
        public volatile bool aborted;
        public volatile bool committed;
        public FileStream writer;
        public readonly SortedDictionary<long, byte[]> pendingChunks = new SortedDictionary<long, byte[]>();
        public readonly object gate = new object();

        /**
         * @brief 安全关闭底层顺序写文件流并清空内存乱序缓存（归还标准分片缓冲池）
         */
        public void CloseWriterLocked() {
            foreach (KeyValuePair<long, byte[]> kv in pendingChunks) {
                DownloadProgressServer.ReturnChunkBuffer(kv.Value);
            }
            pendingChunks.Clear();
            pendingBytes = 0;
            if (writer != null) {
                try { writer.Dispose(); } catch (Exception) {}
                writer = null;
            }
        }
    }

    /**
     * @brief 绑定全网卡的轻量流式大文件下载与进度统计服务
     * @details 专为浏览器原生下载器设计：
     *          1. 复用防火墙已放行的 TCP 5000-5050 端口段（无需额外配置防火墙）；
     *          2. 直接从共享目录按 1 MiB 分块流式输出，按需配置 4 MiB TCP 发送缓冲以突破高延迟 Wi-Fi BDP 瓶颈；
     *          3. 实时原子累加已发送字节数并计算平滑速率，供前端传输中心按需轮询同步；
     *          4. 严格防范目录穿越攻击并仅回显同局域网/回环 dufs 端口 CORS 头。
     */
    public sealed class DownloadProgressServer {
        /** 大文件顺序读取与发送单块大小，单位：Bytes（1 MiB） */
        private const int BufferSizeBytes = 1024 * 1024;
        /** 大文件下载连接内核 TCP 发送缓冲区大小，单位：Bytes（4 MiB） */
        private const int LargeDownloadSendBufferBytes = 4 * 1024 * 1024;
        /** 大文件并行分片上传连接内核 TCP 接收缓冲区大小，单位：Bytes（4 MiB） */
        private const int LargeUploadReceiveBufferBytes = 4 * 1024 * 1024;
        /** 标准并发上传分片大小（纳入缓冲池复用以消除 .NET LOH 重复分配），单位：Bytes（8 MiB） */
        private const int StandardUploadChunkBytes = 8 * 1024 * 1024;
        /** 标准 8 MiB 分片缓冲池最大驻留块数（上限 12 块 = 96 MiB） */
        private const int MaxPooledChunkBuffers = 12;
        /** 单个并发上传分片最大允许字节数，单位：Bytes（64 MiB） */
        private const long MaxUploadChunkBytes = 64L * 1024 * 1024;
        /** 单个会话乱序待落盘内存缓冲背压上限，单位：Bytes（96 MiB） */
        private const long MaxPendingReorderBytes = 96L * 1024 * 1024;
        /** 孤儿并发上传会话超时自动清理时间，单位：100 ns Ticks（30 分钟） */
        private const long UploadSessionIdleTimeoutTicks = 30L * 60L * 10000000L;
        /** 触发放大 TCP 发送缓冲区的文件正文阈值，单位：Bytes（256 KiB） */
        private const int LargeDownloadThresholdBytes = 256 * 1024;
        private const int MaxHistoryEntries = 200;

        private static readonly ConcurrentBag<byte[]> chunkBufferPool = new ConcurrentBag<byte[]>();
        private static int pooledChunkCount;

        /**
         * @brief 从缓冲池租借上传分片字节数组（标准 8 MiB 优先复用池化 LOH 块）
         * @param[in] length 请求体精确字节长度，单位：Bytes
         * @return 长度等于 length 的字节数组
         */
        internal static byte[] RentChunkBuffer(int length) {
            if (length == StandardUploadChunkBytes) {
                byte[] pooled;
                if (chunkBufferPool.TryTake(out pooled)) {
                    Interlocked.Decrement(ref pooledChunkCount);
                    return pooled;
                }
            }
            return new byte[length];
        }

        /**
         * @brief 归还已落盘或已丢弃的标准 8 MiB 分片缓冲区至全局复用池
         * @param[in] buffer 待归还字节数组（调用方归还后不得再读写该引用）
         */
        internal static void ReturnChunkBuffer(byte[] buffer) {
            if (buffer == null || buffer.Length != StandardUploadChunkBytes) return;
            int after = Interlocked.Increment(ref pooledChunkCount);
            if (after <= MaxPooledChunkBuffers) {
                chunkBufferPool.Add(buffer);
            } else {
                Interlocked.Decrement(ref pooledChunkCount);
            }
        }

        private static void ClearChunkBufferPool() {
            byte[] item;
            while (chunkBufferPool.TryTake(out item)) {
                Interlocked.Decrement(ref pooledChunkCount);
            }
        }

        private readonly string sharedRoot;
        private readonly string sharedPrefix;
        private readonly int listenPort;
        private readonly int dufsPort;
        private readonly TcpListener listener;
        private readonly ConcurrentDictionary<string, DownloadTrackEntry> entries =
            new ConcurrentDictionary<string, DownloadTrackEntry>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, ParallelUploadSession> uploadSessions =
            new ConcurrentDictionary<string, ParallelUploadSession>(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> finishedOrder = new ConcurrentQueue<string>();
        private volatile bool stopped;
        private Thread acceptThread;

        /** 服务当前监听端口号 */
        public int Port { get { return listenPort; } }

        /**
         * @brief 构造服务端下载进度统计通道
         * @param[in] sharedDir 共享根目录绝对路径
         * @param[in] dufsPort  主文件服务 dufs 监听端口（用于 Origin 校验）
         * @param[in] port      本服务监听端口（建议位于 5001~5049 区间）
         */
        public DownloadProgressServer(string sharedDir, int dufsPort, int port) {
            sharedRoot = Path.GetFullPath(sharedDir);
            string root = Path.GetPathRoot(sharedRoot);
            if (!string.IsNullOrEmpty(root) && sharedRoot.Length > root.Length) {
                sharedRoot = sharedRoot.TrimEnd(Path.DirectorySeparatorChar);
            }
            sharedPrefix = sharedRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            this.dufsPort = dufsPort;
            this.listenPort = port;
            listener = new TcpListener(IPAddress.Any, port);
        }

        /**
         * @brief 启动全网卡 TCP 监听后台线程
         */
        public void Start() {
            listener.Start(64);
            acceptThread = new Thread(AcceptLoop) {
                IsBackground = true,
                Name = "DownloadProgressAccept"
            };
            acceptThread.Start();
        }

        /**
         * @brief 停止监听并释放 Socket 资源
         */
        public void Stop() {
            stopped = true;
            try { listener.Stop(); } catch (Exception) {}
            CleanupAllUploadSessions();
            ClearChunkBufferPool();
        }

        private void AcceptLoop() {
            while (!stopped) {
                try {
                    TcpClient client = listener.AcceptTcpClient();
                    client.NoDelay = true;
                    ThreadPool.QueueUserWorkItem(delegate { HandleClient(client); });
                } catch (SocketException) {
                    if (stopped) return;
                } catch (ObjectDisposedException) {
                    return;
                }
            }
        }

        /* ---------- HTTP 请求分发（短接口支持 keep-alive 长连接以消除 TimeWait 堆积） ---------- */

        private void HandleClient(TcpClient client) {
            using (client) {
                client.ReceiveTimeout = 15000;
                client.SendTimeout = 120000;
                NetworkStream stream = client.GetStream();
                string allowOrigin = null;
                int handledCount = 0;
                bool receiveBufferExpanded = false;
                try {
                    while (!stopped && handledCount < 2000) {
                        string requestLine;
                        try {
                            requestLine = ReadLineAscii(stream);
                        } catch (IOException) {
                            /* keep-alive 空闲超时关闭 */
                            return;
                        }
                        if (string.IsNullOrEmpty(requestLine)) return;
                        handledCount++;
                        string[] parts = requestLine.Split(' ');
                        if (parts.Length < 2) return;
                        string method = parts[0].ToUpperInvariant();
                        string rawTarget = parts[1];

                        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        string line;
                        while ((line = ReadLineAscii(stream)) != null && line.Length > 0) {
                            int colon = line.IndexOf(':');
                            if (colon > 0) {
                                headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
                            }
                        }

                        allowOrigin = null;
                        string reqOrigin = headers.ContainsKey("Origin") ? headers["Origin"] : null;
                        if (IsOriginAllowed(reqOrigin)) {
                            allowOrigin = reqOrigin.Trim();
                        }

                        string connHeader = headers.ContainsKey("Connection") ? headers["Connection"] : "";
                        bool clientWantsKeepAlive = !connHeader.Equals("close", StringComparison.OrdinalIgnoreCase);

                        if (method == "OPTIONS") {
                            WriteJson(stream, 204, "No Content", "", allowOrigin, clientWantsKeepAlive);
                            if (!clientWantsKeepAlive) return;
                            continue;
                        }

                        int qIdx = rawTarget.IndexOf('?');
                        string path = qIdx >= 0 ? rawTarget.Substring(0, qIdx) : rawTarget;
                        var query = ParseQueryString(qIdx >= 0 ? rawTarget.Substring(qIdx + 1) : "");

                        if (method == "GET" && path == "/__dl/info") {
                            WriteJson(stream, 200, "OK", "{\"ok\":true,\"port\":" + listenPort + ",\"parallel_upload\":true}", allowOrigin, clientWantsKeepAlive);
                            if (!clientWantsKeepAlive) return;
                            continue;
                        }

                        if (method == "GET" && path == "/__dl/progress") {
                            HandleProgressQuery(stream, query, allowOrigin, clientWantsKeepAlive);
                            if (!clientWantsKeepAlive) return;
                            continue;
                        }

                        if ((method == "GET" || method == "HEAD") && path == "/__dl/file") {
                            HandleFileDownload(client, stream, method == "HEAD", query, headers, allowOrigin);
                            /* 大文件流式传输完成后立即关闭该连接 */
                            return;
                        }

                        if (path.StartsWith("/__ul/", StringComparison.Ordinal)) {
                            /* 浏览器跨域写请求必须命中局域网/回环 Origin 白名单，防止跨站 CSRF */
                            if (!string.IsNullOrEmpty(reqOrigin) && allowOrigin == null) {
                                WriteJson(stream, 403, "Forbidden", "{\"ok\":false,\"message\":\"Origin not allowed\"}", null, false);
                                return;
                            }
                            if (method == "POST" && path == "/__ul/init") {
                                if (!HandleParallelUploadInit(stream, query, headers, allowOrigin, clientWantsKeepAlive)) return;
                                if (!clientWantsKeepAlive) return;
                                continue;
                            }
                            if ((method == "POST" || method == "PUT") && path == "/__ul/chunk") {
                                if (!HandleParallelUploadChunk(client, stream, query, headers, allowOrigin, clientWantsKeepAlive, ref receiveBufferExpanded)) return;
                                if (!clientWantsKeepAlive) return;
                                continue;
                            }
                            if (method == "POST" && path == "/__ul/commit") {
                                if (!HandleParallelUploadCommit(stream, query, headers, allowOrigin, clientWantsKeepAlive)) return;
                                if (!clientWantsKeepAlive) return;
                                continue;
                            }
                            if (method == "POST" && path == "/__ul/abort") {
                                if (!HandleParallelUploadAbort(stream, query, headers, allowOrigin, clientWantsKeepAlive)) return;
                                if (!clientWantsKeepAlive) return;
                                continue;
                            }
                        }

                        WriteJson(stream, 404, "Not Found", "{\"ok\":false,\"message\":\"Not found\"}", allowOrigin, false);
                        return;
                    }
                } catch (IOException) {
                    /* 客户端主动取消/断开属正常现象 */
                } catch (SocketException) {
                } catch (Exception ex) {
                    try {
                        var serializer = new JavaScriptSerializer();
                        WriteJson(stream, 500, "Internal Server Error",
                            serializer.Serialize(new { ok = false, message = ex.Message }), allowOrigin, false);
                    } catch (Exception) {}
                }
            }
        }

        private void HandleProgressQuery(NetworkStream stream, Dictionary<string, string> query, string allowOrigin, bool keepAlive) {
            string idsRaw = query.ContainsKey("ids") ? query["ids"] : "";
            string[] ids = string.IsNullOrEmpty(idsRaw)
                ? new string[0]
                : idsRaw.Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);

            var tasks = new List<object>();
            long nowTicks = DateTime.UtcNow.Ticks;
            for (int i = 0; i < ids.Length && i < 100; i++) {
                string id = ids[i].Trim();
                if (!IsValidTrackId(id)) continue;

                DownloadTrackEntry entry;
                if (!entries.TryGetValue(id, out entry)) {
                    tasks.Add(new { id = id, isTracked = false, status = "waiting" });
                    continue;
                }

                long sent, total, speed;
                string status, err;
                int active;
                bool stalled = false;
                lock (entry.gate) {
                    sent = Interlocked.Read(ref entry.sentBytes);
                    total = entry.totalBytes;
                    status = entry.status;
                    err = entry.errorMessage;
                    active = entry.activeRequests;

                    /* 若连接活跃但超过 2 s 未写出任何新字节（例如 Chrome 弹安全确认或接收缓冲暂停），标记为 stalled 并清零速率 */
                    long lastWrite = Interlocked.Read(ref entry.lastWriteTicks);
                    long lastActive = Interlocked.Read(ref entry.lastActiveTicks);
                    long idleWriteTicks = nowTicks - lastWrite;
                    if (active > 0 && status == "downloading" && sent < total && idleWriteTicks > 20000000L) {
                        stalled = true;
                        entry.speedBps = 0;
                        entry.lastSampleTicks = nowTicks;
                        entry.lastSampleBytes = sent;
                    } else {
                        /* 计算即时滑动速率，单位：Bytes/s */
                        double elapsedSec = (nowTicks - entry.lastSampleTicks) / 10000000.0;
                        if (active > 0 && elapsedSec >= 0.25) {
                            long delta = Math.Max(0L, sent - entry.lastSampleBytes);
                            long instantSpeed = (long)(delta / elapsedSec);
                            entry.speedBps = entry.speedBps <= 0
                                ? instantSpeed
                                : (long)(entry.speedBps * 0.4 + instantSpeed * 0.6);
                            entry.lastSampleTicks = nowTicks;
                            entry.lastSampleBytes = sent;
                        } else if (active == 0) {
                            entry.speedBps = 0;
                        }
                    }
                    speed = entry.speedBps;

                    /* 若超过 5 秒无活跃连接且仍处于下载中则标记为已中断 */
                    if (active == 0 && status == "downloading" &&
                        (nowTicks - lastActive) > 50000000L) {
                        entry.status = "aborted";
                        status = "aborted";
                        MarkFinished(entry);
                    }
                }

                double eta = (!stalled && speed > 0 && total > sent) ? (double)(total - sent) / speed : 0;
                tasks.Add(new {
                    id = id,
                    isTracked = true,
                    status = status,
                    stalled = stalled,
                    sentBytes = sent,
                    totalBytes = total,
                    speedBps = speed,
                    etaSeconds = eta,
                    errorMessage = err
                });
            }

            var serializer = new JavaScriptSerializer();
            WriteJson(stream, 200, "OK", serializer.Serialize(new { ok = true, tasks = tasks }), allowOrigin, keepAlive);
        }

        private void HandleFileDownload(
            TcpClient client,
            NetworkStream stream,
            bool isHead,
            Dictionary<string, string> query,
            Dictionary<string, string> headers,
            string allowOrigin
        ) {
            string relPath = query.ContainsKey("path") ? query["path"] : "";
            string trackId = query.ContainsKey("id") ? query["id"] : "";

            string fullPath;
            if (!TryResolveSafePath(relPath, out fullPath)) {
                WriteJson(stream, 403, "Forbidden", "{\"ok\":false,\"message\":\"非法文件路径\"}", allowOrigin, false);
                return;
            }
            if (!File.Exists(fullPath)) {
                WriteJson(stream, 404, "Not Found", "{\"ok\":false,\"message\":\"文件不存在\"}", allowOrigin, false);
                return;
            }

            var fileInfo = new FileInfo(fullPath);
            long totalLength = fileInfo.Length;
            string etag = BuildWeakETag(fileInfo);
            string lastModified = fileInfo.LastWriteTimeUtc.ToString("R");
            string fileName = fileInfo.Name;

            long rangeStart = 0;
            long rangeEnd = totalLength > 0 ? totalLength - 1 : -1;
            bool isPartial = false;

            string rangeHeader = headers.ContainsKey("Range") ? headers["Range"] : null;
            string ifRangeHeader = headers.ContainsKey("If-Range") ? headers["If-Range"] : null;
            bool allowRange = string.IsNullOrEmpty(ifRangeHeader) ||
                              ifRangeHeader.Trim().Equals(etag, StringComparison.OrdinalIgnoreCase) ||
                              ifRangeHeader.Trim().Equals(lastModified, StringComparison.OrdinalIgnoreCase);

            if (allowRange && !string.IsNullOrEmpty(rangeHeader) && totalLength > 0) {
                long parsedStart, parsedEnd;
                if (TryParseRange(rangeHeader, totalLength, out parsedStart, out parsedEnd)) {
                    rangeStart = parsedStart;
                    rangeEnd = parsedEnd;
                    isPartial = true;
                } else {
                    var errHead = new StringBuilder();
                    errHead.Append("HTTP/1.1 416 Range Not Satisfiable\r\n");
                    errHead.Append("Content-Range: bytes */").Append(totalLength).Append("\r\n");
                    errHead.Append("Content-Length: 0\r\n");
                    AppendCorsHeaders(errHead, allowOrigin);
                    errHead.Append("Connection: close\r\n\r\n");
                    byte[] eb = Encoding.ASCII.GetBytes(errHead.ToString());
                    stream.Write(eb, 0, eb.Length);
                    return;
                }
            }

            long contentLength = totalLength == 0 ? 0 : (rangeEnd - rangeStart + 1);
            if (!isHead && contentLength >= LargeDownloadThresholdBytes) {
                /* 仅对大文件流式发送连接放大内核发送缓冲，满足高带宽 Wi-Fi/2.5GbE 的 BDP 窗口需求 */
                try {
                    client.SendBufferSize = LargeDownloadSendBufferBytes;
                } catch (SocketException) {}
            }
            string contentDisposition = BuildContentDisposition(fileName);

            var sb = new StringBuilder();
            sb.Append(isPartial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
            sb.Append("Content-Type: application/octet-stream\r\n");
            sb.Append("Content-Disposition: ").Append(contentDisposition).Append("\r\n");
            sb.Append("Content-Length: ").Append(contentLength).Append("\r\n");
            sb.Append("Accept-Ranges: bytes\r\n");
            sb.Append("ETag: ").Append(etag).Append("\r\n");
            sb.Append("Last-Modified: ").Append(lastModified).Append("\r\n");
            sb.Append("X-Content-Type-Options: nosniff\r\n");
            sb.Append("Cache-Control: no-store\r\n");
            if (isPartial) {
                sb.Append("Content-Range: bytes ").Append(rangeStart).Append('-').Append(rangeEnd).Append('/').Append(totalLength).Append("\r\n");
            }
            AppendCorsHeaders(sb, allowOrigin);
            sb.Append("Connection: close\r\n\r\n");

            byte[] headBytes = Encoding.ASCII.GetBytes(sb.ToString());
            stream.Write(headBytes, 0, headBytes.Length);
            stream.Flush();

            if (isHead || contentLength == 0) {
                if (!isHead && IsValidTrackId(trackId)) {
                    DownloadTrackEntry emptyEntry = GetOrCreateTrackEntry(trackId, relPath, totalLength, totalLength);
                    lock (emptyEntry.gate) {
                        Interlocked.Exchange(ref emptyEntry.sentBytes, totalLength);
                        emptyEntry.status = "completed";
                        MarkFinished(emptyEntry);
                    }
                }
                return;
            }

            DownloadTrackEntry track = null;
            if (IsValidTrackId(trackId)) {
                track = GetOrCreateTrackEntry(trackId, relPath, totalLength, rangeStart);
                lock (track.gate) {
                    track.activeRequests++;
                    track.status = "downloading";
                    track.errorMessage = "";
                    long initTicks = DateTime.UtcNow.Ticks;
                    track.UpdateProgressAtomic(rangeStart, initTicks);
                    if (rangeStart > track.lastSampleBytes) {
                        track.lastSampleBytes = rangeStart;
                    }
                }
            }

            long currentSent = rangeStart;
            bool completedAll = false;
            try {
                byte[] buffer = new byte[BufferSizeBytes];
                long remaining = contentLength;
                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, BufferSizeBytes, FileOptions.SequentialScan)) {
                    if (rangeStart > 0) fs.Seek(rangeStart, SeekOrigin.Begin);
                    while (remaining > 0 && !stopped) {
                        int toRead = (int)Math.Min(remaining, buffer.Length);
                        int read = fs.Read(buffer, 0, toRead);
                        if (read <= 0) break;
                        stream.Write(buffer, 0, read);
                        remaining -= read;
                        currentSent += read;

                        if (track != null) {
                            /* 热循环内采用无锁原子更新，避免与前端轮询线程争夺 lock */
                            track.UpdateProgressAtomic(currentSent, DateTime.UtcNow.Ticks);
                        }
                    }
                }
                stream.Flush();
                completedAll = (remaining == 0 && (rangeEnd == totalLength - 1));
            } catch (IOException) {
                /* 客户端中断、暂停或取消 */
            } catch (SocketException) {
            } catch (Exception ex) {
                if (track != null) {
                    lock (track.gate) {
                        track.errorMessage = ex.Message;
                        track.status = "error";
                    }
                }
            } finally {
                if (track != null) {
                    lock (track.gate) {
                        track.activeRequests = Math.Max(0, track.activeRequests - 1);
                        Interlocked.Exchange(ref track.lastActiveTicks, DateTime.UtcNow.Ticks);
                        long latestSent = Interlocked.Read(ref track.sentBytes);
                        if (completedAll || latestSent >= totalLength) {
                            Interlocked.Exchange(ref track.sentBytes, totalLength);
                            track.status = "completed";
                            track.speedBps = 0;
                            MarkFinished(track);
                        } else if (track.activeRequests == 0 && track.status == "downloading") {
                            /* 保持 downloading 短暂窗口以允许浏览器 Range 暂停后恢复，超时后由轮询标记 aborted */
                            track.speedBps = 0;
                        }
                    }
                }
            }
        }

        /* ---------- 多路并发分片直写上传（零合并拷贝） ---------- */

        private bool HandleParallelUploadInit(
            NetworkStream stream,
            Dictionary<string, string> query,
            Dictionary<string, string> headers,
            string allowOrigin,
            bool keepAlive
        ) {
            if (!DrainSmallBody(stream, headers)) {
                WriteJson(stream, 400, "Bad Request", "{\"ok\":false,\"message\":\"Invalid body\"}", allowOrigin, false);
                return false;
            }
            CleanupExpiredUploadSessions();

            string relPath = query.ContainsKey("path") ? query["path"] : "";
            string sizeStr = query.ContainsKey("size") ? query["size"] : "";
            long totalBytes;
            if (!long.TryParse(sizeStr, out totalBytes) || totalBytes < 0) {
                WriteJson(stream, 400, "Bad Request", "{\"ok\":false,\"message\":\"非法文件大小\"}", allowOrigin, keepAlive);
                return true;
            }

            string fullPath;
            if (!TryResolveSafePath(relPath, out fullPath)) {
                WriteJson(stream, 403, "Forbidden", "{\"ok\":false,\"message\":\"非法目标路径\"}", allowOrigin, keepAlive);
                return true;
            }

            string parentDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parentDir)) {
                Directory.CreateDirectory(parentDir);
            }

            string uploadId = "ul_" + Guid.NewGuid().ToString("N");
            string tempPath = fullPath + ".lan-up-" + uploadId;
            FileStream seqWriter = null;
            try {
                /* 严禁 SetLength + 随机 Seek：打开单流顺序 FileStream，后续严格从 0 连续顺序写盘，彻底消除 NTFS VDL 填零与 HDD 寻道 */
                seqWriter = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, BufferSizeBytes);
            } catch (Exception ex) {
                if (seqWriter != null) { try { seqWriter.Dispose(); } catch (Exception) {} }
                TryDeleteFileQuietly(tempPath);
                var serializer = new JavaScriptSerializer();
                WriteJson(stream, 500, "Internal Server Error",
                    serializer.Serialize(new { ok = false, message = "创建临时文件失败: " + ex.Message }), allowOrigin, false);
                return false;
            }

            var session = new ParallelUploadSession {
                id = uploadId,
                targetPath = fullPath,
                tempPath = tempPath,
                totalBytes = totalBytes,
                writer = seqWriter,
                lastActiveTicks = DateTime.UtcNow.Ticks
            };
            uploadSessions[uploadId] = session;

            WriteJson(stream, 200, "OK", "{\"ok\":true,\"uploadId\":\"" + uploadId + "\"}", allowOrigin, keepAlive);
            return true;
        }

        private bool HandleParallelUploadChunk(
            TcpClient client,
            NetworkStream stream,
            Dictionary<string, string> query,
            Dictionary<string, string> headers,
            string allowOrigin,
            bool keepAlive,
            ref bool receiveBufferExpanded
        ) {
            /* 优先读取固定 URL 模式的请求头（命中 OPTIONS 预检缓存），同时向下兼容原 URL Query 参数 */
            string uploadId = (headers.ContainsKey("X-Upload-Id") && !string.IsNullOrEmpty(headers["X-Upload-Id"]))
                ? headers["X-Upload-Id"].Trim()
                : (query.ContainsKey("id") ? query["id"] : "");
            string offsetStr = (headers.ContainsKey("X-Chunk-Offset") && !string.IsNullOrEmpty(headers["X-Chunk-Offset"]))
                ? headers["X-Chunk-Offset"].Trim()
                : (query.ContainsKey("offset") ? query["offset"] : "");
            long offset;
            long contentLength;

            if (!IsValidTrackId(uploadId) ||
                !long.TryParse(offsetStr, out offset) || offset < 0 ||
                !headers.ContainsKey("Content-Length") ||
                !long.TryParse(headers["Content-Length"], out contentLength) ||
                contentLength < 0 || contentLength > MaxUploadChunkBytes) {
                WriteJson(stream, 400, "Bad Request", "{\"ok\":false,\"message\":\"非法分片参数\"}", allowOrigin, false);
                return false;
            }

            ParallelUploadSession session;
            if (!uploadSessions.TryGetValue(uploadId, out session)) {
                WriteJson(stream, 404, "Not Found", "{\"ok\":false,\"message\":\"上传会话不存在或已过期\"}", allowOrigin, false);
                return false;
            }

            if (offset + contentLength > session.totalBytes) {
                WriteJson(stream, 400, "Bad Request", "{\"ok\":false,\"message\":\"分片偏移越界\"}", allowOrigin, false);
                return false;
            }

            if (!receiveBufferExpanded) {
                try {
                    client.ReceiveBufferSize = LargeUploadReceiveBufferBytes;
                    receiveBufferExpanded = true;
                } catch (SocketException) {}
            }

            lock (session.gate) {
                if (session.aborted || session.committed) {
                    WriteJson(stream, 409, "Conflict", "{\"ok\":false,\"message\":\"上传会话已结束\"}", allowOrigin, false);
                    return false;
                }
                session.activeWriters++;
                Interlocked.Exchange(ref session.lastActiveTicks, DateTime.UtcNow.Ticks);
            }

            int prevTimeout = client.ReceiveTimeout;
            bool bodyCompleted = false;
            byte[] chunkData = null;
            bool bufferTransferred = false;
            try {
                client.ReceiveTimeout = 60000;
                chunkData = RentChunkBuffer((int)contentLength);
                int received = 0;
                while (received < chunkData.Length) {
                    if (stopped || session.aborted) {
                        return false;
                    }
                    int want = Math.Min(chunkData.Length - received, BufferSizeBytes);
                    int read = stream.Read(chunkData, received, want);
                    if (read <= 0) {
                        return false;
                    }
                    received += read;
                }
                bodyCompleted = true;

                /* 乱序内存背压：仅对超前分片限流，nextWriteOffset 命中块绝不阻塞，彻底杜绝死锁 */
                bool becomeFlusher = false;
                lock (session.gate) {
                    while (!stopped && !session.aborted && !session.committed &&
                           offset > session.nextWriteOffset &&
                           session.pendingBytes >= MaxPendingReorderBytes) {
                        Monitor.Wait(session.gate, 200);
                    }
                    if (stopped || session.aborted || session.committed) {
                        WriteJson(stream, 409, "Conflict", "{\"ok\":false,\"message\":\"上传会话已取消\"}", allowOrigin, false);
                        return false;
                    }
                    if (contentLength > 0 && offset >= session.nextWriteOffset) {
                        byte[] existing;
                        if (session.pendingChunks.TryGetValue(offset, out existing)) {
                            session.pendingBytes -= existing.Length;
                            ReturnChunkBuffer(existing);
                        }
                        session.pendingChunks[offset] = chunkData;
                        bufferTransferred = true;
                        session.pendingBytes += chunkData.Length;
                    }
                    Interlocked.Exchange(ref session.lastActiveTicks, DateTime.UtcNow.Ticks);
                    if (!session.flushing && session.pendingChunks.ContainsKey(session.nextWriteOffset)) {
                        session.flushing = true;
                        becomeFlusher = true;
                    }
                }

                /* 单流严格顺序刷盘（锁外执行 I/O，不阻塞其余 3 路网络并发接收） */
                if (becomeFlusher) {
                    FlushOrderedChunks(session);
                }

                WriteJson(stream, 200, "OK", "{\"ok\":true,\"written\":" + contentLength + "}", allowOrigin, keepAlive);
                return true;
            } finally {
                if (!bufferTransferred && chunkData != null) {
                    ReturnChunkBuffer(chunkData);
                }
                try { client.ReceiveTimeout = prevTimeout; } catch (Exception) {}
                bool shouldDeleteTemp = false;
                lock (session.gate) {
                    session.activeWriters = Math.Max(0, session.activeWriters - 1);
                    Interlocked.Exchange(ref session.lastActiveTicks, DateTime.UtcNow.Ticks);
                    if (session.aborted && session.activeWriters == 0 && !session.flushing) {
                        session.CloseWriterLocked();
                        shouldDeleteTemp = true;
                    }
                    Monitor.PulseAll(session.gate);
                }
                if (shouldDeleteTemp) {
                    TryDeleteFileQuietly(session.tempPath);
                }
                if (!bodyCompleted) {
                    /* 未读完请求体时必须关闭连接，避免 keep-alive 流错位 */
                }
            }
        }

        private void FlushOrderedChunks(ParallelUploadSession session) {
            try {
                while (true) {
                    byte[] nextData = null;
                    FileStream targetWriter = null;
                    lock (session.gate) {
                        if (stopped || session.aborted || session.committed || session.writer == null) {
                            break;
                        }
                        if (!session.pendingChunks.TryGetValue(session.nextWriteOffset, out nextData)) {
                            break;
                        }
                        session.pendingChunks.Remove(session.nextWriteOffset);
                        session.pendingBytes -= nextData.Length;
                        targetWriter = session.writer;
                    }

                    int writtenLen = nextData.Length;
                    try {
                        /* 严格顺序写入，无 Seek、无 VDL 零填充，对 HDD 最友好 */
                        targetWriter.Write(nextData, 0, writtenLen);
                    } finally {
                        byte[] toReturn = nextData;
                        nextData = null;
                        ReturnChunkBuffer(toReturn);
                    }

                    lock (session.gate) {
                        session.nextWriteOffset += writtenLen;
                        Interlocked.Exchange(ref session.lastActiveTicks, DateTime.UtcNow.Ticks);
                        Monitor.PulseAll(session.gate);
                    }
                }
            } catch (Exception) {
                lock (session.gate) {
                    session.aborted = true;
                    Monitor.PulseAll(session.gate);
                }
            } finally {
                bool shouldDeleteTemp = false;
                lock (session.gate) {
                    session.flushing = false;
                    if (session.aborted && session.activeWriters == 0) {
                        session.CloseWriterLocked();
                        shouldDeleteTemp = true;
                    }
                    Monitor.PulseAll(session.gate);
                }
                if (shouldDeleteTemp) {
                    TryDeleteFileQuietly(session.tempPath);
                }
            }
        }

        private bool HandleParallelUploadCommit(
            NetworkStream stream,
            Dictionary<string, string> query,
            Dictionary<string, string> headers,
            string allowOrigin,
            bool keepAlive
        ) {
            if (!DrainSmallBody(stream, headers)) {
                WriteJson(stream, 400, "Bad Request", "{\"ok\":false,\"message\":\"Invalid body\"}", allowOrigin, false);
                return false;
            }

            string uploadId = query.ContainsKey("id") ? query["id"] : "";
            ParallelUploadSession session;
            if (!IsValidTrackId(uploadId) || !uploadSessions.TryGetValue(uploadId, out session)) {
                WriteJson(stream, 404, "Not Found", "{\"ok\":false,\"message\":\"上传会话不存在\"}", allowOrigin, keepAlive);
                return true;
            }

            /* 若仍有极短的尾部顺序刷盘在进行，短暂等待其完成 */
            long waitDeadline = DateTime.UtcNow.Ticks + 15L * 10000000L;
            bool needFinalFlush = false;
            lock (session.gate) {
                while (!session.aborted && !session.committed &&
                       (session.activeWriters > 0 || session.flushing) &&
                       DateTime.UtcNow.Ticks < waitDeadline) {
                    Monitor.Wait(session.gate, 100);
                }
                if (!session.aborted && !session.committed &&
                    session.activeWriters == 0 && !session.flushing &&
                    session.pendingChunks.ContainsKey(session.nextWriteOffset)) {
                    session.flushing = true;
                    needFinalFlush = true;
                }
            }
            if (needFinalFlush) {
                FlushOrderedChunks(session);
            }

            lock (session.gate) {
                if (session.aborted) {
                    WriteJson(stream, 409, "Conflict", "{\"ok\":false,\"message\":\"上传已取消\"}", allowOrigin, keepAlive);
                    return true;
                }
                if (session.committed) {
                    WriteJson(stream, 200, "OK", "{\"ok\":true}", allowOrigin, keepAlive);
                    return true;
                }
                if (session.activeWriters > 0 || session.flushing) {
                    WriteJson(stream, 409, "Conflict", "{\"ok\":false,\"message\":\"仍有分片正在写入\"}", allowOrigin, keepAlive);
                    return true;
                }
                if (session.nextWriteOffset != session.totalBytes || session.pendingChunks.Count > 0) {
                    session.aborted = true;
                    session.CloseWriterLocked();
                    Monitor.PulseAll(session.gate);
                    uploadSessions.TryRemove(uploadId, out session);
                    TryDeleteFileQuietly(session.tempPath);
                    WriteJson(stream, 400, "Bad Request", "{\"ok\":false,\"message\":\"文件分片不完整\"}", allowOrigin, keepAlive);
                    return true;
                }
                session.committed = true;
                session.CloseWriterLocked();
                Monitor.PulseAll(session.gate);
            }

            ParallelUploadSession removed;
            uploadSessions.TryRemove(uploadId, out removed);

            try {
                if (!File.Exists(session.tempPath)) {
                    WriteJson(stream, 500, "Internal Server Error", "{\"ok\":false,\"message\":\"临时文件丢失\"}", allowOrigin, keepAlive);
                    return true;
                }
                var tempInfo = new FileInfo(session.tempPath);
                if (tempInfo.Length != session.totalBytes) {
                    TryDeleteFileQuietly(session.tempPath);
                    WriteJson(stream, 400, "Bad Request", "{\"ok\":false,\"message\":\"文件大小校验不一致\"}", allowOrigin, keepAlive);
                    return true;
                }

                string finalPath = session.targetPath;
                if (File.Exists(finalPath) || Directory.Exists(finalPath)) {
                    finalPath = FindNonConflictingPath(finalPath);
                }
                File.Move(session.tempPath, finalPath);
                var serializer = new JavaScriptSerializer();
                WriteJson(stream, 200, "OK", serializer.Serialize(new { ok = true, filename = Path.GetFileName(finalPath) }), allowOrigin, keepAlive);
                return true;
            } catch (Exception ex) {
                TryDeleteFileQuietly(session.tempPath);
                var serializer = new JavaScriptSerializer();
                WriteJson(stream, 500, "Internal Server Error",
                    serializer.Serialize(new { ok = false, message = "提交落盘失败: " + ex.Message }), allowOrigin, keepAlive);
                return true;
            }
        }

        private bool HandleParallelUploadAbort(
            NetworkStream stream,
            Dictionary<string, string> query,
            Dictionary<string, string> headers,
            string allowOrigin,
            bool keepAlive
        ) {
            if (!DrainSmallBody(stream, headers)) {
                WriteJson(stream, 400, "Bad Request", "{\"ok\":false,\"message\":\"Invalid body\"}", allowOrigin, false);
                return false;
            }

            string uploadId = query.ContainsKey("id") ? query["id"] : "";
            ParallelUploadSession session;
            if (IsValidTrackId(uploadId) && uploadSessions.TryRemove(uploadId, out session)) {
                bool canDeleteNow = false;
                lock (session.gate) {
                    session.aborted = true;
                    canDeleteNow = (session.activeWriters == 0 && !session.flushing && !session.committed);
                    if (canDeleteNow) session.CloseWriterLocked();
                    Monitor.PulseAll(session.gate);
                }
                if (canDeleteNow) {
                    TryDeleteFileQuietly(session.tempPath);
                }
            }
            WriteJson(stream, 200, "OK", "{\"ok\":true}", allowOrigin, keepAlive);
            return true;
        }

        private static bool DrainSmallBody(Stream stream, Dictionary<string, string> headers) {
            if (!headers.ContainsKey("Content-Length")) return true;
            long len;
            if (!long.TryParse(headers["Content-Length"], out len) || len < 0 || len > 16384) return false;
            if (len == 0) return true;
            byte[] discard = new byte[(int)len];
            int offset = 0;
            while (offset < discard.Length) {
                int r = stream.Read(discard, offset, discard.Length - offset);
                if (r <= 0) return false;
                offset += r;
            }
            return true;
        }

        private static string FindNonConflictingPath(string destination) {
            string dir = Path.GetDirectoryName(destination);
            string nameOnly = Path.GetFileNameWithoutExtension(destination);
            string ext = Path.GetExtension(destination);
            int idx = 1;
            string candidate;
            do {
                candidate = Path.Combine(dir, string.Format("{0} ({1}){2}", nameOnly, idx++, ext));
            } while (File.Exists(candidate) || Directory.Exists(candidate));
            return candidate;
        }

        private static void TryDeleteFileQuietly(string path) {
            try {
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path);
            } catch (Exception) {}
        }

        private void CleanupExpiredUploadSessions() {
            long now = DateTime.UtcNow.Ticks;
            foreach (KeyValuePair<string, ParallelUploadSession> kv in uploadSessions) {
                ParallelUploadSession s = kv.Value;
                long last = Interlocked.Read(ref s.lastActiveTicks);
                if ((now - last) <= UploadSessionIdleTimeoutTicks) continue;
                ParallelUploadSession removed;
                if (uploadSessions.TryRemove(kv.Key, out removed)) {
                    bool deleteNow = false;
                    lock (removed.gate) {
                        removed.aborted = true;
                        deleteNow = (removed.activeWriters == 0 && !removed.flushing && !removed.committed);
                        if (deleteNow) removed.CloseWriterLocked();
                        Monitor.PulseAll(removed.gate);
                    }
                    if (deleteNow) TryDeleteFileQuietly(removed.tempPath);
                }
            }
        }

        private void CleanupAllUploadSessions() {
            foreach (KeyValuePair<string, ParallelUploadSession> kv in uploadSessions) {
                ParallelUploadSession removed;
                if (uploadSessions.TryRemove(kv.Key, out removed)) {
                    lock (removed.gate) {
                        removed.aborted = true;
                        removed.CloseWriterLocked();
                        Monitor.PulseAll(removed.gate);
                    }
                    if (!removed.committed) TryDeleteFileQuietly(removed.tempPath);
                }
            }
        }

        /* ---------- 安全校验与工具方法 ---------- */

        private bool IsOriginAllowed(string originHeader) {
            if (string.IsNullOrEmpty(originHeader)) return false;
            try {
                var uri = new Uri(originHeader.Trim());
                if (uri.Scheme != "http" && uri.Scheme != "https") return false;
                if (uri.Port != dufsPort && uri.Port != listenPort) return false;
                string host = uri.Host;
                if (host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                    host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) {
                    return true;
                }
                IPAddress ip;
                if (IPAddress.TryParse(host, out ip) && ip.AddressFamily == AddressFamily.InterNetwork) {
                    byte[] b = ip.GetAddressBytes();
                    if (b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168)) {
                        return true;
                    }
                }
                return false;
            } catch (Exception) {
                return false;
            }
        }

        private bool TryResolveSafePath(string relPath, out string resolved) {
            resolved = null;
            if (string.IsNullOrEmpty(relPath)) return false;
            string cleaned = relPath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            if (cleaned.IndexOf(':') >= 0 || cleaned.IndexOf('\0') >= 0) return false;
            string[] segments = cleaned.Split(new char[] { Path.DirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) return false;
            for (int i = 0; i < segments.Length; i++) {
                string seg = segments[i];
                if (seg == "." || seg == "..") return false;
            }
            /* 禁止暴露内部隐藏状态、本地复制或并发上传临时分片 */
            string leaf = segments[segments.Length - 1];
            if (leaf.IndexOf(".lan-part-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                leaf.IndexOf(".lan-up-", StringComparison.OrdinalIgnoreCase) >= 0) return false;

            string combined = Path.Combine(sharedRoot, string.Join(Path.DirectorySeparatorChar.ToString(), segments));
            string full = Path.GetFullPath(combined);
            if (!full.StartsWith(sharedPrefix, StringComparison.OrdinalIgnoreCase)) return false;
            resolved = full;
            return true;
        }

        private static bool IsValidTrackId(string id) {
            if (string.IsNullOrEmpty(id) || id.Length > 80) return false;
            for (int i = 0; i < id.Length; i++) {
                char c = id[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9') || c == '_' || c == '-';
                if (!ok) return false;
            }
            return true;
        }

        private DownloadTrackEntry GetOrCreateTrackEntry(string id, string relPath, long totalBytes, long initialOffset) {
            return entries.GetOrAdd(id, delegate(string key) {
                long now = DateTime.UtcNow.Ticks;
                return new DownloadTrackEntry {
                    id = key,
                    relativePath = relPath,
                    totalBytes = totalBytes,
                    sentBytes = initialOffset,
                    lastSampleBytes = initialOffset,
                    lastSampleTicks = now,
                    lastWriteTicks = now,
                    lastActiveTicks = now,
                    status = "downloading"
                };
            });
        }

        private void MarkFinished(DownloadTrackEntry entry) {
            if (entry.finishedTicks != 0) return;
            entry.finishedTicks = DateTime.UtcNow.Ticks;
            finishedOrder.Enqueue(entry.id);
            while (finishedOrder.Count > MaxHistoryEntries) {
                string oldId;
                if (!finishedOrder.TryDequeue(out oldId)) break;
                DownloadTrackEntry oldEntry;
                if (entries.TryGetValue(oldId, out oldEntry)) {
                    if (oldEntry.activeRequests == 0 &&
                        (oldEntry.status == "completed" || oldEntry.status == "aborted" || oldEntry.status == "error")) {
                        entries.TryRemove(oldId, out oldEntry);
                    }
                }
            }
        }

        private static string BuildWeakETag(FileInfo info) {
            return string.Format("\"{0:x}-{1:x}\"", info.Length, info.LastWriteTimeUtc.Ticks);
        }

        private static string BuildContentDisposition(string filename) {
            var ascii = new StringBuilder();
            for (int i = 0; i < filename.Length; i++) {
                char c = filename[i];
                if (c >= 0x20 && c <= 0x7E && c != '"' && c != '\\' && c != ';') ascii.Append(c);
                else ascii.Append('_');
            }
            string utf8Encoded = Uri.EscapeDataString(filename);
            return "attachment; filename=\"" + ascii.ToString() + "\"; filename*=UTF-8''" + utf8Encoded;
        }

        private static bool TryParseRange(string header, long totalLength, out long start, out long end) {
            start = 0;
            end = totalLength - 1;
            if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
            string spec = header.Substring(6).Trim();
            int comma = spec.IndexOf(',');
            if (comma >= 0) spec = spec.Substring(0, comma).Trim();
            int dash = spec.IndexOf('-');
            if (dash < 0) return false;

            string left = spec.Substring(0, dash).Trim();
            string right = spec.Substring(dash + 1).Trim();
            if (left.Length == 0 && right.Length == 0) return false;

            if (left.Length == 0) {
                long suffix;
                if (!long.TryParse(right, out suffix) || suffix <= 0) return false;
                start = Math.Max(0, totalLength - suffix);
                end = totalLength - 1;
                return start <= end;
            }

            if (!long.TryParse(left, out start) || start < 0 || start >= totalLength) return false;
            if (right.Length > 0) {
                if (!long.TryParse(right, out end) || end < start) return false;
                if (end >= totalLength) end = totalLength - 1;
            } else {
                end = totalLength - 1;
            }
            return true;
        }

        private static Dictionary<string, string> ParseQueryString(string query) {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query)) return dict;
            string[] pairs = query.Split('&');
            for (int i = 0; i < pairs.Length; i++) {
                if (string.IsNullOrEmpty(pairs[i])) continue;
                int eq = pairs[i].IndexOf('=');
                if (eq < 0) {
                    dict[Uri.UnescapeDataString(pairs[i].Replace('+', ' '))] = "";
                } else {
                    string k = Uri.UnescapeDataString(pairs[i].Substring(0, eq).Replace('+', ' '));
                    string v = Uri.UnescapeDataString(pairs[i].Substring(eq + 1).Replace('+', ' '));
                    dict[k] = v;
                }
            }
            return dict;
        }

        private static string ReadLineAscii(Stream stream) {
            var bytes = new List<byte>();
            int value;
            while ((value = stream.ReadByte()) >= 0 && value != 10) {
                if (value != 13) bytes.Add((byte)value);
                if (bytes.Count > 65536) throw new IOException("请求头过长");
            }
            if (value < 0 && bytes.Count == 0) return null;
            return Encoding.ASCII.GetString(bytes.ToArray());
        }

        private static void AppendCorsHeaders(StringBuilder sb, string allowOrigin) {
            if (string.IsNullOrEmpty(allowOrigin)) return;
            sb.Append("Access-Control-Allow-Origin: ").Append(allowOrigin).Append("\r\n");
            sb.Append("Vary: Origin\r\n");
            sb.Append("Access-Control-Allow-Methods: GET, HEAD, POST, PUT, OPTIONS\r\n");
            sb.Append("Access-Control-Allow-Headers: Range, If-Range, Content-Type, X-Upload-Id, X-Chunk-Offset\r\n");
            sb.Append("Access-Control-Expose-Headers: Content-Length, Content-Range, ETag, Last-Modified\r\n");
            sb.Append("Access-Control-Max-Age: 600\r\n");
        }

        private static void WriteJson(Stream output, int status, string reason, string json, string allowOrigin, bool keepAlive) {
            byte[] bytes = Encoding.UTF8.GetBytes(json ?? "");
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
            if (status != 204) {
                sb.Append("Content-Type: application/json; charset=utf-8\r\n");
            }
            sb.Append("Content-Length: ").Append(bytes.Length).Append("\r\n");
            sb.Append("X-Content-Type-Options: nosniff\r\n");
            sb.Append("Cache-Control: no-store\r\n");
            AppendCorsHeaders(sb, allowOrigin);
            if (keepAlive) {
                sb.Append("Connection: keep-alive\r\n");
                sb.Append("Keep-Alive: timeout=15, max=2000\r\n\r\n");
            } else {
                sb.Append("Connection: close\r\n\r\n");
            }
            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            output.Write(head, 0, head.Length);
            if (bytes.Length > 0 && status != 204) output.Write(bytes, 0, bytes.Length);
            output.Flush();
        }
    }
}
