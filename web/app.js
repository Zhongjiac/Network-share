/**
 * LAN Fast Share - 现代化网盘级核心应用 (100% 离线原生 ES6+)
 * 包含: SPA 目录导航、专业级传输任务中心 (流式上传/下载、断点续传、暂停/继续)、
 * 批量操作坞、多媒体/文本在线预览、纯前端 SVG 二维码生成器与 Toast 提示。
 */

(function () {
    'use strict';

    // 二维码引擎统一由独立脚本 qrcode.min.js 提供 (window.LanQRCode)

    // ==========================================================================
    // 1. 全局状态 (App State)
    // ==========================================================================
    const CLIPBOARD_FILE = '.lan-clipboard.json';

    const state = {
        currentPath: '/',   // 统一存储规范化未编码逻辑路径 (如 /中文#1/子目录)
        uriPrefix: '/',
        allowUpload: true,
        allowDelete: true,
        allowSearch: true,
        allowArchive: true,
        items: [],          // 当前目录或全局搜索返回的原始项目（已过滤内部状态文件）
        filteredItems: [],  // 过滤和排序后的项目
        selectedPaths: new Set(),
        lastSelectedIndex: -1,
        searchMode: 'current', // 'current' | 'global'
        searchQuery: '',
        viewMode: localStorage.getItem('lan_view_mode') || 'list',
        sortBy: localStorage.getItem('lan_sort_by') || 'name-asc',
        theme: localStorage.getItem('lan_theme') || 'light'
    };

    // ==========================================================================
    // 2. 辅助工具函数 (Utilities)
    // ==========================================================================
    function formatBytes(bytes) {
        if (!bytes || bytes <= 0) return '0 B';
        const k = 1024;
        const sizes = ['B', 'KB', 'MB', 'GB', 'TB'];
        const i = Math.floor(Math.log(bytes) / Math.log(k));
        return parseFloat((bytes / Math.pow(k, i)).toFixed(2)) + ' ' + sizes[i];
    }

    function formatSpeed(bytesPerSec) {
        if (!bytesPerSec || bytesPerSec <= 0) return '0.0 MB/s';
        const mb = bytesPerSec / (1024 * 1024);
        if (mb >= 1) return mb.toFixed(1) + ' MB/s';
        const kb = bytesPerSec / 1024;
        return kb.toFixed(1) + ' KB/s';
    }

    function formatTime(timestamp) {
        if (!timestamp) return '-';
        const d = new Date(timestamp);
        const pad = (n) => String(n).padStart(2, '0');
        return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`;
    }

    function formatETA(seconds) {
        if (!seconds || seconds <= 0 || !isFinite(seconds)) return '--:--';
        const s = Math.floor(seconds);
        const m = Math.floor(s / 60);
        const sec = s % 60;
        return `${String(m).padStart(2, '0')}:${String(sec).padStart(2, '0')}`;
    }

    function normalizePath(path) {
        if (!path) return '/';
        let p = String(path).replace(/\\/g, '/').replace(/\/+/g, '/');
        if (!p.startsWith('/')) p = '/' + p;
        if (p.length > 1 && p.endsWith('/')) p = p.slice(0, -1);
        return p;
    }

    function decodePathname(pathname) {
        if (!pathname) return '/';
        const parts = String(pathname).split('/').filter(Boolean).map(seg => {
            try {
                return decodeURIComponent(seg);
            } catch (_) {
                return seg;
            }
        });
        return parts.length ? '/' + parts.join('/') : '/';
    }

    function joinLogicalPath(basePath, relativeName) {
        const cleanBase = normalizePath(basePath);
        const cleanRel = String(relativeName || '').replace(/\\/g, '/').replace(/^\/+|\/+$/g, '');
        if (!cleanRel) return cleanBase;
        return cleanBase === '/' ? '/' + cleanRel : cleanBase + '/' + cleanRel;
    }

    function encodePathSegments(logicalPath) {
        const clean = normalizePath(logicalPath);
        if (clean === '/') return '';
        return '/' + clean.slice(1).split('/').filter(Boolean).map(seg => encodeURIComponent(seg)).join('/');
    }

    function buildItemUrl(name) {
        return encodePathSegments(joinLogicalPath(state.currentPath, name)) || '/';
    }

    function buildDirJsonUrl(logicalPath, searchQuery = '') {
        const base = encodePathSegments(logicalPath);
        const q = String(searchQuery || '').trim();
        if (q) {
            return `${base}/?q=${encodeURIComponent(q)}&json&_t=${Date.now()}`;
        }
        return `${base}/?json&_t=${Date.now()}`;
    }

    function splitRelativeDir(name) {
        const clean = String(name || '').replace(/\\/g, '/');
        const idx = clean.lastIndexOf('/');
        if (idx === -1) return { dir: '', base: clean };
        return { dir: clean.slice(0, idx), base: clean.slice(idx + 1) };
    }

    function isHiddenSystemFile(item, dirPath = state.currentPath) {
        if (!item || !item.name) return false;
        const cleanName = String(item.name).replace(/\\/g, '/');
        if (cleanName === CLIPBOARD_FILE && normalizePath(dirPath) === '/') return true;
        return false;
    }

    function copyTextToClipboard(text) {
        const value = String(text || '');
        const fallback = () => new Promise((resolve, reject) => {
            try {
                const ta = document.createElement('textarea');
                ta.value = value;
                ta.style.position = 'fixed';
                ta.style.top = '-9999px';
                ta.style.opacity = '0';
                document.body.appendChild(ta);
                ta.focus();
                ta.select();
                const ok = document.execCommand('copy');
                document.body.removeChild(ta);
                if (ok) resolve(); else reject(new Error('execCommand copy failed'));
            } catch (err) {
                reject(err);
            }
        });
        if (navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
            return navigator.clipboard.writeText(value).catch(fallback);
        }
        return fallback();
    }

    function extractSafeUrls(text) {
        const matches = String(text || '').match(/https?:\/\/[^\s<>"'，。；！？）\]]+/gi) || [];
        const unique = [];
        for (const raw of matches) {
            try {
                const parsed = new URL(raw);
                if (parsed.protocol === 'http:' || parsed.protocol === 'https:') {
                    if (!unique.includes(parsed.href)) unique.push(parsed.href);
                }
            } catch (_) { }
            if (unique.length >= 3) break;
        }
        return unique;
    }

    function getFileExtension(filename) {
        const idx = filename.lastIndexOf('.');
        return idx !== -1 ? filename.slice(idx + 1).toLowerCase() : '';
    }

    function getFileIcon(item) {
        if (item.path_type === 'Dir' || item.path_type === 'SymlinkDir') {
            return '📁';
        }
        const ext = getFileExtension(item.name);
        const imgExts = ['jpg', 'jpeg', 'png', 'gif', 'webp', 'svg', 'bmp', 'ico'];
        const videoExts = ['mp4', 'webm', 'ogg', 'mov', 'mkv', 'avi', 'm4v'];
        const audioExts = ['mp3', 'wav', 'flac', 'aac', 'm4a', 'opus'];
        const archiveExts = ['zip', 'rar', '7z', 'tar', 'gz'];
        const codeExts = ['js', 'ts', 'jsx', 'tsx', 'html', 'css', 'json', 'py', 'c', 'h', 'cpp', 'rs', 'go', 'java', 'bat', 'ps1', 'sh'];
        const docExts = ['pdf', 'doc', 'docx', 'txt', 'md', 'csv'];

        if (imgExts.includes(ext)) return '🖼️';
        if (videoExts.includes(ext)) return '🎬';
        if (audioExts.includes(ext)) return '🎵';
        if (archiveExts.includes(ext)) return '📦';
        if (codeExts.includes(ext)) return '📝';
        if (docExts.includes(ext)) return '📄';
        return '📄';
    }

    function isImageFile(filename) {
        return ['jpg', 'jpeg', 'png', 'gif', 'webp', 'svg', 'bmp', 'ico'].includes(getFileExtension(filename));
    }
    function isVideoFile(filename) {
        return ['mp4', 'webm', 'ogg', 'mov', 'm4v'].includes(getFileExtension(filename));
    }
    function isAudioFile(filename) {
        return ['mp3', 'wav', 'flac', 'm4a', 'aac', 'opus'].includes(getFileExtension(filename));
    }
    function isPdfFile(filename) {
        return getFileExtension(filename) === 'pdf';
    }
    function isTextFile(filename) {
        const ext = getFileExtension(filename);
        return ['txt', 'md', 'json', 'js', 'ts', 'jsx', 'tsx', 'css', 'html', 'xml', 'csv', 'py', 'c', 'h', 'cpp', 'rs', 'go', 'java', 'sh', 'bat', 'ps1', 'log', 'yml', 'yaml', 'ini', 'conf', 'toml', 'sql'].includes(ext);
    }

    // ==========================================================================
    // 3. 轻提示系统 (Toast Notification)
    // ==========================================================================
    function showToast(message, type = 'info', duration = 3000) {
        const container = document.getElementById('toastContainer');
        const toast = document.createElement('div');
        toast.className = `toast ${type}`;
        const icons = { info: 'ℹ️', success: '✅', error: '❌' };
        toast.innerHTML = `<span>${icons[type] || 'ℹ️'}</span><span>${escapeHtml(message)}</span>`;
        container.appendChild(toast);

        setTimeout(() => {
            toast.style.opacity = '0';
            toast.style.transform = 'translateY(-10px)';
            setTimeout(() => toast.remove(), 250);
        }, duration);
    }

    function escapeHtml(str) {
        if (!str) return '';
        return String(str)
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#039;');
    }

    // ==========================================================================
    // 4. 传输任务中心引擎 (Transfer Manager)
    /**
     * @brief 清洗并规范化相对路径，防御性剥离 Android SAF 畸变前缀与 Windows 非法字符
     * @param {File} file 待上传的文件对象
     * @return {string} 干净、合法的相对路径
     */
    function sanitizeRelativePath(file) {
        let raw = file.webkitRelativePath || file.relativePath || file.name || 'unnamed';
        // File API 提供的是原始名称，百分号属于文件名，不做 URI 解码。
        // 2. 只处理明确的 primary: 与 /storage/emulated/0/ 前缀
        raw = raw.replace(/^(?:primary:|\/storage\/emulated\/\d+\/)/i, '');
        // 3. 统一斜杠并清理首尾斜杠
        raw = raw.replace(/\\/g, '/').replace(/\/+/g, '/').replace(/^\/+|\/+$/g, '');
        // 4. 清理每个路径段中的 Windows 非法字符 (如冒号、星号、问号等)
        const segments = raw.split('/').map(seg => seg.replace(/[:*?"<>|]/g, '_').trim()).filter(Boolean);
        raw = segments.join('/');
        if (!raw) raw = file.name || 'unnamed';
        return raw;
    }

    /**
     * @brief 检测当前客户端是否为移动端设备（手机、平板或触摸设备）
     * @return {boolean} 是否为移动端
     */
    function isMobileDevice() {
        return /Android|webOS|iPhone|iPad|iPod|BlackBerry|IEMobile|Opera Mini/i.test(navigator.userAgent) || (navigator.maxTouchPoints > 1 && window.innerWidth < 1024);
    }

    /**
     * @brief 判断当前客户端是否应启用多路并发分片上传通道
     * @details 手机与平板设备均采用闪存存储（零寻道开销）且易受无线空口单 TCP 流窗口限制，适合 4 路并发分片；
     *          桌面端电脑可能从机械硬盘（HDD）读取大镜像文件，使用同源单流顺序 PUT 直传可保持内核纯顺序预读并消除跨域预检，跑满有线千兆链路。
     * @return {boolean} 移动端或平板返回 true，桌面端返回 false
     */
    function shouldUseParallelUpload() {
        if (isMobileDevice()) return true;
        return navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1;
    }

    /**
     * @brief 利用现代浏览器原生 Web Streams API (DecompressionStream) 解析 ZIP 目录树
     * @param {File} file 待解压的 ZIP 压缩包
     * @return {Promise<File[]>} 包含相对路径的解压文件对象列表
     */
    async function unpackZipEntries(file) {
        const buffer = await file.arrayBuffer();
        const view = new DataView(buffer);
        const len = buffer.byteLength;
        if (len < 22) throw new Error('无效的 ZIP 压缩包：文件数据过小');

        // 1. 定位 End of Central Directory (EOCD, 0x06054b50)
        let eocdOffset = -1;
        for (let i = len - 22; i >= Math.max(0, len - 65557); i--) {
            if (view.getUint32(i, true) === 0x06054b50) {
                eocdOffset = i;
                break;
            }
        }
        if (eocdOffset === -1) throw new Error('无法解析 ZIP 压缩包：未找到中央目录索引');

        const totalEntries = view.getUint16(eocdOffset + 10, true);
        const cdSize = view.getUint32(eocdOffset + 12, true);
        const cdOffset = view.getUint32(eocdOffset + 16, true);

        if (cdOffset + cdSize > len) throw new Error('ZIP 压缩包损坏或索引偏移越界');

        const MAX_ZIP_ENTRIES = 1000;
        const MAX_FILE_SIZE = 500 * 1024 * 1024; // 500MB
        if (totalEntries > MAX_ZIP_ENTRIES) {
            throw new Error(`ZIP 压缩包包含条目过多 (${totalEntries} 项，上限 ${MAX_ZIP_ENTRIES} 项)，已拦截`);
        }

        const utf8Decoder = new TextDecoder('utf-8');
        let gbkDecoder = null;
        try { gbkDecoder = new TextDecoder('gbk'); } catch (e) { }

        let currentCd = cdOffset;
        const extractedFiles = [];

        if (typeof DecompressionStream === 'undefined') {
            throw new Error('当前浏览器环境不支持原生流式解压，请升级 Chrome/Edge/Safari 浏览器');
        }

        for (let i = 0; i < totalEntries && currentCd < cdOffset + cdSize; i++) {
            if (view.getUint32(currentCd, true) !== 0x02014b50) break;

            const flag = view.getUint16(currentCd + 8, true);
            const method = view.getUint16(currentCd + 10, true);
            const compressedSize = view.getUint32(currentCd + 20, true);
            const uncompressedSize = view.getUint32(currentCd + 24, true);
            const nameLen = view.getUint16(currentCd + 28, true);
            const extraLen = view.getUint16(currentCd + 30, true);
            const commentLen = view.getUint16(currentCd + 32, true);
            const localHeaderOffset = view.getUint32(currentCd + 42, true);

            const nameBytes = new Uint8Array(buffer, currentCd + 46, nameLen);
            const isUtf8 = (flag & 0x0800) !== 0;
            let entryName = '';
            if (isUtf8) {
                entryName = utf8Decoder.decode(nameBytes);
            } else {
                try {
                    entryName = gbkDecoder ? gbkDecoder.decode(nameBytes) : utf8Decoder.decode(nameBytes);
                } catch (e) {
                    entryName = utf8Decoder.decode(nameBytes);
                }
            }

            // 统一路径分隔符并清理首部斜杠
            entryName = entryName.replace(/\\/g, '/').replace(/^\/+/, '');
            currentCd += 46 + nameLen + extraLen + commentLen;

            // 路径安全校验 (拦截 Zip Slip 路径遍历攻击与超限文件)
            if (entryName.includes('../') || entryName.includes('..\\') || entryName.startsWith('/')) {
                console.warn(`检测到非法路径跳出条目，已安全过滤: ${entryName}`);
                continue;
            }
            if (uncompressedSize > MAX_FILE_SIZE) {
                console.warn(`条目 ${entryName} 大小超过 500MB，已跳过`);
                continue;
            }

            // 剔除 macOS 资源包与纯空目录
            if (entryName.startsWith('__MACOSX/') || entryName.endsWith('/')) {
                continue;
            }

            // 读取 Local File Header 获取压缩数据偏移
            if (localHeaderOffset + 30 > len) continue;
            if (view.getUint32(localHeaderOffset, true) !== 0x04034b50) continue;

            const localNameLen = view.getUint16(localHeaderOffset + 26, true);
            const localExtraLen = view.getUint16(localHeaderOffset + 28, true);
            const dataStart = localHeaderOffset + 30 + localNameLen + localExtraLen;
            if (dataStart + compressedSize > len) continue;

            const compressedSlice = file.slice(dataStart, dataStart + compressedSize);
            let uncompressedBlob = null;

            if (method === 0) {
                // STORE (未压缩)
                uncompressedBlob = compressedSlice;
            } else if (method === 8) {
                // DEFLATE 压缩
                try {
                    const ds = new DecompressionStream('deflate-raw');
                    const stream = compressedSlice.stream().pipeThrough(ds);
                    uncompressedBlob = await new Response(stream).blob();
                } catch (err) {
                    console.warn(`解压 ${entryName} 失败:`, err);
                    continue;
                }
            } else {
                continue;
            }

            const fileNameOnly = entryName.split('/').pop();
            const extracted = new File([uncompressedBlob], fileNameOnly, { type: 'application/octet-stream' });
            extracted.relativePath = entryName;
            extractedFiles.push(extracted);
        }

        return extractedFiles;
    }

    // ==========================================================================
    // 4. 传输任务中心引擎 (Transfer Manager)
    // ==========================================================================
    // 全新上传采用单请求全速流式直传；断点续传采用自适应大分块追加（32MB），减少停等 RTT
    const TRANSFER_LIMITS = Object.freeze({
        chunkBytes: 32 * 1024 * 1024,
        idleMs: 60000, headMs: 10000
    });

    const FileHasher = {
        tail: Promise.resolve(),
        worker: null,
        hash(file, onProgress, signal) {
            const job = this.tail.then(() => new Promise((resolve, reject) => {
                if (signal && signal.aborted) { reject(new DOMException('已取消', 'AbortError')); return; }
                const script = document.querySelector('script[src*="app.js"]');
                const workerUrl = new URL('sha256-worker.js?v=20261226_v17', script ? script.src : window.location.href);
                const worker = this.worker || (this.worker = new Worker(workerUrl));
                const finish = (error, hash) => {
                    worker.onmessage = worker.onerror = null;
                    if (error) {
                        worker.terminate();
                        if (this.worker === worker) this.worker = null;
                    }
                    if (signal) signal.removeEventListener('abort', abort);
                    if (error) reject(error); else resolve(hash);
                };
                const abort = () => finish(new DOMException('已取消', 'AbortError'));
                if (signal) signal.addEventListener('abort', abort, { once: true });
                worker.onmessage = event => {
                    if (event.data.error) finish(new Error(event.data.error));
                    else if (event.data.hash) finish(null, event.data.hash);
                    else if (typeof onProgress === 'function') onProgress(event.data.loaded);
                };
                worker.onerror = event => finish(new Error(event.message || '文件读取线程失败'));
                try {
                    worker.postMessage(file);
                } catch (err) {
                    finish(err);
                }
            }));
            this.tail = job.catch(() => { });
            return job;
        }
    };

    const LocalCopy = {
        enabled: false,
        initialized: false,
        removed: new Set(),
        _baseUrl: undefined,
        getBaseUrl() {
            if (this._baseUrl !== undefined) return this._baseUrl;
            const isLoopback = window.location.hostname === '127.0.0.1' || window.location.hostname === 'localhost';
            if (!isLoopback || !state.serverInfo || !state.serverInfo.helper_port || !state.serverInfo.local_token) {
                return null;
            }
            this._baseUrl = 'http://127.0.0.1:' + state.serverInfo.helper_port;
            return this._baseUrl;
        },
        getHeaders(isJson = false) {
            const headers = {};
            if (state.serverInfo && state.serverInfo.local_token) {
                headers['X-Lan-Token'] = state.serverInfo.local_token;
            }
            if (isJson) headers['Content-Type'] = 'application/json';
            return headers;
        },
        getUrl(path) {
            const base = this.getBaseUrl();
            return base !== null ? (base + path) : null;
        },
        async init() {
            try {
                const isLoopback = window.location.hostname === '127.0.0.1' || window.location.hostname === 'localhost';
                if (!isLoopback) return;
                if (!state.serverInfo) {
                    try {
                        const assetsUrl = getAssetsBaseUrlGlobal();
                        const resp = await fetch(assetsUrl + 'server-info.json?t=' + Date.now(), { cache: 'no-store' });
                        if (resp.ok) state.serverInfo = await resp.json();
                    } catch (_) { }
                }
                const url = this.getUrl('/__local/info');
                if (!url) return;
                const response = await fetch(url, { headers: this.getHeaders(false) });
                if (!response.ok || !(await response.json()).local) return;
                this.enabled = true;
                this.poll();
            } catch (_) { }
            finally {
                this.initialized = true;
            }
        },
        async paste(targetDir) {
            try {
                const url = this.getUrl('/__local/paste');
                if (!url) return { ok: false };
                const response = await fetch(url, {
                    method: 'POST',
                    headers: this.getHeaders(true),
                    body: JSON.stringify({ directory: targetDir || state.currentPath || '/' })
                });
                if (!response.ok) return { ok: false };
                const data = await response.json();
                if (data && data.ok) {
                    TransferManager.openDrawer('upload');
                    this.poll();
                }
                return data;
            } catch (error) {
                return { ok: false, error: error.message };
            }
        },
        async selectFiles(targetDir) {
            try {
                const url = this.getUrl('/__local/select_files');
                if (!url) return { ok: false };
                const response = await fetch(url, {
                    method: 'POST',
                    headers: this.getHeaders(true),
                    body: JSON.stringify({ directory: targetDir || state.currentPath || '/' })
                });
                if (!response.ok) return { ok: false };
                const data = await response.json();
                if (data && data.ok) {
                    TransferManager.openDrawer('upload');
                    this.poll();
                }
                return data;
            } catch (error) {
                return { ok: false, error: error.message };
            }
        },
        async selectFolder(targetDir) {
            try {
                const url = this.getUrl('/__local/select_folder');
                if (!url) return { ok: false };
                const response = await fetch(url, {
                    method: 'POST',
                    headers: this.getHeaders(true),
                    body: JSON.stringify({ directory: targetDir || state.currentPath || '/' })
                });
                if (!response.ok) return { ok: false };
                const data = await response.json();
                if (data && data.ok) {
                    TransferManager.openDrawer('upload');
                    this.poll();
                }
                return data;
            } catch (error) {
                return { ok: false, error: error.message };
            }
        },
        async revealDownload(filename) {
            try {
                const url = this.getUrl('/__local/reveal_download');
                if (!url) return { ok: false };
                const response = await fetch(url, {
                    method: 'POST',
                    headers: this.getHeaders(true),
                    body: JSON.stringify({ filename })
                });
                if (!response.ok) return { ok: false };
                return await response.json();
            } catch (error) {
                return { ok: false, error: error.message };
            }
        },
        async poll() {
            try {
                const url = this.getUrl('/__local/tasks');
                if (!url) return;
                const response = await fetch(url, { headers: this.getHeaders(false) });
                if (!response.ok) return;
                const data = await response.json();
                let changed = false;
                for (const snapshot of data.tasks) {
                    if (this.removed.has(snapshot.id)) continue;
                    let task = TransferManager.uploadTasks.find(item => item.id === snapshot.id);
                    if (!task) {
                        task = {
                            id: snapshot.id,
                            filename: snapshot.filename,
                            totalBytes: snapshot.totalBytes,
                            uploadedBytes: snapshot.uploadedBytes,
                            status: snapshot.status,
                            native: true,
                            speed: 0,
                            eta: 0,
                            targetKey: snapshot.id,
                            pause() { },
                            resume() { },
                            cancel: async () => {
                                if (!['completed', 'cancelled', 'error'].includes(task.status)) {
                                    try {
                                        const cancelUrl = LocalCopy.getUrl('/__local/cancel');
                                        if (cancelUrl) {
                                            await fetch(cancelUrl, {
                                                method: 'POST',
                                                headers: LocalCopy.getHeaders(true),
                                                body: JSON.stringify({ id: task.id })
                                            });
                                        }
                                    } catch (_) { }
                                }
                                LocalCopy.removed.add(task.id);
                                TransferManager.removeUploadTask(task.id);
                            }
                        };
                        TransferManager.uploadTasks.push(task);
                        TransferManager.pages.upload = 0;
                        TransferManager.openDrawer('upload');
                        changed = true;
                    }
                    const signature = JSON.stringify(snapshot);
                    if (task.snapshotSignature !== signature) {
                        task.snapshotSignature = signature;
                        changed = true;
                        const completed = task.status !== 'completed' && snapshot.status === 'completed';
                        const now = performance.now();
                        const elapsed = task.sampleAt ? (now - task.sampleAt) / 1000 : 0;
                        task.speed = snapshot.status === 'running' && elapsed > 0 ? Math.max(0, snapshot.uploadedBytes - (task.sampleBytes || 0)) / elapsed : 0;
                        task.eta = task.speed ? Math.max(0, snapshot.totalBytes - snapshot.uploadedBytes) / task.speed : 0;
                        task.sampleAt = now;
                        task.sampleBytes = snapshot.uploadedBytes;
                        Object.assign(task, snapshot);
                        if (completed) TransferManager.triggerDirectoryRefresh();
                    }
                    TransferManager.updateTaskProgressDOM(task);
                }
                if (changed) TransferManager.onTaskUpdated();
            } catch (_) { }
            if (this.enabled) {
                const hasActive = TransferManager.uploadTasks.some(t => t.native && ['pending', 'running'].includes(t.status));
                setTimeout(() => this.poll(), hasActive ? 300 : 800);
            }
        }
    };

    class UploadTask {
        constructor(file, targetDir) {
            this.id = 'up_' + Math.random().toString(36).slice(2);
            this.file = file;
            this.needsFile = !file;
            this.targetDir = targetDir || '/';
            this.ownsTarget = false;
            const rawRelative = file ? sanitizeRelativePath(file) : '';
            this.rawRelative = rawRelative;
            this.relativePath = rawRelative;
            if (rawRelative) this.setTargetName(rawRelative);

            this.totalBytes = file ? file.size : 0;
            this.uploadedBytes = 0;
            this.serverOffset = 0;
            this.readBytes = 0;
            this.status = 'pending';
            this.speed = this.eta = 0;
            this.errorMessage = '';
            this.generation = 0;
            this.attempted = false;
            this.xhr = null;
            this.timer = null;
            this.hashAbortController = null;
            this.renameCount = 0;
            this.retryCount = 0;
            this.maxRetries = 5;
            this.retryTimer = null;
            this.updatedAt = Date.now();
        }

        setTargetName(relativePath, keepOwnership = false) {
            this.filename = relativePath;
            if (!keepOwnership) this.ownsTarget = false;
            const fullLogical = joinLogicalPath(this.targetDir, relativePath);
            this.targetKey = fullLogical.toLowerCase();
            this.targetUrl = encodePathSegments(fullLogical);
        }

        toSnapshot() {
            return {
                id: this.id,
                targetDir: this.targetDir,
                rawRelative: this.rawRelative,
                relativePath: this.relativePath,
                totalBytes: this.totalBytes,
                uploadedBytes: this.uploadedBytes,
                status: this.status,
                ownsTarget: Boolean(this.ownsTarget),
                renameCount: this.renameCount || 0,
                errorMessage: this.errorMessage || '',
                updatedAt: this.updatedAt || Date.now()
            };
        }

        static fromSnapshot(snap) {
            if (!snap || typeof snap.rawRelative !== 'string' || !snap.rawRelative) return null;
            const task = new UploadTask(null, snap.targetDir || '/');
            task.id = snap.id || task.id;
            task.rawRelative = snap.rawRelative;
            task.relativePath = snap.relativePath || snap.rawRelative;
            task.setTargetName(task.relativePath, true);
            task.ownsTarget = Boolean(snap.ownsTarget);
            task.renameCount = Number.isSafeInteger(snap.renameCount) ? snap.renameCount : 0;
            task.totalBytes = Number.isSafeInteger(snap.totalBytes) && snap.totalBytes >= 0 ? snap.totalBytes : 0;
            task.uploadedBytes = Number.isSafeInteger(snap.uploadedBytes) && snap.uploadedBytes >= 0
                ? Math.min(snap.uploadedBytes, task.totalBytes) : 0;
            task.serverOffset = task.uploadedBytes;
            task.updatedAt = snap.updatedAt || Date.now();
            if (snap.status === 'completed') {
                task.status = 'completed';
                task.uploadedBytes = task.totalBytes;
                task.needsFile = false;
                task.errorMessage = '';
            } else {
                task.status = 'interrupted';
                task.needsFile = true;
                task.errorMessage = snap.errorMessage || '页面已刷新，正在核对服务端已落盘进度...';
            }
            return task;
        }

        attachFile(file) {
            if (!file) return false;
            if (file.size !== this.totalBytes) {
                showToast(`所选文件大小不匹配：需选择原文件 "${this.rawRelative}" (${formatBytes(this.totalBytes)})`, 'warning', 4500);
                return false;
            }
            this.file = file;
            this.needsFile = false;
            this.errorMessage = '';
            this.retryCount = 0;
            this.updatedAt = Date.now();
            this.status = TransferManager.suspended ? 'paused' : 'pending';
            TransferManager.saveHistory(true);
            TransferManager.scheduleNext();
            return true;
        }

        async reconcileAfterReload() {
            if (this.status !== 'interrupted' || !this.targetUrl) return;
            try {
                const resp = await fetch(this.targetUrl, { method: 'HEAD', cache: 'no-store' });
                if (this.status !== 'interrupted') return;
                if (resp.status === 404) {
                    this.uploadedBytes = this.serverOffset = 0;
                    this.ownsTarget = false;
                    this.errorMessage = '页面刷新导致传输中断，重新选择该文件即可上传';
                } else if (resp.ok) {
                    const rawLen = resp.headers.get('Content-Length');
                    const len = rawLen === null ? NaN : Number(rawLen);
                    if (Number.isSafeInteger(len) && len >= 0) {
                        if (len === this.totalBytes && (this.ownsTarget || this.uploadedBytes > 0)) {
                            this.uploadedBytes = this.serverOffset = this.totalBytes;
                            this.status = 'completed';
                            this.needsFile = false;
                            this.errorMessage = '';
                            this.updatedAt = Date.now();
                            TransferManager.triggerDirectoryRefresh();
                        } else if (len > 0 && len < this.totalBytes && this.ownsTarget) {
                            this.uploadedBytes = this.serverOffset = len;
                            const pct = this.totalBytes > 0 ? ((len / this.totalBytes) * 100).toFixed(1) : '0.0';
                            this.errorMessage = `服务端已落盘 ${formatBytes(len)} (${pct}%)，点击“选择原文件续传”即可从断点继续`;
                        } else {
                            this.uploadedBytes = this.serverOffset = 0;
                            this.errorMessage = '页面刷新导致传输中断，重新选择该文件即可继续上传';
                        }
                    }
                }
            } catch (_) {
                if (this.status === 'interrupted' && !this.errorMessage) {
                    this.errorMessage = '页面已刷新，重新选择该文件即可继续上传';
                }
            }
            TransferManager.saveHistory(true);
            TransferManager.onTaskUpdated();
        }

        renameWithSuffix(suffixNumber = 1) {
            const parts = this.rawRelative.split('/');
            const fullName = parts[parts.length - 1];
            const dotIdx = fullName.lastIndexOf('.');
            let base = fullName;
            let ext = '';
            if (dotIdx > 0) {
                base = fullName.slice(0, dotIdx);
                ext = fullName.slice(dotIdx);
            }
            const newFullName = `${base} (${suffixNumber})${ext}`;
            parts[parts.length - 1] = newFullName;
            this.relativePath = parts.join('/');
            this.setTargetName(this.relativePath);
        }

        start() {
            if (this.status !== 'pending' || !this.file) return;
            this.status = 'running';
            this.errorMessage = '';
            const generation = ++this.generation;
            this.probe(generation);
            TransferManager.onTaskUpdated();
        }

        probe(generation) {
            const xhr = this.xhr = new XMLHttpRequest();
            xhr.open('HEAD', this.targetUrl, true);
            xhr.timeout = TRANSFER_LIMITS.headMs;
            xhr.onload = async () => {
                if (!this.isCurrent(generation)) return;
                const rawLength = xhr.getResponseHeader('Content-Length');
                const length = rawLength === null ? NaN : Number(rawLength);

                if (xhr.status === 404) {
                    // 目标文件不存在，标记由当前任务独占创建，从 0 字节单流全速直传
                    this.ownsTarget = true;
                    this.serverOffset = this.uploadedBytes = 0;
                    this.executeTransfer(generation);
                    return;
                }

                if (xhr.status >= 200 && xhr.status < 300 && Number.isSafeInteger(length) && length >= 0) {
                    // 服务端已存在同名文件
                    if (length === this.totalBytes) {
                        // 大小完全相等：先微切片快速排除，命中后再用完整 SHA-256 精确确认秒传
                        await this.verifyDuplicate(generation);
                        return;
                    }
                    if (!this.ownsTarget) {
                        // 既有同名文件并非当前任务创建的上传断点，严禁覆盖或追加拼接，直接自动重命名直传
                        this.autoRenameAndRetry(generation);
                        return;
                    }
                    if (length === 0 && this.totalBytes > 0) {
                        this.serverOffset = this.uploadedBytes = 0;
                        this.executeTransfer(generation);
                        return;
                    } else if (length > 0 && length < this.totalBytes) {
                        // 确系当前任务中断后的已落盘前缀，校验切片一致后无缝续传
                        await this.verifyResumePrefix(length, generation);
                        return;
                    } else {
                        this.autoRenameAndRetry(generation);
                        return;
                    }
                } else {
                    this.fail(generation, '无法确认上传断点，请取消后重试');
                }
            };
            xhr.onerror = () => this.fail(generation, '上传断点探测失败');
            xhr.ontimeout = () => this.fail(generation, '上传断点探测超时（10 s）');
            xhr.send();
            TransferManager.onTaskUpdated();
        }

        async fetchServerRange(start, end, signal) {
            const resp = await fetch(this.targetUrl, {
                headers: { 'Range': `bytes=${start}-${end}` },
                cache: 'no-store',
                signal
            });
            const needed = end - start + 1;
            if (resp.status === 206) {
                const buf = await resp.arrayBuffer();
                return buf.byteLength === needed ? buf : buf.slice(0, needed);
            } else if (resp.status === 200) {
                const reader = resp.body.getReader();
                const chunks = [];
                let received = 0;
                while (received < needed) {
                    const { done, value } = await reader.read();
                    if (done || !value) break;
                    chunks.push(value);
                    received += value.length;
                }
                reader.cancel().catch(() => { });
                const merged = new Uint8Array(received);
                let pos = 0;
                for (const c of chunks) { merged.set(c, pos); pos += c.length; }
                return merged.subarray(0, needed).buffer;
            }
            throw new Error(`Range fetch failed: HTTP ${resp.status}`);
        }

        areBuffersEqual(bufA, bufB) {
            if (bufA.byteLength !== bufB.byteLength) return false;
            const a = new Uint8Array(bufA);
            const b = new Uint8Array(bufB);
            for (let i = 0; i < a.length; i++) {
                if (a[i] !== b[i]) return false;
            }
            return true;
        }

        async verifyResumePrefix(existingLen, generation) {
            if (!this.isCurrent(generation)) return;
            this.status = 'verifying';
            this.speed = this.eta = 0;
            this.readBytes = 0;
            TransferManager.onTaskUpdated();

            try {
                const controller = this.hashAbortController = new AbortController();
                const signal = controller.signal;
                const sliceBytes = Math.min(65536, existingLen);

                const checkSlice = async (start, len) => {
                    const end = start + len - 1;
                    const [localBuf, serverBuf] = await Promise.all([
                        this.file.slice(start, start + len).arrayBuffer(),
                        this.fetchServerRange(start, end, signal)
                    ]);
                    return this.areBuffersEqual(localBuf, serverBuf);
                };

                // 1. 校验首部 64 KiB
                if (!await checkSlice(0, sliceBytes)) {
                    if (!this.isCurrent(generation)) return;
                    this.autoRenameAndRetry(generation);
                    return;
                }

                // 2. 校验已有文件尾部 64 KiB
                if (existingLen > sliceBytes) {
                    const tailStart = existingLen - sliceBytes;
                    if (!await checkSlice(tailStart, sliceBytes)) {
                        if (!this.isCurrent(generation)) return;
                        this.autoRenameAndRetry(generation);
                        return;
                    }
                }

                // 3. 若已有断点大于 32 MiB，额外抽检中点 64 KiB
                if (existingLen > 32 * 1024 * 1024) {
                    const midStart = Math.floor(existingLen / 2);
                    const midLen = Math.min(65536, existingLen - midStart);
                    if (!await checkSlice(midStart, midLen)) {
                        if (!this.isCurrent(generation)) return;
                        this.autoRenameAndRetry(generation);
                        return;
                    }
                }

                if (!this.isCurrent(generation)) return;
                this.hashAbortController = null;
                this.status = 'running';
                this.serverOffset = this.uploadedBytes = existingLen;
                this.executeTransfer(generation);
            } catch (err) {
                if (!this.isCurrent(generation) || (err && err.name === 'AbortError')) return;
                // 校验失败时宁可重命名全新上传，绝不冒损坏已有文件的风险
                this.autoRenameAndRetry(generation);
            }
        }

        async verifyDuplicate(generation) {
            if (!this.isCurrent(generation)) return;
            this.status = 'verifying';
            this.speed = this.eta = 0;
            this.readBytes = 0;
            TransferManager.onTaskUpdated();

            try {
                const controller = this.hashAbortController = new AbortController();
                const signal = controller.signal;

                // 核心：三级漏斗极速指纹比对（HTTP 下自动启用 Worker 增量 SHA-256 精确查重）
                const isIdentical = await this.probeFastFingerprint(signal);
                if (!this.isCurrent(generation)) return;

                if (isIdentical) {
                    this.uploadedBytes = this.totalBytes;
                    this.complete(generation, !this.ownsTarget);
                } else {
                    this.autoRenameAndRetry(generation);
                }
            } catch (err) {
                if (!this.isCurrent(generation) || (err && err.name === 'AbortError')) return;
                this.autoRenameAndRetry(generation);
            }
        }

        async probeFastFingerprint(signal) {
            const size = this.totalBytes;
            if (size === 0) return true;

            const sliceBytes = Math.min(65536, size);

            // 第一级：首尾微切片比对 (64KB + 64KB) —— 耗时 ~10ms
            const localHeadPromise = this.file.slice(0, sliceBytes).arrayBuffer();
            const serverHeadPromise = this.fetchServerRange(0, sliceBytes - 1, signal);

            let localTailPromise = null;
            let serverTailPromise = null;
            if (size > sliceBytes) {
                const tailStart = size - sliceBytes;
                localTailPromise = this.file.slice(tailStart, size).arrayBuffer();
                serverTailPromise = this.fetchServerRange(tailStart, size - 1, signal);
            }

            const [localHead, serverHead] = await Promise.all([localHeadPromise, serverHeadPromise]);
            if (!this.areBuffersEqual(localHead, serverHead)) {
                return false;
            }

            if (localTailPromise && serverTailPromise) {
                const [localTail, serverTail] = await Promise.all([localTailPromise, serverTailPromise]);
                if (!this.areBuffersEqual(localTail, serverTail)) {
                    return false;
                }
            }

            // 第二级（自适应分级极速查重）：
            // - <= 16 MiB 中小文件（如照片、文档）：常驻 Worker 增量 SHA-256 + 服务端 ?hash 完整校验（耗时 ~10-200 ms）
            // - > 16 MiB 大文件（如 1 GiB+ 视频）：8 个等分区段内动态随机偏移（crypto.getRandomValues）16 KiB 单轮并发比对，
            //   免除手机端纯 JS 全盘读取数 GB 算哈希及服务端读盘阻塞，将查重耗时从 30s+ 压降至 < 50 ms！
            const FULL_HASH_MAX_BYTES = 16 * 1024 * 1024;
            if (size <= FULL_HASH_MAX_BYTES) {
                try {
                    const serverHashPromise = (async () => {
                        const hashResp = await fetch(this.targetUrl + '?hash', { signal, cache: 'no-store' });
                        if (!hashResp.ok) return '';
                        return (await hashResp.text()).trim().toLowerCase();
                    })();

                    const localHashPromise = (async () => {
                        if (window.crypto && window.crypto.subtle) {
                            const localBuffer = await this.file.arrayBuffer();
                            const digest = await window.crypto.subtle.digest('SHA-256', localBuffer);
                            return Array.from(new Uint8Array(digest))
                                .map(b => b.toString(16).padStart(2, '0')).join('');
                        }
                        return await FileHasher.hash(this.file, loaded => {
                            this.readBytes = loaded;
                            TransferManager.updateTaskProgressDOM(this);
                        }, signal);
                    })();

                    const [serverHash, localHash] = await Promise.all([serverHashPromise, localHashPromise]);
                    if (!/^[0-9a-f]{64}$/.test(serverHash)) return false;
                    return serverHash === localHash;
                } catch (err) {
                    if (err && err.name === 'AbortError') throw err;
                    return false;
                }
            }

            // 超大文件 (> 16 MiB)：在首尾 64 KiB 已验证的基础上，对中间区域分 8 段执行动态随机 16 KiB 单轮并发比对
            const innerStart = sliceBytes;
            const innerEnd = Math.max(innerStart, size - sliceBytes);
            const innerRange = innerEnd - innerStart;
            const spotCount = 8;
            const spotBytes = 16384;
            if (innerRange <= spotBytes) {
                return true;
            }

            const randWords = new Uint32Array(spotCount);
            if (window.crypto && typeof window.crypto.getRandomValues === 'function') {
                window.crypto.getRandomValues(randWords);
            } else {
                for (let i = 0; i < spotCount; i++) {
                    randWords[i] = Math.floor(Math.random() * 0x100000000) >>> 0;
                }
            }

            const segmentSize = Math.floor(innerRange / spotCount);
            const spotChecks = [];
            for (let i = 0; i < spotCount; i++) {
                const segStart = innerStart + i * segmentSize;
                const segEnd = (i === spotCount - 1) ? innerEnd : (segStart + segmentSize);
                const maxJitter = Math.max(1, segEnd - segStart - spotBytes);
                const offset = segStart + (randWords[i] % maxJitter);
                const end = Math.min(offset + spotBytes, size);
                spotChecks.push((async () => {
                    const [localBuf, serverBuf] = await Promise.all([
                        this.file.slice(offset, end).arrayBuffer(),
                        this.fetchServerRange(offset, end - 1, signal)
                    ]);
                    return this.areBuffersEqual(localBuf, serverBuf);
                })());
            }

            const results = await Promise.all(spotChecks);
            return results.every(Boolean);
        }

        autoRenameAndRetry(generation) {
            if (!this.isCurrent(generation)) return;
            this.renameCount = (this.renameCount || 0) + 1;
            if (this.renameCount > 50) {
                this.fail(generation, '同名文件过多，请重命名后上传');
                return;
            }
            this.renameWithSuffix(this.renameCount);
            this.status = 'running';
            this.serverOffset = this.uploadedBytes = 0;
            this.readBytes = 0;
            this.probe(generation);
        }

        isCurrent(generation) {
            return generation === this.generation && ['running', 'verifying'].includes(this.status);
        }

        executeTransfer(generation) {
            if (!this.isCurrent(generation)) return;
            const offset = this.serverOffset;
            /* 移动端/平板 >= 32 MiB 全新上传走 4 路并发分片突破无线单流上限；桌面端走同源单流顺序 PUT 保护 HDD 顺序读并跑满有线千兆 */
            if (offset === 0 && this.totalBytes >= 32 * 1024 * 1024 && shouldUseParallelUpload()) {
                this.executeParallelTransfer(generation);
                return;
            }
            this.executeSingleTransfer(generation);
        }

        async executeParallelTransfer(generation) {
            if (!this.isCurrent(generation)) return;
            const base = await DownloadProgressSync.getParallelUploadBase();
            if (!this.isCurrent(generation)) return;
            if (!base) {
                this.executeSingleTransfer(generation);
                return;
            }

            const relPath = DownloadProgressSync.extractRelativePath(this.targetUrl);
            if (!relPath) {
                this.executeSingleTransfer(generation);
                return;
            }

            let uploadId = '';
            try {
                const initResp = await fetch(
                    `${base}/__ul/init?path=${encodeURIComponent(relPath)}&size=${this.totalBytes}`,
                    { method: 'POST', cache: 'no-store' }
                );
                if (!this.isCurrent(generation)) return;
                if (!initResp.ok) throw new Error(`init HTTP ${initResp.status}`);
                const initData = await initResp.json();
                if (!initData || !initData.ok || !initData.uploadId) {
                    throw new Error((initData && initData.message) || '初始化并发上传失败');
                }
                uploadId = initData.uploadId;
            } catch (_) {
                /* 并发通道不可用时无缝回退单流 dufs 上传 */
                if (this.isCurrent(generation)) {
                    this.executeSingleTransfer(generation);
                }
                return;
            }

            this.attempted = true;
            this.parallelSession = { base, uploadId };
            this.parallelXhrs = new Set();

            const CHUNK_SIZE = 8 * 1024 * 1024;
            const CONCURRENCY = 4;
            const chunks = [];
            for (let start = 0, idx = 0; start < this.totalBytes; start += CHUNK_SIZE, idx++) {
                chunks.push({ index: idx, start, end: Math.min(start + CHUNK_SIZE, this.totalBytes) });
            }

            const chunkLoaded = new Array(chunks.length).fill(0);
            let nextIdx = 0;
            let lastTime = performance.now();
            let lastLoaded = 0;

            const updateAggregatedProgress = (force = false) => {
                if (!this.isCurrent(generation)) return;
                let totalLoaded = 0;
                for (let i = 0; i < chunkLoaded.length; i++) totalLoaded += chunkLoaded[i];
                this.uploadedBytes = Math.min(totalLoaded, this.totalBytes);
                const now = performance.now();
                if (force || now - lastTime >= 200) {
                    const dt = Math.max(1, now - lastTime);
                    this.speed = Math.max(0, (this.uploadedBytes - lastLoaded) * 1000 / dt);
                    this.eta = this.speed ? (this.totalBytes - this.uploadedBytes) / this.speed : 0;
                    lastTime = now;
                    lastLoaded = this.uploadedBytes;
                    TransferManager.updateTaskProgressDOM(this);
                }
            };

            const sendOneChunk = (chunk) => new Promise((resolve, reject) => {
                if (!this.isCurrent(generation)) {
                    reject(new Error('ABORTED'));
                    return;
                }
                const xhr = new XMLHttpRequest();
                this.parallelXhrs.add(xhr);
                const chunkLen = chunk.end - chunk.start;
                let idleTimer = null;
                const clearIdle = () => { if (idleTimer) { clearTimeout(idleTimer); idleTimer = null; } };
                const armIdle = () => {
                    clearIdle();
                    idleTimer = setTimeout(() => {
                        try { xhr.abort(); } catch (_) { }
                        reject(new Error('分片上传超时（60 s）'));
                    }, TRANSFER_LIMITS.idleMs);
                };
                const cleanup = () => {
                    clearIdle();
                    if (this.parallelXhrs) this.parallelXhrs.delete(xhr);
                };

                /* 使用固定 URL + 自定义偏移请求头，使浏览器 Access-Control-Max-Age 预检缓存 100% 命中（整文件仅 1 次 OPTIONS） */
                xhr.open('POST', `${base}/__ul/chunk`, true);
                xhr.setRequestHeader('X-Upload-Id', uploadId);
                xhr.setRequestHeader('X-Chunk-Offset', String(chunk.start));
                xhr.upload.onprogress = (ev) => {
                    if (!this.isCurrent(generation)) return;
                    armIdle();
                    chunkLoaded[chunk.index] = Math.min(ev.loaded, chunkLen);
                    updateAggregatedProgress(false);
                };
                xhr.onload = () => {
                    cleanup();
                    if (!this.isCurrent(generation)) {
                        reject(new Error('ABORTED'));
                        return;
                    }
                    if (xhr.status >= 200 && xhr.status < 300) {
                        chunkLoaded[chunk.index] = chunkLen;
                        updateAggregatedProgress(false);
                        resolve();
                    } else {
                        reject(new Error(`分片 HTTP ${xhr.status}`));
                    }
                };
                xhr.onerror = () => { cleanup(); reject(new Error('分片网络中断')); };
                xhr.onabort = () => { cleanup(); reject(new Error('ABORTED')); };
                armIdle();
                try {
                    /* 直接使用三参数原生切片，避免外层嵌套 new Blob 引发 Chromium ERR_BLOB_REFERENCED_BLOB_BROKEN 竞态 */
                    xhr.send(this.file.slice(chunk.start, chunk.end, 'text/plain'));
                } catch (err) {
                    cleanup();
                    reject(err);
                }
            });

            const sendChunkWithRetry = async (chunk) => {
                const maxTries = 3;
                for (let attempt = 1; attempt <= maxTries; attempt++) {
                    if (!this.isCurrent(generation)) throw new Error('ABORTED');
                    try {
                        chunkLoaded[chunk.index] = 0;
                        await sendOneChunk(chunk);
                        return;
                    } catch (err) {
                        if (!this.isCurrent(generation) || (err && err.message === 'ABORTED')) {
                            throw new Error('ABORTED');
                        }
                        if (attempt >= maxTries) throw err;
                        chunkLoaded[chunk.index] = 0;
                        await new Promise(r => setTimeout(r, 500 * attempt));
                    }
                }
            };

            const worker = async () => {
                while (this.isCurrent(generation)) {
                    const idx = nextIdx++;
                    if (idx >= chunks.length) return;
                    await sendChunkWithRetry(chunks[idx]);
                }
            };

            try {
                const workers = [];
                const workerCount = Math.min(CONCURRENCY, chunks.length);
                for (let i = 0; i < workerCount; i++) workers.push(worker());
                await Promise.all(workers);

                if (!this.isCurrent(generation)) return;
                updateAggregatedProgress(true);

                const commitResp = await fetch(
                    `${base}/__ul/commit?id=${encodeURIComponent(uploadId)}`,
                    { method: 'POST', cache: 'no-store' }
                );
                if (!this.isCurrent(generation)) return;
                if (!commitResp.ok) throw new Error(`提交落盘失败（HTTP ${commitResp.status}）`);
                const commitData = await commitResp.json();
                if (!commitData || !commitData.ok) {
                    throw new Error((commitData && commitData.message) || '提交落盘失败');
                }
                if (commitData.filename && commitData.filename !== this.filename) {
                    this.filename = commitData.filename;
                }
                this.parallelSession = null;
                this.serverOffset = this.uploadedBytes = this.totalBytes;
                this.complete(generation);
            } catch (err) {
                if (!this.isCurrent(generation) || (err && err.message === 'ABORTED')) return;
                this.fail(generation, (err && err.message) ? err.message : '并发上传失败');
            }
        }

        executeSingleTransfer(generation) {
            if (!this.isCurrent(generation)) return;
            const xhr = this.xhr = new XMLHttpRequest();
            const offset = this.serverOffset;
            const isStream = (offset === 0);
            const end = isStream ? this.totalBytes : Math.min(offset + TRANSFER_LIMITS.chunkBytes, this.totalBytes);

            xhr.open(offset > 0 ? 'PATCH' : 'PUT', this.targetUrl, true);
            if (offset > 0) xhr.setRequestHeader('X-Update-Range', 'append');
            let lastTime = performance.now();
            let lastLoaded = offset;
            const armIdle = () => {
                clearTimeout(this.timer);
                this.timer = setTimeout(() => this.retryTransfer(generation, '上传无进展超时（60 s）'), TRANSFER_LIMITS.idleMs);
            };
            xhr.upload.onprogress = event => {
                if (!this.isCurrent(generation)) return;
                armIdle();
                this.uploadedBytes = Math.min(offset + event.loaded, this.totalBytes);
                const now = performance.now();
                if (now - lastTime >= 200) {
                    this.speed = (this.uploadedBytes - lastLoaded) * 1000 / (now - lastTime);
                    this.eta = this.speed ? (this.totalBytes - this.uploadedBytes) / this.speed : 0;
                    lastTime = now;
                    lastLoaded = this.uploadedBytes;
                    TransferManager.updateTaskProgressDOM(this);
                }
            };
            xhr.onload = () => {
                if (!this.isCurrent(generation)) return;
                clearTimeout(this.timer);
                if (xhr.status >= 200 && xhr.status < 300) {
                    this.retryCount = 0; // 成功传输一块，重试计数清零！
                    this.serverOffset = this.uploadedBytes = end;
                    if (end >= this.totalBytes) this.complete(generation);
                    else this.executeTransfer(generation);
                } else if (xhr.status >= 500 || xhr.status === 408) {
                    // 服务端临时 5xx 或 408 超时，自动平滑重试
                    this.retryTransfer(generation, `HTTP ${xhr.status} 错误`);
                } else {
                    this.fail(generation, `HTTP ${xhr.status}`);
                }
            };
            xhr.onerror = () => this.retryTransfer(generation, '网络连接中断');
            xhr.ontimeout = () => this.retryTransfer(generation, '请求超时');
            this.attempted = true;
            armIdle();
            try {
                if (isStream) {
                    // 全新上传：流式单请求整文件直传，零 JS 切片、零移动端 Binder IPC，单 TCP 流拉满物理网络
                    xhr.send(this.file);
                } else {
                    // 断点续传：大分块切片追加
                    xhr.send(this.file.slice(offset, end));
                }
            } catch (error) {
                this.retryTransfer(generation, error.message);
            }
        }

        retryTransfer(generation, reason) {
            if (!this.isCurrent(generation)) return;
            clearTimeout(this.timer);
            clearTimeout(this.retryTimer);
            const xhr = this.xhr;
            this.xhr = null;
            if (xhr) { try { xhr.abort(); } catch (_) { } }

            if (this.retryCount < (this.maxRetries || 5)) {
                this.retryCount = (this.retryCount || 0) + 1;
                const delay = Math.min(800 * Math.pow(1.5, this.retryCount - 1), 4000);
                this.speed = 0;
                TransferManager.onTaskUpdated();
                this.retryTimer = setTimeout(() => {
                    if (this.isCurrent(generation)) {
                        // 重试时重新探查服务端已写入字节，实现从真实断点无缝续传
                        this.probe(generation);
                    }
                }, delay);
            } else {
                this.fail(generation, reason ? `${reason}，可继续重试` : '网络连接中断，可继续重试');
            }
        }

        complete(generation, isFastSkip = false) {
            if (!this.isCurrent(generation)) return;
            this.stopRequest();
            this.status = 'completed';
            this.uploadedBytes = this.totalBytes;
            this.needsFile = false;
            this.errorMessage = '';
            this.updatedAt = Date.now();
            this.file = null;
            if (isFastSkip) {
                showToast(`"${this.filename}" 内容完全相同，已秒传完成`, 'info', 3000);
            }
            TransferManager.saveHistory(true);
            TransferManager.onTaskUpdated();
            TransferManager.triggerDirectoryRefresh();
            TransferManager.scheduleNext();
        }

        fail(generation, message) {
            if (!this.isCurrent(generation)) return;
            this.stopRequest();
            this.status = 'error';
            this.errorMessage = message;
            this.updatedAt = Date.now();
            TransferManager.saveHistory(true);
            TransferManager.onTaskUpdated();
            TransferManager.scheduleNext();
        }

        stopRequest() {
            ++this.generation;
            clearTimeout(this.retryTimer);
            clearTimeout(this.timer);
            if (this.hashAbortController) {
                try { this.hashAbortController.abort(); } catch (_) { }
                this.hashAbortController = null;
            }
            const xhr = this.xhr;
            this.xhr = null;
            if (xhr) xhr.abort();
            if (this.parallelXhrs) {
                for (const pxhr of this.parallelXhrs) {
                    try { pxhr.abort(); } catch (_) { }
                }
                this.parallelXhrs.clear();
            }
            if (this.parallelSession) {
                const { base, uploadId } = this.parallelSession;
                this.parallelSession = null;
                try {
                    fetch(`${base}/__ul/abort?id=${encodeURIComponent(uploadId)}`, {
                        method: 'POST',
                        cache: 'no-store',
                        keepalive: true
                    }).catch(() => { });
                } catch (_) { }
            }
            this.speed = this.eta = 0;
        }

        pause() {
            if (!['running', 'verifying', 'pending'].includes(this.status)) return;
            this.stopRequest();
            this.status = 'paused';
            TransferManager.onTaskUpdated();
            TransferManager.scheduleNext();
        }

        resume() {
            if (this.status === 'interrupted' || !this.file) {
                TransferManager.pickResumeFile(this.id);
                return;
            }
            if (!['paused', 'error'].includes(this.status)) return;
            this.retryCount = 0;
            this.status = 'pending';
            this.updatedAt = Date.now();
            TransferManager.scheduleNext();
        }

        cancel() {
            this.stopRequest();
            this.status = 'cancelled';
            this.file = null;
            TransferManager.removeUploadTask(this.id);
        }
    }

    /**
     * @brief 规范化全局原生下载辅助方法 (直存浏览器默认下载路径)
     * @param {string} filename 文件名
     * @param {string} url 下载地址或 Blob 临时 URL
     */
    function triggerDirectNativeDownload(filename, url) {
        const isBlob = typeof url === 'string' && url.startsWith('blob:');
        let isCrossOrigin = false;
        if (!isBlob && typeof url === 'string') {
            try {
                isCrossOrigin = new URL(url, window.location.href).origin !== window.location.origin;
            } catch (_) { }
        }
        /* 跨源下载 (如 5001 进度通道) 使用隐藏 iframe 触发，避免浏览器忽略 download 属性并误弹 beforeunload */
        if (isCrossOrigin) {
            const iframe = document.createElement('iframe');
            iframe.style.display = 'none';
            iframe.setAttribute('aria-hidden', 'true');
            iframe.src = url;
            document.body.appendChild(iframe);
            setTimeout(() => {
                if (iframe.parentNode) iframe.parentNode.removeChild(iframe);
            }, 60000);
            return;
        }
        const a = document.createElement('a');
        a.style.display = 'none';
        a.href = url;
        a.download = filename || 'download';
        document.body.appendChild(a);
        a.click();
        setTimeout(() => {
            if (a.parentNode) a.parentNode.removeChild(a);
        }, 1500);
    }

    /**
     * @brief 下载路径与目录句柄管理器 (基于 IndexedDB 与 File System Access API)
     * @details 参考百度网盘与 GitHub 下载策略:
     * 1. 默认路径: 交由浏览器内核处理，下载至系统默认下载文件夹，可在右上角/下载栏点击「在文件夹中显示」；
     * 2. 自定义目录: 唤起原生 showDirectoryPicker，获得 FileSystemDirectoryHandle，持久化保存在 IndexedDB 中，
     *    流式直接写入选定文件夹，不占 JS 内存。
     */
    const DownloadPathManager = {
        DB_NAME: 'LAN_FAST_SHARE_SETTINGS',
        STORE_NAME: 'download_prefs',
        dbPromise: null,
        mode: 'default', // 'default' | 'custom'
        customDirName: '',
        customDirHandle: null,
        askSaveLocation: false,

        isSupported() {
            return typeof window.showDirectoryPicker === 'function';
        },

        async getDB() {
            if (this.dbPromise) return this.dbPromise;
            this.dbPromise = new Promise((resolve, reject) => {
                try {
                    const req = indexedDB.open(this.DB_NAME, 1);
                    req.onupgradeneeded = (e) => {
                        const db = e.target.result;
                        if (!db.objectStoreNames.contains(this.STORE_NAME)) {
                            db.createObjectStore(this.STORE_NAME);
                        }
                    };
                    req.onsuccess = (e) => resolve(e.target.result);
                    req.onerror = (e) => reject(e.target.error);
                } catch (err) {
                    reject(err);
                }
            });
            return this.dbPromise;
        },

        async getPref(key) {
            try {
                const db = await this.getDB();
                return new Promise((resolve) => {
                    const tx = db.transaction(this.STORE_NAME, 'readonly');
                    const store = tx.objectStore(this.STORE_NAME);
                    const req = store.get(key);
                    req.onsuccess = () => resolve(req.result);
                    req.onerror = () => resolve(null);
                });
            } catch (_) {
                return null;
            }
        },

        async setPref(key, value) {
            try {
                const db = await this.getDB();
                return new Promise((resolve) => {
                    const tx = db.transaction(this.STORE_NAME, 'readwrite');
                    const store = tx.objectStore(this.STORE_NAME);
                    const req = store.put(value, key);
                    req.onsuccess = () => resolve(true);
                    req.onerror = () => resolve(false);
                });
            } catch (_) {
                return false;
            }
        },

        async init() {
            try {
                const savedMode = await this.getPref('download_mode');
                if (savedMode === 'custom' || savedMode === 'default') {
                    this.mode = savedMode;
                }
                const savedName = await this.getPref('custom_dir_name');
                if (savedName) {
                    this.customDirName = savedName;
                }
                const savedHandle = await this.getPref('custom_dir_handle');
                if (savedHandle) {
                    this.customDirHandle = savedHandle;
                }
                const savedAsk = await this.getPref('ask_save_location');
                if (typeof savedAsk === 'boolean') {
                    this.askSaveLocation = savedAsk;
                }
            } catch (_) { }
            this.updateSettingsUI();
        },

        async selectCustomDirectory() {
            if (!this.isSupported()) {
                showToast('当前浏览器或环境暂不支持直接选择本地文件夹，将使用浏览器默认路径', 'warning', 4000);
                return false;
            }
            try {
                const handle = await window.showDirectoryPicker({ mode: 'readwrite' });
                if (!handle) return false;
                this.customDirHandle = handle;
                this.customDirName = handle.name || '已选文件夹';
                this.mode = 'custom';
                await this.setPref('custom_dir_handle', handle);
                await this.setPref('custom_dir_name', this.customDirName);
                await this.setPref('download_mode', 'custom');
                this.updateSettingsUI();
                showToast(`已成功绑定下载目录: ${this.customDirName}`, 'success', 3000);
                return true;
            } catch (err) {
                if (err.name !== 'AbortError') {
                    showToast(`选择目录失败: ${err.message}`, 'error', 3000);
                }
                return false;
            }
        },

        async getDirectoryHandle() {
            if (this.mode !== 'custom' || !this.customDirHandle) return null;
            try {
                const status = await this.customDirHandle.queryPermission({ mode: 'readwrite' });
                if (status === 'granted') return this.customDirHandle;
                const requestStatus = await this.customDirHandle.requestPermission({ mode: 'readwrite' });
                if (requestStatus === 'granted') return this.customDirHandle;
            } catch (_) { }
            return null;
        },

        updateSettingsUI() {
            const radioDefault = document.getElementById('radioDefaultPath');
            const radioCustom = document.getElementById('radioCustomPath');
            const cardDefault = document.getElementById('settingOptDefault');
            const cardCustom = document.getElementById('settingOptCustom');
            const pathText = document.getElementById('currentCustomPathText');
            const fsTip = document.getElementById('fsSupportTip');
            const checkAsk = document.getElementById('checkAskSaveLocation');

            if (checkAsk) {
                checkAsk.checked = this.askSaveLocation;
                checkAsk.disabled = typeof window.showSaveFilePicker !== 'function';
                checkAsk.title = checkAsk.disabled ? '当前环境不支持保存选择器，已有询问设置将等待你选择下载方式' : '';
            }

            if (!this.isSupported()) {
                if (radioCustom) radioCustom.disabled = true;
                if (fsTip) {
                    fsTip.style.display = 'block';
                    fsTip.innerText = '💡 当前浏览器暂未开放目录直接写入权限，已自动切换为浏览器默认下载路径。';
                }
                this.mode = 'default';
            }

            if (this.mode === 'custom' && this.isSupported()) {
                if (radioCustom) radioCustom.checked = true;
                if (cardCustom) cardCustom.classList.add('active');
                if (cardDefault) cardDefault.classList.remove('active');
            } else {
                if (radioDefault) radioDefault.checked = true;
                if (cardDefault) cardDefault.classList.add('active');
                if (cardCustom) cardCustom.classList.remove('active');
            }

            if (pathText) {
                pathText.innerText = this.customDirName ? `📁 ${this.customDirName}` : '未选择任何目录';
            }
        }
    };

    // 所有原生下载共用交接队列；浏览器实际传输不计入网页并发。
    // ==========================================================================
    // 3.8 服务端下载进度同步通道 (用于同步浏览器原生大文件下载进度)
    // ==========================================================================
    const DownloadProgressSync = {
        port: null,
        baseUrl: null,
        parallelUpload: false,
        lastProbeAt: 0,
        lastFailReason: '',
        pollTimer: null,
        polling: false,

        /** 从 dufs 文件 URL 反解磁盘相对逻辑路径（保留 #/%/空格/中文） */
        extractRelativePath(fileUrl) {
            try {
                const parsed = new URL(fileUrl, window.location.origin);
                const rawPath = parsed.pathname.replace(/^\/+/, '');
                if (!rawPath) return '';
                return rawPath.split('/').map(seg => decodeURIComponent(seg)).join('/');
            } catch (_) {
                return '';
            }
        },

        async ensureReady() {
            const now = Date.now();
            if (this.baseUrl && now - this.lastProbeAt < 30000) return this.baseUrl;
            try {
                if (!state.serverInfo || !state.serverInfo.download_port) {
                    const assetsUrl = getAssetsBaseUrlGlobal();
                    const resp = await fetch(assetsUrl + 'server-info.json?t=' + now, { cache: 'no-store' });
                    if (resp.ok) state.serverInfo = await resp.json();
                }
                const dlPort = state.serverInfo && Number(state.serverInfo.download_port);
                if (!Number.isSafeInteger(dlPort) || dlPort <= 0 || dlPort > 65535) {
                    this.baseUrl = null;
                    this.port = null;
                    this.lastFailReason = '当前服务版本未启用下载进度通道（请重启新版 EXE）';
                    return null;
                }
                const candidate = `${window.location.protocol}//${window.location.hostname}:${dlPort}`;
                const controller = new AbortController();
                const timer = setTimeout(() => controller.abort(), 1500);
                try {
                    const probe = await fetch(`${candidate}/__dl/info?t=${now}`, {
                        cache: 'no-store',
                        signal: controller.signal
                    });
                    clearTimeout(timer);
                    if (!probe.ok) throw new Error('probe failed');
                    const data = await probe.json();
                    if (!data || !data.ok) throw new Error('probe invalid');
                    this.port = dlPort;
                    this.baseUrl = candidate;
                    this.parallelUpload = Boolean(data.parallel_upload);
                    this.lastProbeAt = now;
                    this.lastFailReason = '';
                    return candidate;
                } catch (_) {
                    clearTimeout(timer);
                    this.baseUrl = null;
                    this.port = null;
                    this.parallelUpload = false;
                    this.lastFailReason = `无法连接进度通道端口 ${dlPort}，请在电脑端点击「一键放行防火墙」`;
                    return null;
                }
            } catch (_) {
                this.baseUrl = null;
                this.port = null;
                this.parallelUpload = false;
                return null;
            }
        },

        async getParallelUploadBase() {
            const base = await this.ensureReady();
            return (base && this.parallelUpload) ? base : null;
        },

        async buildTrackedUrl(fileUrl, trackId) {
            const relPath = this.extractRelativePath(fileUrl);
            if (!relPath || !trackId) return null;
            const base = await this.ensureReady();
            if (!base) return null;
            return `${base}/__dl/file?path=${encodeURIComponent(relPath)}&id=${encodeURIComponent(trackId)}`;
        },

        schedulePoll(delayMs = 800) {
            if (this.pollTimer || this.polling) return;
            const active = TransferManager.downloadTasks.some(t => t.status === 'browser-downloading' && t.trackId);
            if (!active) return;
            this.pollTimer = setTimeout(() => {
                this.pollTimer = null;
                this.pollNow();
            }, delayMs);
        },

        async pollNow() {
            if (this.polling) return;
            const trackedTasks = TransferManager.downloadTasks.filter(t => t.status === 'browser-downloading' && t.trackId);
            if (trackedTasks.length === 0) return;

            this.polling = true;
            try {
                const base = await this.ensureReady();
                if (!base) {
                    this.polling = false;
                    return;
                }
                const ids = trackedTasks.map(t => t.trackId).join(',');
                const resp = await fetch(`${base}/__dl/progress?ids=${encodeURIComponent(ids)}&t=${Date.now()}`, {
                    cache: 'no-store'
                });
                if (resp.ok) {
                    const data = await resp.json();
                    if (data && Array.isArray(data.tasks)) {
                        const taskMap = new Map(trackedTasks.map(t => [t.trackId, t]));
                        let structuralChanged = false;
                        for (const snap of data.tasks) {
                            const task = taskMap.get(snap.id);
                            if (!task || task.status !== 'browser-downloading') continue;
                            if (!snap.isTracked) {
                                /* 超过 15s 仍未被服务端接收（例如弹窗被拦截或取消） */
                                if (task.handedOffAt && Date.now() - task.handedOffAt > 15000) {
                                    task.status = 'handedoff';
                                    task.speed = task.eta = 0;
                                    structuralChanged = true;
                                }
                                continue;
                            }
                            if (typeof snap.totalBytes === 'number' && snap.totalBytes >= 0) {
                                task.totalBytes = snap.totalBytes;
                            }
                            if (typeof snap.sentBytes === 'number' && snap.sentBytes >= 0) {
                                task.receivedBytes = Math.max(task.receivedBytes || 0, snap.sentBytes);
                            }
                            task.dlStalled = Boolean(snap.stalled);
                            task.speed = task.dlStalled ? 0 : (Number(snap.speedBps) || 0);
                            task.eta = task.dlStalled ? 0 : (Number(snap.etaSeconds) || 0);
                            task.updatedAt = Date.now();

                            if (snap.status === 'completed') {
                                task.status = 'completed';
                                if (task.totalBytes !== null) task.receivedBytes = task.totalBytes;
                                task.speed = task.eta = 0;
                                task.savedLocation = task.savedLocation || '浏览器默认下载目录';
                                task.errorMessage = '';
                                structuralChanged = true;
                            } else if (snap.status === 'aborted') {
                                task.status = 'handedoff';
                                task.speed = task.eta = 0;
                                task.errorMessage = '连接已中断或暂停，请在浏览器下载列表查看或恢复';
                                structuralChanged = true;
                            } else if (snap.status === 'error') {
                                task.status = 'error';
                                task.speed = task.eta = 0;
                                task.errorMessage = snap.errorMessage || '下载传输中断';
                                structuralChanged = true;
                            } else {
                                TransferManager.updateTaskProgressDOM(task);
                            }
                        }
                        if (structuralChanged) {
                            TransferManager.onTaskUpdated();
                        } else {
                            TransferManager.throttledUpdateCapsule();
                        }
                    }
                }
            } catch (_) {
            } finally {
                this.polling = false;
                this.schedulePoll(800);
            }
        }
    };

    const NativeDownloadQueue = {
        tail: Promise.resolve(),
        lastStarted: -Infinity,
        send(filename, url, current) {
            const job = this.tail.then(async () => {
                while (performance.now() - this.lastStarted < 750) {
                    const delay = Math.max(1, Math.ceil(750 - (performance.now() - this.lastStarted)));
                    await new Promise(resolve => setTimeout(resolve, delay));
                }
                if (!current()) return false;
                triggerDirectNativeDownload(filename, url);
                this.lastStarted = performance.now();
                return true;
            });
            this.tail = job.catch(() => { });
            return job;
        }
    };

    class DownloadTask {
        constructor(filename, fileUrl, totalBytes) {
            this.id = 'down_' + Math.random().toString(36).slice(2);
            this.filename = filename;
            this.fileUrl = fileUrl;
            this.totalBytes = Number.isSafeInteger(totalBytes) && totalBytes >= 0 ? totalBytes : null;
            this.receivedBytes = 0;
            this.status = DownloadPathManager.askSaveLocation ? 'awaiting-save' : 'pending';
            this.chunks = [];
            this.speed = this.eta = 0;
            this.errorMessage = '';
            this.validator = null;
            this.generation = 0;
            this.runPromise = null;
            this.resumeRequested = false;
            this.abortController = null;
            this.savedLocation = '';
            this.fileHandle = null;
            this.writable = null;
            this.targetMode = DownloadPathManager.askSaveLocation ? 'ask' : DownloadPathManager.mode;
            this.dirHandle = DownloadPathManager.customDirHandle;
            this.updatedAt = Date.now();
        }

        toSnapshot() {
            return {
                id: this.id,
                filename: this.filename,
                fileUrl: this.fileUrl,
                totalBytes: this.totalBytes,
                receivedBytes: this.receivedBytes,
                status: this.status,
                trackId: this.trackId || '',
                savedLocation: this.savedLocation || '',
                errorMessage: this.errorMessage || '',
                updatedAt: this.updatedAt || Date.now()
            };
        }

        static fromSnapshot(snap) {
            if (!snap || !snap.filename || !snap.fileUrl) return null;
            const task = new DownloadTask(snap.filename, snap.fileUrl, snap.totalBytes);
            task.id = snap.id || task.id;
            task.trackId = snap.trackId || '';
            task.savedLocation = snap.savedLocation || '';
            task.updatedAt = snap.updatedAt || Date.now();
            if (snap.status === 'completed' || snap.status === 'handedoff') {
                task.status = snap.status;
                task.receivedBytes = snap.status === 'completed' && task.totalBytes !== null
                    ? task.totalBytes : (snap.receivedBytes || 0);
                task.errorMessage = snap.errorMessage || '';
            } else if (snap.status === 'browser-downloading' && task.trackId) {
                task.status = 'browser-downloading';
                task.receivedBytes = snap.receivedBytes || 0;
                task.handedOffAt = snap.updatedAt || Date.now();
                task.errorMessage = '';
            } else {
                task.status = 'interrupted';
                task.receivedBytes = 0;
                task.errorMessage = '页面已刷新，点击“重新下载”即可恢复';
            }
            return task;
        }

        retryFromInterrupted() {
            if (this.runPromise) return;
            this.receivedBytes = 0;
            this.chunks = [];
            this.fileHandle = null;
            this.writable = null;
            this.errorMessage = '';
            this.updatedAt = Date.now();
            this.targetMode = DownloadPathManager.askSaveLocation ? 'ask' : DownloadPathManager.mode;
            this.dirHandle = DownloadPathManager.customDirHandle;
            this.status = this.targetMode === 'ask' ? 'awaiting-save' : (TransferManager.suspended ? 'paused' : 'pending');
            TransferManager.saveHistory(true);
            TransferManager.scheduleNext();
        }

        // 必须由用户点击直接调用，让保存选择器保有用户激活。
        async chooseLocation() {
            if (this.runPromise || !['awaiting-save', 'error'].includes(this.status)) return;
            if (typeof window.showSaveFilePicker !== 'function') {
                this.errorMessage = '当前环境不支持保存选择器；可点击“使用浏览器下载”';
                TransferManager.onTaskUpdated();
                return;
            }
            this.status = 'choosing';
            TransferManager.onTaskUpdated();
            try {
                const handle = await window.showSaveFilePicker({ suggestedName: this.filename });
                if (this.status !== 'choosing') return;
                await this.discardPartial();
                this.fileHandle = handle;
                this.targetMode = 'ask';
                this.savedLocation = handle.name;
                this.errorMessage = '';
                this.status = TransferManager.suspended ? 'paused' : 'pending';
                TransferManager.scheduleNext();
            } catch (error) {
                if (this.status !== 'choosing') return;
                this.status = error.name === 'AbortError' ? 'awaiting-save' : 'error';
                this.errorMessage = error.name === 'AbortError' ? '' : `选择保存位置失败：${error.message}`;
            }
            TransferManager.onTaskUpdated();
        }

        async useBrowser() {
            if (this.runPromise || !['awaiting-save', 'error'].includes(this.status)) return;
            this.status = 'resetting';
            await this.discardPartial();
            this.fileHandle = null;
            this.targetMode = 'default';
            this.savedLocation = '浏览器默认下载目录';
            this.status = TransferManager.suspended ? 'paused' : 'pending';
            TransferManager.scheduleNext();
        }

        start() {
            if (this.status !== 'pending' || this.runPromise) return;
            if (this.targetMode === 'ask' && !this.fileHandle) {
                this.status = 'awaiting-save';
                TransferManager.onTaskUpdated();
                return;
            }
            this.status = 'running';
            this.errorMessage = '';
            this.resumeRequested = false;
            const generation = ++this.generation;
            this.runPromise = Promise.resolve().then(() => this.run(generation));
        }

        async discardPartial() {
            if (this.writable) {
                const writable = this.writable;
                this.writable = null;
                try { await writable.abort(); } catch (_) { }
            }
            this.receivedBytes = 0;
            this.validator = null;
            this.chunks = [];
        }

        async prepareTarget() {
            if (this.writable) return;
            if (this.targetMode === 'custom' && !this.fileHandle) {
                if (!this.dirHandle) throw new Error('自定义保存目录不可用，请重新选择保存位置');
                const permission = await this.dirHandle.queryPermission({ mode: 'readwrite' });
                if (permission !== 'granted') throw new Error('保存目录权限未授予，请点击“选择保存位置”');
                try {
                    await this.dirHandle.getFileHandle(this.filename, { create: false });
                } catch (error) {
                    if (error.name !== 'NotFoundError') throw error;
                    this.fileHandle = await this.dirHandle.getFileHandle(this.filename, { create: true });
                }
                if (!this.fileHandle) throw new Error('保存目录已有同名文件，请选择其他保存位置');
                this.savedLocation = this.dirHandle.name;
            }
            if (this.fileHandle) {
                // 同一页面内的多个任务也不能同时写入同一目标。
                for (const other of TransferManager.downloadTasks) {
                    if (other === this || !other.fileHandle || ['cancelled', 'handedoff'].includes(other.status)) continue;
                    if (await this.fileHandle.isSameEntry(other.fileHandle)) {
                        this.fileHandle = null;
                        throw new Error('该保存位置已被其他下载任务使用，请另选位置');
                    }
                }
                this.writable = await this.fileHandle.createWritable();
            } else if (this.targetMode !== 'default') {
                throw new Error('请先选择保存位置');
            } else {
                this.savedLocation = '浏览器默认下载目录';
            }
        }

        validateResponse(response, offset) {
            if (offset && response.status === 416) throw new Error('RESTART_NEEDED');
            if (!response.ok) throw new Error(`HTTP ${response.status}`);
            const rawLength = response.headers.get('Content-Length');
            const length = rawLength === null ? null : Number(rawLength);
            if (length !== null && (!Number.isSafeInteger(length) || length < 0)) throw new Error('响应长度无效');
            const etag = response.headers.get('ETag');
            const validator = etag && !etag.startsWith('W/') ? { name: 'ETag', value: etag } :
                response.headers.get('Last-Modified') ? { name: 'Last-Modified', value: response.headers.get('Last-Modified') } : null;
            if (offset) {
                const range = /^bytes (\d+)-(\d+)\/(\d+)$/.exec(response.headers.get('Content-Range') || '');
                if (!this.validator || !validator || this.validator.name !== validator.name || this.validator.value !== validator.value ||
                    response.status !== 206 || !range || !range.slice(1).every(n => Number.isSafeInteger(Number(n))) ||
                    Number(range[1]) !== offset || Number(range[2]) < offset || Number(range[2]) + 1 !== Number(range[3]) ||
                    (length !== null && length !== Number(range[2]) - offset + 1) ||
                    (this.totalBytes !== null && this.totalBytes !== Number(range[3]))) throw new Error('RESTART_NEEDED');
                this.totalBytes = Number(range[3]);
            } else {
                if (response.status !== 200) throw new Error(`下载响应状态不匹配 (HTTP ${response.status})`);
                this.totalBytes = length;
                this.validator = validator;
            }
            return length;
        }

        async handoff(url, current) {
            /* 仅原始大文件直链尝试走服务端进度统计通道；Blob URL 直接交接浏览器 */
            const isBlob = typeof url === 'string' && url.startsWith('blob:');
            if (!isBlob) {
                const candidateTrackId = `dl_${Date.now()}_${Math.random().toString(36).slice(2, 10)}`;
                const trackedUrl = await DownloadProgressSync.buildTrackedUrl(url, candidateTrackId);
                if (trackedUrl) {
                    /* 先切换状态再触发下载，确保 beforeunload 不会把跨端口下载当成中断页面传输 */
                    this.trackId = candidateTrackId;
                    this.handedOffAt = Date.now();
                    this.savedLocation = '浏览器默认下载目录';
                    this.status = 'browser-downloading';
                    this.errorMessage = '';
                    if (!await NativeDownloadQueue.send(this.filename, trackedUrl, () => this.trackId === candidateTrackId && this.status === 'browser-downloading')) {
                        return;
                    }
                    DownloadProgressSync.schedulePoll(300);
                    showToast(`“${this.filename}”已开始通过浏览器下载，正在实时同步进度`, 'info', 3500);
                    return;
                }
            }
            if (!await NativeDownloadQueue.send(this.filename, url, current)) return;
            if (isBlob) {
                /* 小文件已在网页内 100% 收齐并触发浏览器保存，保持满格进度与定位按钮 */
                this.status = 'completed';
                if (this.totalBytes !== null) this.receivedBytes = this.totalBytes;
                this.savedLocation = this.savedLocation || '浏览器默认下载目录';
                this.errorMessage = '';
                this.speed = this.eta = 0;
                showToast(`“${this.filename}”已完成下载，已交由浏览器保存`, 'success', 3200);
                return;
            }
            this.status = 'handedoff';
            if (DownloadProgressSync.lastFailReason) {
                this.errorMessage = DownloadProgressSync.lastFailReason;
            }
            showToast(`“${this.filename}”已交给浏览器，请在浏览器下载列表查看结果`, 'info', 4000);
        }

        async run(generation) {
            const current = () => generation === this.generation && this.status === 'running';
            const controller = this.abortController = new AbortController();
            let response, reader, timer;
            let timedOut = false;
            let diskOperation = false;
            let restartNeeded = false;
            const armIdle = () => {
                clearTimeout(timer);
                timer = setTimeout(() => { timedOut = true; controller.abort(); }, TRANSFER_LIMITS.idleMs);
            };
            try {
                if (!current()) return;
                diskOperation = true;
                await this.prepareTarget();
                diskOperation = false;
                if (!current()) return;
                if (this.targetMode === 'default' && this.totalBytes > 50 * 1024 * 1024) {
                    await this.handoff(this.fileUrl, current);
                    return;
                }
                const offset = this.receivedBytes;
                const headers = {};
                if (offset > 0) {
                    headers['Range'] = `bytes=${offset}-`;
                    if (this.validator) headers['If-Range'] = this.validator.value;
                }
                armIdle();
                response = await fetch(this.fileUrl, { method: 'GET', headers, signal: controller.signal });
                if (!current()) return;
                this.validateResponse(response, offset);
                clearTimeout(timer);
                if (this.targetMode === 'default' && offset === 0 && (this.totalBytes === null || this.totalBytes > 50 * 1024 * 1024)) {
                    controller.abort();
                    await this.handoff(this.fileUrl, current);
                    return;
                }
                reader = response.body.getReader();
                let lastTime = performance.now();
                let lastLoaded = this.receivedBytes;
                while (current()) {
                    armIdle();
                    const { done, value } = await reader.read();
                    clearTimeout(timer);
                    if (!current()) return;
                    if (timedOut) throw new Error('下载无进展超时（60 s），可继续重试');
                    if (done) break;
                    if (this.writable) {
                        diskOperation = true;
                        await this.writable.write(value);
                        diskOperation = false;
                    } else {
                        if (this.receivedBytes + value.byteLength > 50 * 1024 * 1024) {
                            controller.abort();
                            throw new Error('响应超出内存缓存上限（50 MiB），请使用浏览器直接下载');
                        }
                        this.chunks.push(value);
                    }
                    // write 完成后才确认偏移；暂停期间也等待这一块写入结束。
                    this.receivedBytes += value.byteLength;
                    const now = performance.now();
                    if (now - lastTime >= 200) {
                        this.speed = (this.receivedBytes - lastLoaded) * 1000 / (now - lastTime);
                        this.eta = this.speed && this.totalBytes !== null ? Math.max(0, this.totalBytes - this.receivedBytes) / this.speed : 0;
                        lastTime = now;
                        lastLoaded = this.receivedBytes;
                        TransferManager.updateTaskProgressDOM(this);
                    }
                }
                if (!current()) return;
                if (this.totalBytes !== null && this.receivedBytes !== this.totalBytes) throw new Error('下载数据长度不完整，可继续重试');
                this.status = 'finishing';
                this.speed = this.eta = 0;
                TransferManager.onTaskUpdated();
                if (this.writable) {
                    diskOperation = true;
                    await this.writable.close();
                    this.writable = null;
                    diskOperation = false;
                    this.status = 'completed';
                } else {
                    const blob = new Blob(this.chunks, { type: 'application/octet-stream' });
                    this.chunks = [];
                    const blobUrl = URL.createObjectURL(blob);
                    try {
                        await this.handoff(blobUrl, () => generation === this.generation && this.status === 'finishing');
                    } finally {
                        setTimeout(() => URL.revokeObjectURL(blobUrl), 60000);
                    }
                }
            } catch (error) {
                if (diskOperation) {
                    await this.discardPartial();
                } else if (this.status === 'cancelling' || (this.status === 'pausing' && !timedOut)) {
                    return;
                }
                if (error.message === 'RESTART_NEEDED' && current()) {
                    restartNeeded = true;
                } else if (this.status !== 'cancelling') {
                    this.status = 'error';
                    this.resumeRequested = false;
                    this.errorMessage = diskOperation ? `保存文件失败：${error.message}` :
                        timedOut ? '下载无进展超时（60 s），可继续重试' : error.message;
                }
            } finally {
                clearTimeout(timer);
                controller.abort();
                try {
                    if (reader) await reader.cancel();
                    else if (response && response.body) await response.body.cancel();
                } catch (_) { }
                if (restartNeeded || this.status === 'cancelling') await this.discardPartial();
                if (this.status === 'cancelling') {
                    this.fileHandle = null;
                    this.status = 'cancelled';
                    TransferManager.removeDownloadTask(this.id);
                } else if (restartNeeded && current()) {
                    this.status = TransferManager.suspended ? 'paused' : 'pending';
                } else if (this.status === 'pausing') {
                    this.status = this.resumeRequested && !TransferManager.suspended ? 'pending' : 'paused';
                }
                this.abortController = null;
                this.speed = this.eta = 0;
                this.runPromise = null;
                TransferManager.onTaskUpdated();
                TransferManager.scheduleNext();
            }
        }

        pause() {
            if (this.status === 'pending') this.status = 'paused';
            else if (this.status === 'running') {
                this.status = 'pausing';
                if (this.abortController) this.abortController.abort();
            } else return;
            this.resumeRequested = false;
            this.speed = this.eta = 0;
            TransferManager.onTaskUpdated();
            TransferManager.scheduleNext();
        }

        resume() {
            if (this.status === 'pausing') { this.resumeRequested = true; return; }
            if (!['paused', 'error'].includes(this.status) || this.runPromise) return;
            this.status = this.targetMode === 'ask' && !this.fileHandle ? 'awaiting-save' : 'pending';
            TransferManager.scheduleNext();
        }

        async restart() {
            if (this.status !== 'error' || this.runPromise) return;
            this.status = 'resetting';
            await this.discardPartial();
            this.totalBytes = null;
            this.status = TransferManager.suspended ? 'paused' : 'pending';
            TransferManager.scheduleNext();
        }

        async cancel() {
            if (['finishing', 'cancelling', 'resetting'].includes(this.status)) return;
            ++this.generation;
            this.status = 'cancelling';
            this.resumeRequested = false;
            if (this.abortController) this.abortController.abort();
            TransferManager.onTaskUpdated();
            if (this.runPromise) return;
            await this.discardPartial();
            this.fileHandle = null;
            this.status = 'cancelled';
            TransferManager.removeDownloadTask(this.id);
        }
    }

    const TransferManager = {
        STORAGE_KEY: 'lan_transfer_tasks_v1',
        DRAWER_STATE_KEY: 'lan_transfer_drawer_v1',
        MAX_HISTORY_ITEMS: 100,
        uploadTasks: [],
        downloadTasks: [],
        maxConcurrent: 3,
        maxConcurrentDownloads: 2,
        scheduling: false,
        suspended: false,
        pages: { upload: 0, download: 0 },
        pageSize: 50,
        renderTimer: null,
        capsuleTimer: null,
        historyTimer: null,
        resumeInputEl: null,
        resumePickingTaskId: null,

        hasActiveNetworkTransfers() {
            const activeUp = this.uploadTasks.some(t => !t.native && ['running', 'verifying', 'pausing'].includes(t.status));
            const activeDown = this.downloadTasks.some(t => ['running', 'finishing', 'pausing'].includes(t.status));
            return activeUp || activeDown;
        },

        saveDrawerState(open, tab) {
            try {
                const prev = JSON.parse(sessionStorage.getItem(this.DRAWER_STATE_KEY) || '{}');
                const next = {
                    open: typeof open === 'boolean' ? open : Boolean(prev.open),
                    tab: tab || prev.tab || 'upload'
                };
                sessionStorage.setItem(this.DRAWER_STATE_KEY, JSON.stringify(next));
            } catch (_) { }
        },

        saveHistory(immediate = false) {
            const persist = () => {
                this.historyTimer = null;
                try {
                    const upSnaps = this.uploadTasks
                        .filter(t => !t.native && t.status !== 'cancelled' && typeof t.toSnapshot === 'function')
                        .slice(-this.MAX_HISTORY_ITEMS)
                        .map(t => t.toSnapshot());
                    const downSnaps = this.downloadTasks
                        .filter(t => t.status !== 'cancelled' && typeof t.toSnapshot === 'function')
                        .slice(-this.MAX_HISTORY_ITEMS)
                        .map(t => t.toSnapshot());
                    localStorage.setItem(this.STORAGE_KEY, JSON.stringify({
                        uploads: upSnaps,
                        downloads: downSnaps
                    }));
                } catch (_) { }
            };
            if (immediate) {
                clearTimeout(this.historyTimer);
                persist();
                return;
            }
            if (this.historyTimer) return;
            this.historyTimer = setTimeout(persist, 1200);
        },

        restoreHistory() {
            try {
                const raw = localStorage.getItem(this.STORAGE_KEY);
                if (raw) {
                    const parsed = JSON.parse(raw);
                    if (Array.isArray(parsed.uploads)) {
                        for (const snap of parsed.uploads) {
                            const task = UploadTask.fromSnapshot(snap);
                            if (task) this.uploadTasks.push(task);
                        }
                    }
                    if (Array.isArray(parsed.downloads)) {
                        for (const snap of parsed.downloads) {
                            const task = DownloadTask.fromSnapshot(snap);
                            if (task) this.downloadTasks.push(task);
                        }
                    }
                }
            } catch (_) { }

            // 恢复刷新前的传输抽屉展开态与当前激活 Tab
            try {
                const drawerState = JSON.parse(sessionStorage.getItem(this.DRAWER_STATE_KEY) || '{}');
                if (drawerState && drawerState.open && (this.uploadTasks.length > 0 || this.downloadTasks.length > 0)) {
                    this.openDrawer(drawerState.tab === 'download' ? 'download' : 'upload');
                }
            } catch (_) { }

            this.onTaskUpdated();

            // 异步向服务端 HEAD 核对所有刷新中断上传任务的真实已落盘进度
            const interruptedUploads = this.uploadTasks.filter(t => !t.native && t.status === 'interrupted');
            for (const task of interruptedUploads) {
                task.reconcileAfterReload();
            }

            // 恢复刷新前仍在进行的浏览器大文件下载进度同步
            if (this.downloadTasks.some(t => t.status === 'browser-downloading' && t.trackId)) {
                DownloadProgressSync.schedulePoll(200);
            }
        },

        pickResumeFile(taskId) {
            const task = this.uploadTasks.find(t => t.id === taskId && !t.native);
            if (!task) return;
            if (!this.resumeInputEl) {
                const input = document.createElement('input');
                input.type = 'file';
                input.style.display = 'none';
                input.onchange = () => {
                    const target = this.uploadTasks.find(t => t.id === this.resumePickingTaskId && !t.native);
                    if (target && input.files && input.files.length > 0) {
                        if (target.attachFile(input.files[0])) {
                            showToast(`已绑定原文件 "${target.filename}"，正在恢复断点续传`, 'info', 3000);
                        }
                    }
                    input.value = '';
                    this.resumePickingTaskId = null;
                };
                document.body.appendChild(input);
                this.resumeInputEl = input;
            }
            this.resumePickingTaskId = taskId;
            this.resumeInputEl.click();
        },

        retryInterruptedDownload(id) {
            const task = this.downloadTasks.find(t => t.id === id);
            if (task && typeof task.retryFromInterrupted === 'function') {
                task.retryFromInterrupted();
            }
        },

        async addUploadFiles(files, targetDir) {
            const snapshot = Array.from(files);
            const directory = targetDir || state.currentPath;
            const normDir = normalizePath(directory);
            this.openDrawer('upload');
            let skipped = 0;
            let resumed = 0;
            const targets = new Set(this.uploadTasks.filter(t => !['completed', 'cancelled', 'interrupted'].includes(t.status)).map(t => t.targetKey));
            for (let i = 0; i < snapshot.length; i++) {
                const file = snapshot[i];
                snapshot[i] = null;
                const rawRel = sanitizeRelativePath(file);
                const interruptedMatch = this.uploadTasks.find(t =>
                    !t.native && t.status === 'interrupted' &&
                    normalizePath(t.targetDir) === normDir &&
                    t.rawRelative === rawRel &&
                    t.totalBytes === file.size
                );
                if (interruptedMatch) {
                    if (interruptedMatch.attachFile(file)) resumed++;
                    targets.add(interruptedMatch.targetKey);
                    continue;
                }
                const task = new UploadTask(file, directory);
                const key = task.targetKey;
                if (targets.has(key)) { skipped++; continue; }
                targets.add(key);
                if (this.suspended) task.status = 'paused';
                this.uploadTasks.push(task);
                this.pages.upload = 0;
                if (i % 100 === 99) {
                    this.scheduleNext();
                    await new Promise(resolve => setTimeout(resolve, 0));
                }
            }
            this.saveHistory(true);
            this.scheduleNext();
            this.onTaskUpdated();
            const addedCount = snapshot.length - skipped - resumed;
            const parts = [];
            if (addedCount > 0) parts.push(`已添加 ${addedCount} 个上传任务`);
            if (resumed > 0) parts.push(`恢复 ${resumed} 个跨刷新断点续传任务`);
            if (skipped > 0) parts.push(`跳过 ${skipped} 个同路径任务`);
            if (parts.length) showToast(parts.join('，'), 'info');
        },

        addDownloadFile(filename, fileUrl, totalBytes, defer = false) {
            const task = new DownloadTask(filename, fileUrl, totalBytes);
            if (this.suspended && task.status === 'pending') task.status = 'paused';
            this.downloadTasks.push(task);
            this.pages.download = 0;
            if (!defer) {
                this.openDrawer('download');
                this.scheduleNext();
            }
            this.onTaskUpdated();
            return task;
        },

        async addDownloadFiles(files) {
            if (!files.length) return;
            this.openDrawer('download');
            const activeUrls = new Set(this.downloadTasks.filter(t => !['completed', 'handedoff', 'cancelled'].includes(t.status)).map(t => t.fileUrl.toLowerCase()));
            let skipped = 0;
            let added = 0;
            for (let i = 0; i < files.length; i++) {
                const file = files[i];
                const key = (file.url || file.name).toLowerCase();
                if (activeUrls.has(key)) { skipped++; continue; }
                activeUrls.add(key);
                this.addDownloadFile(file.name, file.url, file.size, true);
                added++;
                if (i % 100 === 99) {
                    this.scheduleNext();
                    await new Promise(resolve => setTimeout(resolve, 0));
                }
            }
            this.scheduleNext();
            this.onTaskUpdated();
            showToast(`已添加 ${added} 个下载任务${skipped ? `，跳过 ${skipped} 个已在队列的任务` : ''}`, 'info');
        },

        chooseDownloadLocation(id) {
            const task = this.downloadTasks.find(t => t.id === id);
            if (task) task.chooseLocation();
        },

        useBrowserDownload(id) {
            const task = this.downloadTasks.find(t => t.id === id);
            if (task) task.useBrowser();
        },

        restartDownloadTask(id) {
            const task = this.downloadTasks.find(t => t.id === id);
            if (task) task.restart();
        },

        scheduleNext() {
            if (this.scheduling || this.suspended) return;
            this.scheduling = true;
            try {
                // 上传并发调度 (上限 maxConcurrent: 3)
                let runningUploads = this.uploadTasks.filter(t => t.runPromise || ['running', 'verifying', 'pausing', 'cancelling'].includes(t.status)).length;
                for (const task of this.uploadTasks) {
                    if (runningUploads >= this.maxConcurrent) break;
                    if (task.native || task.status !== 'pending') continue;
                    runningUploads++;
                    try { task.start(); }
                    catch (error) {
                        if (task.stopRequest) task.stopRequest();
                        task.status = 'error';
                        task.errorMessage = error.message;
                    }
                }

                // 下载并发调度 (专属上限 maxConcurrentDownloads: 2，杜绝多大文件并发撑爆内存)
                let runningDownloads = this.downloadTasks.filter(t => t.runPromise || ['running', 'pausing', 'finishing', 'cancelling'].includes(t.status)).length;
                for (const task of this.downloadTasks) {
                    if (runningDownloads >= (this.maxConcurrentDownloads || 2)) break;
                    if (task.status !== 'pending') continue;
                    try {
                        task.start();
                        if (task.runPromise) runningDownloads++;
                    }
                    catch (error) {
                        task.status = 'error';
                        task.errorMessage = error.message;
                    }
                }
            } finally { this.scheduling = false; }
            this.onTaskUpdated();
        },

        pauseAll() {
            this.suspended = true;
            this.uploadTasks.forEach(t => t.pause());
            this.downloadTasks.forEach(t => t.pause());
            this.onTaskUpdated();
            showToast('已暂停可暂停的传输任务；其他任务可单独取消', 'info');
        },

        resumeAll() {
            this.suspended = false;
            this.uploadTasks.forEach(t => {
                if (t.status === 'paused') t.status = 'pending';
            });
            this.downloadTasks.forEach(t => {
                if (t.status === 'pausing') t.resumeRequested = true;
                else if (t.status === 'paused') t.status = 'pending';
            });
            this.scheduleNext();
            showToast('已开始排队传输', 'info');
        },

        clearCompleted() {
            this.uploadTasks.filter(t => t.native && ['completed', 'cancelled'].includes(t.status)).forEach(t => LocalCopy.removed.add(t.id));
            this.uploadTasks = this.uploadTasks.filter(t => !['completed', 'cancelled'].includes(t.status));
            this.downloadTasks = this.downloadTasks.filter(t => !['completed', 'handedoff', 'cancelled'].includes(t.status));
            this.saveHistory(true);
            this.onTaskUpdated();
            showToast('已清空所有已完成任务记录', 'info');
        },

        removeUploadTask(id) {
            this.uploadTasks = this.uploadTasks.filter(t => t.id !== id);
            this.saveHistory(true);
            this.onTaskUpdated();
            this.scheduleNext();
        },

        removeDownloadTask(id) {
            this.downloadTasks = this.downloadTasks.filter(t => t.id !== id);
            this.saveHistory(true);
            this.onTaskUpdated();
            this.scheduleNext();
        },

        updateTaskProgressDOM(task) {
            const card = document.getElementById(task.id);
            if (!card) return;
            const isUpload = task.id.startsWith('up_') || task.native;
            const verifying = isUpload && task.status === 'verifying';
            const currentBytes = isUpload ? (verifying ? (task.readBytes || 0) : task.uploadedBytes) : task.receivedBytes;
            const percent = task.totalBytes > 0 ? Math.min(100, currentBytes * 100 / task.totalBytes).toFixed(1) : (task.status === 'completed' ? 100 : 0);

            // 更新进度条
            const bar = card.querySelector('.task-progress-bar');
            if (bar) {
                bar.style.width = percent + '%';
                bar.className = 'task-progress-bar ' + task.status;
            }

            // 更新状态徽标
            const badge = card.querySelector('.task-badge-status');
            if (badge) {
                badge.className = 'task-badge-status ' + task.status;
                badge.textContent = this.getStatusText(task.status);
            }

            // 更新已传大小 / 进度百分比 / 速度 / ETA
            const metaSpans = card.querySelectorAll('.task-meta-row span');
            if (metaSpans.length >= 2) {
                const isBrowserDl = task.status === 'browser-downloading';
                metaSpans[0].textContent = `${verifying ? '已校验 ' : (isBrowserDl ? '已发送 ' : '')}${formatBytes(currentBytes)} / ${task.totalBytes === null ? '总大小未知' : formatBytes(task.totalBytes) + ' (' + percent + '%)'}`;
                if (isBrowserDl && task.dlStalled) {
                    metaSpans[1].textContent = '等待浏览器确认或接收缓冲...';
                } else {
                    metaSpans[1].textContent = (task.status === 'running' || isBrowserDl) ? formatSpeed(task.speed) + (task.totalBytes === null ? '' : ' · 剩余 ' + formatETA(task.eta)) : '';
                }
            }

            // 节流触发速度徽标、右下角胶囊与进度持久化快照
            this.throttledUpdateCapsule();
            this.saveHistory(false);
        },

        throttledUpdateCapsule() {
            if (this.capsuleTimer) return;
            this.capsuleTimer = setTimeout(() => {
                this.capsuleTimer = null;
                this.updateHeaderAndCapsule();
            }, 300);
        },

        onTaskUpdated() {
            this.saveHistory(false);
            if (this.renderTimer) return;
            this.renderTimer = setTimeout(() => {
                this.renderTimer = null;
                if (document.getElementById('transferDrawer').classList.contains('active')) this.renderTaskList();
                this.updateHeaderAndCapsule();
            }, 200);
        },

        triggerDirectoryRefresh(immediate = false) {
            clearTimeout(this.refreshTimer);
            const delay = immediate ? 0 : 100;
            this.refreshTimer = setTimeout(() => {
                this.refreshTimer = null;
                loadDirectory(state.currentPath, false);
            }, delay);
        },

        pageTasks(type, delta) {
            this.pages[type] = Math.max(0, this.pages[type] + delta);
            this.onTaskUpdated();
        },

        taskPage(type, tasks) {
            this.pages[type] = Math.min(this.pages[type], Math.max(0, Math.ceil(tasks.length / this.pageSize) - 1));
            const ordered = tasks.slice().reverse();
            return ordered.slice(this.pages[type] * this.pageSize, (this.pages[type] + 1) * this.pageSize);
        },

        taskPager(type, count) {
            return `<div class="task-meta-row"><button onclick="TransferManager.pageTasks('${type}', -1)" ${this.pages[type] === 0 ? 'disabled' : ''}>上一页</button>
                <span>${this.pages[type] + 1} / ${Math.max(1, Math.ceil(count / this.pageSize))} 页 · ${count} 项</span>
                <button onclick="TransferManager.pageTasks('${type}', 1)" ${(this.pages[type] + 1) * this.pageSize >= count ? 'disabled' : ''}>下一页</button></div>`;
        },

        updateHeaderAndCapsule() {
            let totalUpSpeed = 0;
            let totalDownSpeed = 0;
            let activeCount = 0;

            for (const t of this.uploadTasks) {
                if (['running', 'verifying'].includes(t.status)) {
                    totalUpSpeed += t.speed;
                    activeCount++;
                } else if (t.status === 'pending') {
                    activeCount++;
                }
            }

            for (const t of this.downloadTasks) {
                if (t.status === 'running' || t.status === 'browser-downloading') {
                    totalDownSpeed += t.speed;
                    activeCount++;
                } else if (t.status === 'pending' || t.runPromise) {
                    activeCount++;
                }
            }

            // 更新右下角胶囊（同步 has-active 状态供移动端空闲自动隐藏）
            document.getElementById('capsuleUpSpeed').innerText = `↑ ${formatSpeed(totalUpSpeed)}`;
            document.getElementById('capsuleDownSpeed').innerText = `↓ ${formatSpeed(totalDownSpeed)}`;
            const transferCapsule = document.getElementById('transferCapsule');
            const capsuleBadge = document.getElementById('capsuleBadge');
            const headerActiveCount = document.getElementById('headerActiveCount');

            if (transferCapsule) {
                transferCapsule.classList.toggle('has-active', activeCount > 0);
            }
            if (activeCount > 0) {
                capsuleBadge.innerText = activeCount;
                capsuleBadge.style.display = 'block';
                headerActiveCount.innerText = activeCount;
                headerActiveCount.style.display = 'inline-block';
            } else {
                capsuleBadge.style.display = 'none';
                headerActiveCount.style.display = 'none';
            }

            // Tab 徽标更新
            document.getElementById('tabUploadBadge').innerText = this.uploadTasks.length;
            document.getElementById('tabDownloadBadge').innerText = this.downloadTasks.length;
        },

        renderEmptyState(type) {
            if (type === 'upload') {
                return `
                <div class="task-empty-state">
                    <div class="empty-task-icon up">↑</div>
                    <h4>暂无上传任务</h4>
                    <p>选择手机照片、视频或本地文件即可高速投送至电脑</p>
                    <button type="button" class="btn btn-primary btn-sm empty-task-btn" data-action="quick-upload">立即上传文件</button>
                </div>`;
            }
            return `
            <div class="task-empty-state">
                <div class="empty-task-icon down">↓</div>
                <h4>暂无下载任务</h4>
                <p>在文件列表中点击 ⬇ 即可将文件加入高速下载队列</p>
            </div>`;
        },

        renderTaskList() {
            const uploadList = document.getElementById('uploadTaskList');
            const downloadList = document.getElementById('downloadTaskList');

            // 渲染上传列表
            if (this.uploadTasks.length === 0) {
                uploadList.innerHTML = this.renderEmptyState('upload');
            } else {
                uploadList.innerHTML = this.taskPage('upload', this.uploadTasks).map(t => {
                    const verifying = t.status === 'verifying';
                    const currentBytes = verifying ? (t.readBytes || 0) : t.uploadedBytes;
                    const percent = t.totalBytes > 0 ? ((currentBytes / t.totalBytes) * 100).toFixed(1) : t.status === 'completed' ? 100 : 0;
                    return `
                    <div class="task-card" id="${t.id}">
                        <div class="task-top">
                            <div class="task-name-box">
                                <span class="task-file-icon">📤</span>
                                <span class="task-file-name" title="${escapeHtml(t.filename)}">${escapeHtml(t.filename)}</span>
                                ${t.status === 'completed' && !t.native ? `<span class="task-destination-tag">${escapeHtml(t.targetDir || '/')}</span>` : ''}
                            </div>
                            <span class="task-badge-status ${t.status}">${this.getStatusText(t.status)}</span>
                        </div>
                        ${t.errorMessage ? `<div class="task-error-tip" title="${escapeHtml(t.errorMessage)}">${escapeHtml(t.errorMessage)}</div>` : ''}
                        <div class="task-progress-track">
                            <div class="task-progress-bar ${t.status}" style="width: ${percent}%"></div>
                        </div>
                        <div class="task-meta-row">
                            <span>${verifying ? '已校验 ' : ''}${formatBytes(currentBytes)} / ${formatBytes(t.totalBytes)} (${percent}%)</span>
                            <span>${t.status === 'running' ? formatSpeed(t.speed) + ' · 剩余 ' + formatETA(t.eta) : ''}</span>
                        </div>
                        <div class="task-actions">
                            ${!t.native && t.status === 'interrupted' ? `<button class="task-action-btn primary" onclick="window.TransferManager.pickResumeFile('${t.id}')">📂 选择原文件续传</button>` : ''}
                            ${!t.native && ['running', 'verifying'].includes(t.status) ? `<button class="task-action-btn" onclick="window.TransferManager.pauseTask('up', '${t.id}')">⏸ 暂停</button>` : ''}
                            ${!t.native && (t.status === 'paused' || t.status === 'error') ? `<button class="task-action-btn" onclick="window.TransferManager.resumeTask('up', '${t.id}')">▶ 继续</button>` : ''}
                            <button class="task-action-btn danger" onclick="window.TransferManager.cancelTask('up', '${t.id}')">${['completed', 'cancelled', 'interrupted'].includes(t.status) ? '移除记录' : '✕ 取消'}</button>
                        </div>
                    </div>`;
                }).join('') + this.taskPager('upload', this.uploadTasks.length);
            }

            // 渲染下载列表
            if (this.downloadTasks.length === 0) {
                downloadList.innerHTML = this.renderEmptyState('download');
            } else {
                downloadList.innerHTML = this.taskPage('download', this.downloadTasks).map(t => {
                    const percent = t.status === 'handedoff' ? 0 : t.totalBytes > 0 ? Math.min(100, t.receivedBytes * 100 / t.totalBytes).toFixed(1) : t.status === 'completed' ? 100 : 0;
                    return `
                    <div class="task-card" id="${t.id}">
                        <div class="task-top">
                            <div class="task-name-box">
                                <span class="task-file-icon">📥</span>
                                <span class="task-file-name" title="${escapeHtml(t.filename)}">${escapeHtml(t.filename)}</span>
                                ${t.status === 'completed' ? `<span class="task-destination-tag">${escapeHtml(t.savedLocation || '默认目录')}</span>` : ''}
                            </div>
                            <span class="task-badge-status ${t.status}">${this.getStatusText(t.status)}</span>
                        </div>
                        ${t.errorMessage ? `<div class="task-error-tip" title="${escapeHtml(t.errorMessage)}">${escapeHtml(t.errorMessage)}</div>` : ''}
                        <div class="task-progress-track">
                            <div class="task-progress-bar ${t.status}" style="width: ${percent}%"></div>
                        </div>
                        <div class="task-meta-row">
                            <span>${t.status === 'handedoff' ? '保存结果以浏览器下载列表为准' : (t.status === 'browser-downloading' ? '已发送 ' : '') + formatBytes(t.receivedBytes) + ' / ' + (t.totalBytes === null ? '总大小未知' : formatBytes(t.totalBytes) + ' (' + percent + '%)')}</span>
                            <span>${(t.status === 'browser-downloading' && t.dlStalled) ? '等待浏览器确认或接收缓冲...' : ((t.status === 'running' || t.status === 'browser-downloading') ? formatSpeed(t.speed) + (t.totalBytes === null ? '' : ' · 剩余 ' + formatETA(t.eta)) : '')}</span>
                        </div>
                        <div class="task-actions">
                            ${t.status === 'completed' ? `
                                ${LocalCopy.enabled ? `<button class="task-action-btn primary" onclick="window.TransferManager.revealDownloadedFile('${t.id}')">📂 打开所在位置</button>` : (t.fileHandle ? `<button class="task-action-btn primary" onclick="window.TransferManager.openDownloadedFile('${t.id}')">📂 打开文件</button>` : '')}
                                <button class="task-action-btn" onclick="window.TransferManager.showDownloadedLocation('${t.id}')">📍 所在路径</button>
                            ` : ''}
                            ${t.status === 'interrupted' ? `<button class="task-action-btn primary" onclick="window.TransferManager.retryInterruptedDownload('${t.id}')">↻ 重新下载</button>` : ''}
                            ${t.status === 'running' ? `<button class="task-action-btn" onclick="window.TransferManager.pauseTask('down', '${t.id}')">⏸ 暂停</button>` : ''}
                            ${t.status === 'paused' || t.status === 'error' ? `<button class="task-action-btn" onclick="window.TransferManager.resumeTask('down', '${t.id}')">▶ 继续</button>` : ''}
                            ${['awaiting-save', 'error'].includes(t.status) ? `
                                <button class="task-action-btn primary" onclick="window.TransferManager.chooseDownloadLocation('${t.id}')">选择保存位置</button>
                                <button class="task-action-btn" onclick="window.TransferManager.useBrowserDownload('${t.id}')">使用浏览器下载</button>
                            ` : ''}
                            ${t.status === 'browser-downloading' ? '<span style="font-size:12px;color:var(--text-muted);">实时同步服务端已发送进度，暂停/取消请在浏览器下载列表操作</span>' : ''}
                            ${t.status === 'handedoff' ? (LocalCopy.enabled ? `<button class="task-action-btn primary" onclick="window.TransferManager.revealDownloadedFile('${t.id}')">📂 打开所在位置</button>` : '<span>请在浏览器下载列表管理进度和查看结果</span>') : ''}
                            ${!['finishing', 'cancelling', 'resetting'].includes(t.status) ? `<button class="task-action-btn danger" onclick="window.TransferManager.cancelTask('down', '${t.id}')">${['completed', 'handedoff', 'interrupted', 'browser-downloading'].includes(t.status) ? '移除记录' : '✕ 取消'}</button>` : ''}
                        </div>
                    </div>`;
                }).join('') + this.taskPager('download', this.downloadTasks.length);
            }
        },

        async revealDownloadedFile(id) {
            const task = this.downloadTasks.find(t => t.id === id);
            if (!task) return;
            const res = await LocalCopy.revealDownload(task.filename);
            if (res && res.ok) {
                if (res.found) {
                    showToast(`已在资源管理器中定位「${task.filename}」`, 'success', 2600);
                } else {
                    showToast(`未在默认下载目录找到「${task.filename}」，已打开下载文件夹`, 'info', 3500);
                }
            } else {
                showToast('无法调用本机资源管理器，请按 Ctrl + J 打开浏览器下载列表定位', 'warning', 3500);
            }
        },

        async openDownloadedFile(id) {
            const task = this.downloadTasks.find(t => t.id === id);
            if (!task) return;
            if (LocalCopy.enabled) {
                await this.revealDownloadedFile(id);
                return;
            }
            if (task.fileHandle) {
                try {
                    const file = await task.fileHandle.getFile();
                    const url = URL.createObjectURL(file);
                    window.open(url, '_blank');
                    setTimeout(() => URL.revokeObjectURL(url), 30000);
                    return;
                } catch (_) { }
            }
            showToast('请按 Ctrl + J 在浏览器下载列表点击「在文件夹中显示」', 'info', 3500);
        },

        showDownloadedLocation(id) {
            const task = this.downloadTasks.find(t => t.id === id);
            if (!task) return;
            const modal = document.getElementById('downloadLocationModal');
            const nameEl = document.getElementById('locationFileName');
            const detailBox = document.getElementById('locationDetailBox');
            const tipBox = document.getElementById('locationTipBox');
            const openBtn = document.getElementById('locationOpenFileBtn');

            if (nameEl) nameEl.textContent = task.filename;
            const isCustom = task.savedLocation && task.savedLocation !== '浏览器默认下载目录';
            const isMobile = /Android|iPhone|iPad|iPod|Mobile/i.test(navigator.userAgent || '');

            if (detailBox) {
                detailBox.innerHTML = `
                    <p style="margin-bottom:6px;"><strong>保存目标：</strong>${isCustom ? `本地文件夹 [${escapeHtml(task.savedLocation)}]` : '系统默认「下载」文件夹 (Downloads)'}</p>
                    <p style="margin-bottom:6px;"><strong>文件大小：</strong>${formatBytes(task.receivedBytes || task.totalBytes || 0)}</p>
                    <p><strong>状态说明：</strong>${isCustom ? '文件已直接写入本地指定目录' : '服务端已发送完毕（以浏览器下载列表为准）'}</p>
                `;
            }

            if (tipBox) {
                if (isCustom) {
                    tipBox.innerHTML = `💡 <strong>直达提示：</strong>该文件已直接流式存入您的专属本地目录 <code>${escapeHtml(task.savedLocation)}</code>，在文件资源管理器中打开该文件夹即可查看。`;
                } else if (LocalCopy.enabled) {
                    tipBox.innerHTML = `💡 <strong>本机直达：</strong>点击下方 <strong>「打开所在位置」</strong> 即可调用 Windows 资源管理器并自动高亮选中该文件（如您修改了保存目录，可按 <code>Ctrl + J</code> 定位）。`;
                } else if (isMobile) {
                    tipBox.innerHTML = `💡 <strong>手机查看位置：</strong>受浏览器安全限制，网页无法直接唤起系统文件管理器。请前往手机 <strong>「文件管理 → 下载 / Download」</strong> 目录或浏览器下载列表中查看。`;
                } else {
                    tipBox.innerHTML = `💡 <strong>电脑查看位置：</strong>受浏览器安全限制，网页无法直接打开其他电脑的文件管理器。请按 <code>Ctrl + J</code>（Mac 上 <code>Cmd + Option + L</code>）打开浏览器“下载内容”后点击 <strong>「在文件夹中显示」</strong>。`;
                }
            }

            if (openBtn) {
                if (LocalCopy.enabled) {
                    openBtn.style.display = '';
                    openBtn.textContent = '📂 打开所在位置';
                    openBtn.onclick = () => {
                        modal.classList.remove('active');
                        this.revealDownloadedFile(id);
                    };
                } else if (task.fileHandle) {
                    openBtn.style.display = '';
                    openBtn.textContent = '📂 浏览器中打开';
                    openBtn.onclick = () => {
                        modal.classList.remove('active');
                        this.openDownloadedFile(id);
                    };
                } else {
                    openBtn.style.display = 'none';
                    openBtn.onclick = null;
                }
            }

            if (modal) modal.classList.add('active');
        },

        getStatusText(status) {
            const map = {
                verifying: '校验查重中',
                'browser-downloading': '浏览器下载中',
                handedoff: '已交给浏览器',
                'awaiting-save': '等待选择保存位置',
                choosing: '正在选择位置',
                resetting: '正在重新准备',
                pending: '排队中',
                running: '传输中',
                paused: '已暂停',
                interrupted: '已中断 · 待续传',
                completed: '已完成',
                error: '传输失败',
                pausing: '正在暂停',
                finishing: '正在保存',
                cancelling: '正在取消'
            };
            return map[status] || status;
        },

        pauseTask(type, id) {
            if (type === 'up') {
                const t = this.uploadTasks.find(x => x.id === id);
                if (t) t.pause();
            } else {
                const t = this.downloadTasks.find(x => x.id === id);
                if (t) t.pause();
            }
        },

        resumeTask(type, id) {
            this.suspended = false;
            if (type === 'up') {
                const t = this.uploadTasks.find(x => x.id === id);
                if (t) t.resume();
            } else {
                const t = this.downloadTasks.find(x => x.id === id);
                if (t) t.resume();
            }
        },

        cancelTask(type, id) {
            if (type === 'up') {
                const t = this.uploadTasks.find(x => x.id === id);
                if (t) t.cancel();
            } else {
                const t = this.downloadTasks.find(x => x.id === id);
                if (t) t.cancel();
            }
        },

        openDrawer(tab = 'upload') {
            document.getElementById('transferDrawer').classList.add('active');
            this.saveDrawerState(true, tab);
            this.onTaskUpdated();
            if (tab === 'download') {
                document.getElementById('tabDownloadBtn').click();
            } else {
                document.getElementById('tabUploadBtn').click();
            }
        },

        closeDrawer() {
            document.getElementById('transferDrawer').classList.remove('active');
            this.saveDrawerState(false);
        }
    };
    window.TransferManager = TransferManager;

    // ==========================================================================
    // 5. 目录加载与渲染系统 (Directory Loader & Views)
    // ==========================================================================
    let directoryController = null;
    let directoryLoading = false;
    let directoryGeneration = 0;
    let directoryPage = 0;
    const DIRECTORY_PAGE_SIZE = 200;
    let previewController = null;
    let previewGallery = [];
    let previewIndex = -1;
    let previewTouchStartX = 0;
    let previewTouchStartY = 0;
    let searchDebounceTimer = null;

    function getAssetsBaseUrlGlobal() {
        if (window.DUFS_ASSETS_PREFIX && !window.DUFS_ASSETS_PREFIX.includes('__ASSETS_PREFIX__')) {
            return window.DUFS_ASSETS_PREFIX;
        }
        const scripts = document.querySelectorAll('script[src*="app.js"]');
        for (const s of scripts) {
            const src = s.getAttribute('src') || s.src;
            if (src && src.includes('app.js')) {
                const idx = src.lastIndexOf('/');
                if (idx !== -1) return src.substring(0, idx + 1);
            }
        }
        return '/';
    }

    function filterVisibleItems(rawItems, dirPath) {
        if (!Array.isArray(rawItems)) return [];
        const cleanDir = normalizePath(dirPath);
        if (cleanDir === '/') {
            const cbEntry = rawItems.find(it => it && it.name === CLIPBOARD_FILE);
            SharedClipboard.observeMtime(cbEntry ? (cbEntry.mtime || 0) : 0);
        }
        return rawItems.filter(it => !isHiddenSystemFile(it, cleanDir));
    }

    function setSearchMode(mode, triggerReload = true) {
        const nextMode = mode === 'global' ? 'global' : 'current';
        state.searchMode = nextMode;
        const btnCurrent = document.getElementById('searchModeCurrent');
        const btnGlobal = document.getElementById('searchModeGlobal');
        const searchInput = document.getElementById('searchInput');
        if (btnCurrent) btnCurrent.classList.toggle('active', nextMode === 'current');
        if (btnGlobal) btnGlobal.classList.toggle('active', nextMode === 'global');
        if (searchInput) {
            searchInput.placeholder = nextMode === 'global' ? '递归搜索全部子目录...' : '在当前目录过滤文件...';
        }
        if (triggerReload) {
            const kw = searchInput ? searchInput.value.trim() : '';
            state.searchQuery = kw;
            if (nextMode === 'global' && kw) {
                loadDirectory(state.currentPath, false, { searchQuery: kw });
            } else {
                loadDirectory(state.currentPath, false, { searchQuery: '' });
            }
        }
    }

    async function loadDirectory(targetPath, pushState = true, options = {}) {
        const generation = ++directoryGeneration;
        directoryLoading = true;
        if (directoryController) directoryController.abort();
        const controller = directoryController = new AbortController();
        const timeout = setTimeout(() => controller.abort(), 15000);
        const cleanPath = normalizePath(targetPath);
        const searchQuery = typeof options.searchQuery === 'string'
            ? options.searchQuery.trim()
            : (state.searchMode === 'global' ? (state.searchQuery || '') : '');
        state.selectedPaths.clear();
        updateBatchDock();

        try {
            const queryUrl = buildDirJsonUrl(cleanPath, searchQuery);
            const response = await fetch(queryUrl, {
                signal: controller.signal,
                cache: 'no-store',
                headers: {
                    'Cache-Control': 'no-cache, no-store, must-revalidate',
                    'Pragma': 'no-cache'
                }
            });
            if (!response.ok) {
                throw new Error(`加载目录失败 (HTTP ${response.status})`);
            }
            const data = await response.json();
            if (generation !== directoryGeneration) return;
            directoryPage = 0;

            state.currentPath = cleanPath;
            state.uriPrefix = data.uri_prefix || '/';
            state.allowUpload = data.allow_upload !== false;
            state.allowDelete = data.allow_delete !== false;
            state.allowSearch = data.allow_search !== false;
            state.allowArchive = data.allow_archive !== false;
            state.items = searchQuery
                ? (data.paths || []).filter(it => !isHiddenSystemFile(it, cleanPath))
                : filterVisibleItems(data.paths || [], cleanPath);

            if (pushState) {
                history.pushState({ path: cleanPath }, '', encodePathSegments(cleanPath) || '/');
            }

            renderBreadcrumbs();
            applyFilterAndSort();
        } catch (err) {
            if (err.name === 'AbortError' && generation !== directoryGeneration) return;
            if (generation === directoryGeneration) showToast(err.name === 'AbortError' ? '目录加载超时，请刷新重试' : err.message, 'error');
        } finally {
            clearTimeout(timeout);
            if (generation === directoryGeneration) directoryLoading = false;
        }
    }

    function renderBreadcrumbs() {
        const container = document.getElementById('breadcrumbs');
        container.innerHTML = '';

        const parts = state.currentPath.split('/').filter(Boolean);
        let accumulated = '';

        // 根目录
        const rootItem = document.createElement('span');
        rootItem.className = 'crumb-item' + (parts.length === 0 ? ' current' : '');
        rootItem.innerText = '根目录';
        rootItem.onclick = () => {
            if (state.searchMode === 'global' && state.searchQuery) {
                const input = document.getElementById('searchInput');
                if (input) input.value = '';
                const clr = document.getElementById('clearSearchBtn');
                if (clr) clr.style.display = 'none';
                state.searchQuery = '';
            }
            loadDirectory('/');
        };
        container.appendChild(rootItem);

        for (let i = 0; i < parts.length; i++) {
            accumulated += '/' + parts[i];
            const sep = document.createElement('span');
            sep.className = 'crumb-separator';
            sep.innerText = '/';
            container.appendChild(sep);

            const item = document.createElement('span');
            const isLast = (i === parts.length - 1);
            item.className = 'crumb-item' + (isLast ? ' current' : '');
            item.innerText = parts[i];
            if (!isLast) {
                const target = accumulated;
                item.onclick = () => loadDirectory(target);
            }
            container.appendChild(item);
        }

        // 上一级按钮显隐
        document.getElementById('upDirBtn').style.display = (state.currentPath === '/' ? 'none' : 'inline-flex');
    }

    function updateTableHeaderSort() {
        const [field, direction] = (state.sortBy || 'name-asc').split('-');
        document.querySelectorAll('.file-table th.sortable').forEach(th => {
            const sortKey = th.getAttribute('data-sort');
            const baseLabel = th.getAttribute('data-label') || th.textContent.replace(/[↑↓\s]/g, '');
            if (!th.getAttribute('data-label')) th.setAttribute('data-label', baseLabel);
            if (sortKey === field) {
                th.classList.add('active-sort');
                th.innerHTML = `${baseLabel} <span class="sort-indicator">${direction === 'asc' ? '↑' : '↓'}</span>`;
            } else {
                th.classList.remove('active-sort');
                th.innerHTML = baseLabel;
            }
        });
        const sortSelect = document.getElementById('sortSelect');
        if (sortSelect && sortSelect.value !== state.sortBy) {
            sortSelect.value = state.sortBy;
        }
    }

    function applyFilterAndSort() {
        const keyword = document.getElementById('searchInput').value.trim().toLowerCase();
        let items = [...state.items];

        if (state.searchMode !== 'global' && keyword) {
            items = items.filter(it => it.name.toLowerCase().includes(keyword));
        }

        const [field, direction] = state.sortBy.split('-');
        items.sort((a, b) => {
            // 目录始终优先置顶
            const aIsDir = (a.path_type === 'Dir' || a.path_type === 'SymlinkDir');
            const bIsDir = (b.path_type === 'Dir' || b.path_type === 'SymlinkDir');
            if (aIsDir && !bIsDir) return -1;
            if (!aIsDir && bIsDir) return 1;

            let valA = a[field];
            let valB = b[field];

            if (field === 'name') {
                return direction === 'asc'
                    ? String(valA).localeCompare(String(valB))
                    : String(valB).localeCompare(String(valA));
            }
            valA = valA || 0;
            valB = valB || 0;
            return direction === 'asc' ? valA - valB : valB - valA;
        });

        directoryPage = 0;
        state.lastSelectedIndex = -1;
        state.filteredItems = items;
        updateTableHeaderSort();
        renderMainView();
        updateDirStats();
    }

    function updateDirStats() {
        let dirCount = 0;
        let fileCount = 0;
        let totalBytes = 0;
        for (const it of state.items) {
            if (it.path_type === 'Dir' || it.path_type === 'SymlinkDir') {
                dirCount++;
            } else {
                fileCount++;
                totalBytes += (it.size || 0);
            }
        }
        const prefix = (state.searchMode === 'global' && state.searchQuery) ? '全局命中: ' : '';
        document.getElementById('statText').innerText = `${prefix}${dirCount} 个文件夹, ${fileCount} 个文件 (共 ${formatBytes(totalBytes)})`;
        const mobileStats = document.getElementById('mobileDirStats');
        if (mobileStats) {
            mobileStats.innerText = (state.searchMode === 'global' && state.searchQuery)
                ? `命中 ${dirCount + fileCount} 项`
                : `${dirCount}目录·${fileCount}文件·${formatBytes(totalBytes)}`;
        }
    }

    window.changeDirectoryPage = function (delta) {
        directoryPage = Math.max(0, Math.min(Math.ceil(state.filteredItems.length / DIRECTORY_PAGE_SIZE) - 1, directoryPage + delta));
        renderMainView();
    };

    function renderMainView() {
        let pager = document.getElementById('directoryPager');
        if (!pager) {
            pager = document.createElement('div');
            pager.id = 'directoryPager';
            document.getElementById('listViewContainer').parentNode.appendChild(pager);
        }
        pager.innerHTML = state.filteredItems.length > DIRECTORY_PAGE_SIZE ?
            `<div class="task-meta-row"><button onclick="changeDirectoryPage(-1)" ${directoryPage === 0 ? 'disabled' : ''}>上一页</button>
            <span>第 ${directoryPage + 1} / ${Math.ceil(state.filteredItems.length / DIRECTORY_PAGE_SIZE)} 页 · ${state.filteredItems.length} 项</span>
            <button onclick="changeDirectoryPage(1)" ${(directoryPage + 1) * DIRECTORY_PAGE_SIZE >= state.filteredItems.length ? 'disabled' : ''}>下一页</button></div>` : '';
        const listContainer = document.getElementById('listViewContainer');
        const gridContainer = document.getElementById('gridViewContainer');
        const emptyState = document.getElementById('emptyState');

        if (state.filteredItems.length === 0) {
            listContainer.style.display = 'none';
            gridContainer.style.display = 'none';
            emptyState.style.display = 'block';
            return;
        }

        emptyState.style.display = 'none';
        if (state.viewMode === 'list') {
            listContainer.style.display = 'block';
            gridContainer.style.display = 'none';
            renderListView();
        } else {
            listContainer.style.display = 'none';
            gridContainer.style.display = 'block';
            renderGridView();
        }
    }

    function renderListView() {
        const tbody = document.getElementById('fileTableBody');
        const isGlobalSearch = state.searchMode === 'global' && Boolean(state.searchQuery);
        tbody.innerHTML = state.filteredItems.slice(directoryPage * DIRECTORY_PAGE_SIZE, (directoryPage + 1) * DIRECTORY_PAGE_SIZE).map((item, pageIndex) => {
            const idx = directoryPage * DIRECTORY_PAGE_SIZE + pageIndex;
            const isDir = (item.path_type === 'Dir' || item.path_type === 'SymlinkDir');
            const isSelected = state.selectedPaths.has(item.name);
            const sizeStr = isDir ? '-' : formatBytes(item.size);
            const mtimeStr = formatTime(item.mtime);
            const shortTime = mtimeStr && mtimeStr !== '-' ? mtimeStr.slice(5) : '';
            const mobileMeta = isDir
                ? `文件夹${shortTime ? ' · ' + shortTime : ''}`
                : `${sizeStr}${shortTime ? ' · ' + shortTime : ''}`;
            const icon = getFileIcon(item);
            const parts = isGlobalSearch ? splitRelativeDir(item.name) : { dir: '', base: item.name };

            return `
            <tr class="file-row ${isSelected ? 'selected' : ''}" data-name="${escapeHtml(item.name)}" data-index="${idx}" data-is-dir="${isDir}" data-size="${item.size || 0}">
                <td class="col-checkbox">
                    <input type="checkbox" class="row-checkbox" ${isSelected ? 'checked' : ''} aria-label="选择 ${escapeHtml(parts.base)}">
                </td>
                <td class="col-name" data-action="open">
                    <div class="name-cell">
                        <span class="file-icon">${icon}</span>
                        <div class="file-name-wrap">
                            <span class="file-name-text">${escapeHtml(parts.base)}</span>
                            ${parts.dir ? `<span class="file-subpath-badge">📁 ${escapeHtml(parts.dir)}</span>` : ''}
                            <span class="mobile-file-meta">${escapeHtml(mobileMeta)}</span>
                        </div>
                    </div>
                </td>
                <td class="col-size">${sizeStr}</td>
                <td class="col-mtime">${mtimeStr}</td>
                <td class="col-actions">
                    <div class="desktop-actions">
                        ${parts.dir ? `<button class="row-action-btn" data-action="locate" title="打开所在目录">↗<span class="btn-label"> 定位</span></button>` : ''}
                        ${!isDir ? `<button class="row-action-btn" data-action="download" title="加入传输任务中心下载">⬇<span class="btn-label"> 下载</span></button>` : ''}
                        ${isDir ? `<button class="row-action-btn" data-action="zip" title="打包 Zip 下载">📦<span class="btn-label"> 打包</span></button>` : ''}
                        <button class="row-action-btn" data-action="rename" title="重命名">✏️</button>
                        <button class="row-action-btn delete" data-action="delete" title="删除">🗑️</button>
                    </div>
                    <div class="mobile-actions">
                        ${!isDir ? `<button type="button" class="mobile-act-btn" data-action="download" title="下载">⬇</button>` : `<button type="button" class="mobile-act-btn" data-action="zip" title="打包下载">📦</button>`}
                        <button type="button" class="mobile-act-btn" data-action="more" title="更多操作">⋯</button>
                    </div>
                </td>
            </tr>`;
        }).join('');
    }

    function renderGridView() {
        const container = document.getElementById('gridItemsContainer');
        const isGlobalSearch = state.searchMode === 'global' && Boolean(state.searchQuery);
        container.innerHTML = state.filteredItems.slice(directoryPage * DIRECTORY_PAGE_SIZE, (directoryPage + 1) * DIRECTORY_PAGE_SIZE).map((item, pageIndex) => {
            const idx = directoryPage * DIRECTORY_PAGE_SIZE + pageIndex;
            const isDir = (item.path_type === 'Dir' || item.path_type === 'SymlinkDir');
            const isSelected = state.selectedPaths.has(item.name);
            const sizeStr = isDir ? '文件夹' : formatBytes(item.size);
            const icon = getFileIcon(item);
            const isImg = isImageFile(item.name);
            const itemUrl = buildItemUrl(item.name);
            const parts = isGlobalSearch ? splitRelativeDir(item.name) : { dir: '', base: item.name };

            return `
            <div class="grid-card ${isSelected ? 'selected' : ''}" data-name="${escapeHtml(item.name)}" data-index="${idx}" data-is-dir="${isDir}" data-size="${item.size || 0}">
                <input type="checkbox" class="grid-checkbox" ${isSelected ? 'checked' : ''} aria-label="选择 ${escapeHtml(parts.base)}">
                ${!isDir ? `<button type="button" class="grid-dl-btn" data-action="download" title="下载">⬇</button>` : ''}
                <div class="grid-thumb-box" data-action="open">
                    ${isImg
                    ? `<img class="grid-thumb-img" src="${itemUrl}" alt="" loading="lazy">`
                    : `<span class="grid-icon">${icon}</span>`
                }
                </div>
                <div class="grid-name" data-action="open" title="${escapeHtml(item.name)}">${escapeHtml(parts.base)}</div>
                ${parts.dir ? `<div class="grid-subpath" title="${escapeHtml(parts.dir)}">📁 ${escapeHtml(parts.dir)}</div>` : ''}
                <div class="grid-meta">${sizeStr}</div>
            </div>`;
        }).join('');
    }

    // ==========================================================================
    // 6. 交互响应 (Item Clicks, Previews & Multi-Select)
    // ==========================================================================
    window.handleItemClick = function (name, isDir) {
        if (isDir) {
            const nextPath = joinLogicalPath(state.currentPath, name);
            if (state.searchMode === 'global' && state.searchQuery) {
                state.searchQuery = '';
                const input = document.getElementById('searchInput');
                if (input) input.value = '';
                const clr = document.getElementById('clearSearchBtn');
                if (clr) clr.style.display = 'none';
                setSearchMode('current', false);
            }
            loadDirectory(nextPath);
        } else {
            openPreview(name);
        }
    };

    window.handleRowSelect = function (name, index, e) {
        if (e.shiftKey && state.lastSelectedIndex !== -1) {
            // Shift 范围连选
            const start = Math.min(state.lastSelectedIndex, index);
            const end = Math.max(state.lastSelectedIndex, index);
            for (let i = start; i <= end; i++) {
                state.selectedPaths.add(state.filteredItems[i].name);
            }
        } else {
            if (state.selectedPaths.has(name)) {
                state.selectedPaths.delete(name);
            } else {
                state.selectedPaths.add(name);
            }
        }
        state.lastSelectedIndex = index;
        renderMainView();
        updateBatchDock();
    };

    function updateBatchDock() {
        const dock = document.getElementById('batchDock');
        const count = state.selectedPaths.size;
        document.body.classList.toggle('has-batch-dock', count > 0);
        if (count > 0) {
            dock.classList.add('active');
            document.getElementById('batchSelectedCount').innerText = `已选 ${count} 项`;
            let totalBytes = 0;
            const itemByName = new Map(state.items.map(item => [item.name, item]));
            for (const name of state.selectedPaths) {
                const item = itemByName.get(name);
                if (item && item.size) totalBytes += item.size;
            }
            document.getElementById('batchSelectedSize').innerText = `(${formatBytes(totalBytes)})`;
        } else {
            dock.classList.remove('active');
        }

        // 同步全选 Checkbox 状态
        const selectAllCb = document.getElementById('selectAllCheckbox');
        selectAllCb.checked = (state.filteredItems.length > 0 && state.selectedPaths.size === state.filteredItems.length);
    }

    /**
     * @brief 移动端文件更多操作底部菜单（避免小屏误触删除）
     */
    function openItemActionSheet(name) {
        const sheet = document.getElementById('itemActionSheet');
        const iconEl = document.getElementById('itemSheetIcon');
        const nameEl = document.getElementById('itemSheetName');
        const subEl = document.getElementById('itemSheetSub');
        const listEl = document.getElementById('itemSheetList');
        const closeBtn = document.getElementById('itemSheetClose');
        const cancelBtn = document.getElementById('itemSheetCancelBtn');
        if (!sheet || !listEl) return;

        const item = state.items.find(it => it.name === name);
        const isDir = item ? (item.path_type === 'Dir' || item.path_type === 'SymlinkDir') : false;
        const size = item ? (item.size || 0) : 0;
        const mtimeStr = item ? formatTime(item.mtime) : '';
        const { dir, base } = splitRelativeDir(name);

        if (iconEl) iconEl.textContent = item ? getFileIcon(item) : (isDir ? '📁' : '📄');
        if (nameEl) nameEl.textContent = base;
        if (subEl) {
            subEl.textContent = isDir
                ? `文件夹${mtimeStr && mtimeStr !== '-' ? ' · ' + mtimeStr : ''}`
                : `${formatBytes(size)}${mtimeStr && mtimeStr !== '-' ? ' · ' + mtimeStr : ''}`;
        }

        const close = () => sheet.classList.remove('active');
        if (closeBtn) closeBtn.onclick = close;
        if (cancelBtn) cancelBtn.onclick = close;
        sheet.onclick = (e) => { if (e.target === sheet) close(); };

        const actions = [];
        actions.push({ label: isDir ? '📂 打开文件夹' : '👁️ 在线预览', run: () => window.handleItemClick(name, isDir) });
        if (dir) {
            actions.push({
                label: '↗ 定位所在目录',
                run: () => {
                    const destDir = joinLogicalPath(state.currentPath, dir);
                    state.searchQuery = '';
                    const input = document.getElementById('searchInput');
                    if (input) input.value = '';
                    const clr = document.getElementById('clearSearchBtn');
                    if (clr) clr.style.display = 'none';
                    setSearchMode('current', false);
                    loadDirectory(destDir);
                }
            });
        }
        if (isDir) {
            actions.push({ label: '📦 打包 Zip 下载', run: () => window.triggerZipDownload(name) });
        } else {
            actions.push({ label: '⬇ 下载文件', run: () => window.triggerDownload(name, size) });
        }
        actions.push({ label: '✏️ 重命名', run: () => window.triggerRename(name) });
        actions.push({ label: '🗑️ 删除', danger: true, run: () => window.triggerDelete(name) });

        listEl.innerHTML = '';
        for (const act of actions) {
            const btn = document.createElement('button');
            btn.type = 'button';
            btn.className = 'item-sheet-btn' + (act.danger ? ' danger' : '');
            btn.textContent = act.label;
            btn.onclick = () => {
                close();
                act.run();
            };
            listEl.appendChild(btn);
        }

        sheet.classList.add('active');
    }

    /**
     * @brief 列表与网格视图事件委托控制器，消灭行内内联事件与单引号语法注入
     */
    function setupFileViewDelegation() {
        const listBody = document.getElementById('fileTableBody');
        const gridContainer = document.getElementById('gridItemsContainer');

        const handleAction = (target, event) => {
            const row = target.closest('[data-name]');
            if (!row) return;
            const name = row.dataset.name;
            const isDir = row.dataset.isDir === 'true';
            const size = Number(row.dataset.size) || 0;
            const actionBtn = target.closest('[data-action]');
            const action = actionBtn ? actionBtn.dataset.action : null;

            if (action === 'more') {
                event.stopPropagation();
                openItemActionSheet(name);
            } else if (action === 'download') {
                event.stopPropagation();
                window.triggerDownload(name, size);
            } else if (action === 'locate') {
                event.stopPropagation();
                const { dir } = splitRelativeDir(name);
                const destDir = joinLogicalPath(state.currentPath, dir);
                state.searchQuery = '';
                const input = document.getElementById('searchInput');
                if (input) input.value = '';
                const clr = document.getElementById('clearSearchBtn');
                if (clr) clr.style.display = 'none';
                setSearchMode('current', false);
                loadDirectory(destDir);
            } else if (action === 'zip') {
                event.stopPropagation();
                window.triggerZipDownload(name);
            } else if (action === 'rename') {
                event.stopPropagation();
                window.triggerRename(name);
            } else if (action === 'delete') {
                event.stopPropagation();
                window.triggerDelete(name);
            } else if (action === 'open') {
                window.handleItemClick(name, isDir);
            }
        };

        if (listBody) {
            listBody.addEventListener('click', (e) => {
                if (e.target.closest('.row-checkbox') || e.target.closest('.col-checkbox')) return;
                handleAction(e.target, e);
            });
            listBody.addEventListener('change', (e) => {
                const checkbox = e.target.closest('.row-checkbox');
                if (!checkbox) return;
                const row = checkbox.closest('[data-name]');
                if (!row) return;
                window.handleRowSelect(row.dataset.name, Number(row.dataset.index), e);
            });
        }

        if (gridContainer) {
            gridContainer.addEventListener('click', (e) => {
                if (e.target.closest('.grid-checkbox')) return;
                const dlBtn = e.target.closest('[data-action="download"]');
                if (dlBtn) {
                    handleAction(dlBtn, e);
                    return;
                }
                const card = e.target.closest('[data-name]');
                if (!card) return;
                const isDir = card.dataset.isDir === 'true';
                window.handleItemClick(card.dataset.name, isDir);
            });
            gridContainer.addEventListener('change', (e) => {
                const checkbox = e.target.closest('.grid-checkbox');
                if (!checkbox) return;
                const card = checkbox.closest('[data-name]');
                if (!card) return;
                window.handleRowSelect(card.dataset.name, Number(card.dataset.index), e);
            });
        }
    }

    // ==========================================================================
    // 7. 多媒体画廊与代码在线预览 (Lightbox / Preview)
    // ==========================================================================
    function closePreview() {
        if (previewController) previewController.abort();
        previewController = null;
        previewGallery = [];
        previewIndex = -1;
        const modal = document.getElementById('previewModal');
        const body = document.getElementById('previewBody');
        const openNewBtn = document.getElementById('previewOpenNewBtn');
        const counter = document.getElementById('previewCounter');
        const prevBtn = document.getElementById('previewPrevBtn');
        const nextBtn = document.getElementById('previewNextBtn');
        if (modal) modal.classList.remove('active');
        if (body) body.innerHTML = '';
        if (openNewBtn) openNewBtn.style.display = 'none';
        if (counter) counter.style.display = 'none';
        if (prevBtn) prevBtn.style.display = 'none';
        if (nextBtn) nextBtn.style.display = 'none';
    }

    function navigatePreview(delta) {
        if (!previewGallery.length || previewIndex < 0) return;
        const nextIdx = previewIndex + delta;
        if (nextIdx < 0 || nextIdx >= previewGallery.length) return;
        openPreview(previewGallery[nextIdx].name, true);
    }

    async function openPreview(filename, keepGallery = false) {
        if (previewController) previewController.abort();
        const controller = previewController = new AbortController();
        const modal = document.getElementById('previewModal');
        const title = document.getElementById('previewTitle');
        const body = document.getElementById('previewBody');
        const dlBtn = document.getElementById('previewDownloadBtn');
        const openNewBtn = document.getElementById('previewOpenNewBtn');
        const counter = document.getElementById('previewCounter');
        const prevBtn = document.getElementById('previewPrevBtn');
        const nextBtn = document.getElementById('previewNextBtn');

        if (!keepGallery || previewGallery.length === 0) {
            previewGallery = state.filteredItems.filter(it => it.path_type !== 'Dir' && it.path_type !== 'SymlinkDir');
        }
        previewIndex = previewGallery.findIndex(it => it.name === filename);

        const item = state.items.find(it => it.name === filename) || previewGallery[previewIndex] || null;
        const itemSize = item ? item.size : undefined;
        const { base: displayName } = splitRelativeDir(filename);
        const fileUrl = buildItemUrl(filename);

        title.innerText = displayName;
        title.title = filename;
        body.innerHTML = '<div style="color:var(--text-muted);font-size:14px;">正在加载预览...</div>';
        modal.classList.add('active');

        const hasMulti = previewGallery.length > 1 && previewIndex >= 0;
        if (counter) {
            counter.style.display = hasMulti ? 'inline-block' : 'none';
            counter.innerText = hasMulti ? `${previewIndex + 1} / ${previewGallery.length}` : '';
        }
        if (prevBtn) {
            prevBtn.style.display = hasMulti ? 'flex' : 'none';
            prevBtn.disabled = previewIndex <= 0;
        }
        if (nextBtn) {
            nextBtn.style.display = hasMulti ? 'flex' : 'none';
            nextBtn.disabled = previewIndex >= previewGallery.length - 1;
        }

        if (openNewBtn) {
            openNewBtn.style.display = isPdfFile(filename) || isImageFile(filename) ? 'inline-flex' : 'none';
            openNewBtn.onclick = () => window.open(fileUrl, '_blank', 'noopener');
        }

        dlBtn.onclick = () => {
            window.triggerDownload(filename, itemSize);
        };

        if (isImageFile(filename)) {
            body.innerHTML = `<img class="preview-img" src="${fileUrl}" alt="${escapeHtml(displayName)}">`;
        } else if (isVideoFile(filename)) {
            body.innerHTML = `<video class="preview-media" src="${fileUrl}" controls autoplay playsinline></video>`;
        } else if (isAudioFile(filename)) {
            body.innerHTML = `<audio class="preview-media" src="${fileUrl}" controls autoplay style="width:100%;max-width:500px;"></audio>`;
        } else if (isPdfFile(filename)) {
            body.innerHTML = `<iframe class="preview-pdf" src="${fileUrl}" title="${escapeHtml(displayName)}"></iframe>`;
        } else if (isTextFile(filename)) {
            try {
                // 即使服务器忽略 Range，也只消费前 1 MiB，随后主动取消响应体。
                const limit = 1024 * 1024;
                const timeout = setTimeout(() => controller.abort(), 15000);
                let text = '';
                try {
                    const res = await fetch(fileUrl, { headers: { Range: `bytes=0-${limit - 1}` }, signal: controller.signal });
                    if (!res.ok) throw new Error(`HTTP ${res.status}`);
                    const reader = res.body.getReader();
                    const decoder = new TextDecoder();
                    let received = 0;
                    try {
                        while (received < limit) {
                            const { done, value } = await reader.read();
                            if (done) break;
                            const part = value.subarray(0, limit - received);
                            text += decoder.decode(part, { stream: true });
                            received += part.length;
                        }
                        text += decoder.decode();
                        if (received === limit) text += '\n\n（预览最多显示前 1 MiB，完整内容请下载）';
                    } finally { await reader.cancel(); }
                } finally { clearTimeout(timeout); }
                if (controller !== previewController || controller.signal.aborted) return;
                body.innerHTML = `<pre class="preview-text-box"><code>${escapeHtml(text)}</code></pre>`;
            } catch (err) {
                if (controller !== previewController || controller.signal.aborted) return;
                body.innerHTML = `<div style="color:var(--danger)">加载文件内容失败: ${escapeHtml(err.message)}</div>`;
            }
        } else {
            body.innerHTML = `
                <div style="text-align:center;padding:40px;">
                    <div style="font-size:48px;margin-bottom:12px;">📄</div>
                    <p style="color:var(--text-secondary);font-size:14px;margin-bottom:16px;">该文件格式不支持在线预览，请直接下载后查看。</p>
                    <button class="btn btn-primary" id="previewFallbackDownloadBtn" type="button">下载此文件</button>
                </div>
            `;
            const fbBtn = document.getElementById('previewFallbackDownloadBtn');
            if (fbBtn) fbBtn.onclick = () => window.triggerDownload(filename, itemSize);
        }
    }

    // ==========================================================================
    // 8. 核心 CRUD 操作 (Download, Zip, Mkdir, Delete, Move)
    // ==========================================================================
    window.triggerDownload = function (filename, size) {
        const fileUrl = buildItemUrl(filename);
        const { base } = splitRelativeDir(filename);
        const task = TransferManager.addDownloadFile(base, fileUrl, size);
        if (task.status === 'awaiting-save') task.chooseLocation();
    };

    window.triggerZipDownload = function (dirname) {
        const targetUrl = buildItemUrl(dirname) + '/?zip';
        window.open(targetUrl, '_blank');
    };

    window.triggerRename = function (oldName) {
        const { dir, base } = splitRelativeDir(oldName);
        openPromptModal('重命名', base, async (newBase) => {
            if (!newBase || newBase === base) return;
            if (newBase.includes('/') || newBase.includes('\\') || newBase === '..' || newBase === '.') {
                showToast('名称不能包含斜杠或相对路径符号', 'error');
                return;
            }
            const newName = dir ? `${dir}/${newBase}` : newBase;
            const srcUrl = buildItemUrl(oldName);
            const dstUrl = buildItemUrl(newName);

            try {
                const res = await fetch(srcUrl, {
                    method: 'MOVE',
                    headers: { 'Destination': dstUrl }
                });
                if (!res.ok) throw new Error(`重命名失败 (HTTP ${res.status})`);
                showToast(`已成功重命名为: ${newBase}`, 'success');
                loadDirectory(state.currentPath, false);
            } catch (err) {
                showToast(err.message, 'error');
            }
        });
    };

    window.triggerDelete = function (name) {
        const { base } = splitRelativeDir(name);
        openConfirmModal('确认删除', `确定要彻底删除 "${base}" 吗？此操作无法撤销。`, async () => {
            const targetUrl = buildItemUrl(name);
            try {
                const res = await fetch(targetUrl, { method: 'DELETE' });
                if (!res.ok) throw new Error(`删除失败 (HTTP ${res.status})`);
                showToast(`已删除: ${base}`, 'success');
                loadDirectory(state.currentPath, false);
            } catch (err) {
                showToast(err.message, 'error');
            }
        });
    };

    // 弹窗辅助
    function openPromptModal(title, defaultValue, onConfirm) {
        const modal = document.getElementById('promptModal');
        const titleEl = document.getElementById('promptTitle');
        const input = document.getElementById('promptInput');
        const okBtn = document.getElementById('promptConfirmBtn');

        titleEl.innerText = title;
        input.value = defaultValue || '';
        modal.classList.add('active');
        input.focus();

        const close = () => modal.classList.remove('active');
        document.getElementById('promptClose').onclick = close;
        document.getElementById('promptCancelBtn').onclick = close;

        okBtn.onclick = () => {
            close();
            onConfirm(input.value.trim());
        };
    }

    function openConfirmModal(title, message, onConfirm) {
        const modal = document.getElementById('confirmModal');
        document.getElementById('confirmTitle').innerText = title;
        document.getElementById('confirmMessage').innerText = message;
        modal.classList.add('active');

        const close = () => modal.classList.remove('active');
        document.getElementById('confirmClose').onclick = close;
        document.getElementById('confirmCancelBtn').onclick = close;

        document.getElementById('confirmOkBtn').onclick = () => {
            close();
            onConfirm();
        };
    }

    // ==========================================================================
    // 9. 纯前端离线高保真矢量 SVG 二维码生成器 (真实编码，微信/相机毫秒识别)
    // ==========================================================================
    function renderSvgQrCode(text, container) {
        if (!container) return;

        let svgHtml = '';
        if (window.LanQRCode && typeof window.LanQRCode.createSvg === 'function') {
            try {
                // 严格遵循 ISO/IEC 18004 标准：4 模块纯白静区 + M 级纠错
                svgHtml = window.LanQRCode.createSvg(text, {
                    margin: 4,
                    size: 210,
                    level: 'M'
                });
            } catch (err) {
                console.error('QR code generation error:', err);
            }
        }

        if (!svgHtml) {
            svgHtml = `
                <div style="padding:20px;color:#ef4444;font-size:13px;text-align:center;">
                    二维码引擎加载异常，请在手机浏览器中直接输入下方网址访问。
                </div>
            `;
        }

        container.innerHTML = `
            <div class="qr-svg-wrap">
                ${svgHtml}
            </div>
        `;
    }

    // ==========================================================================
    // 10. 事件绑定与初始化 (Init & Event Bindings)
    // ==========================================================================
    function init() {
        // 1. 主题初始化
        document.documentElement.setAttribute('data-theme', state.theme);
        document.getElementById('themeToggleBtn').onclick = () => {
            state.theme = state.theme === 'light' ? 'dark' : 'light';
            document.documentElement.setAttribute('data-theme', state.theme);
            localStorage.setItem('lan_theme', state.theme);
        };

        // 2. 视图切换
        const listBtn = document.getElementById('listViewBtn');
        const gridBtn = document.getElementById('gridViewBtn');
        const setViewMode = (mode) => {
            state.viewMode = mode;
            localStorage.setItem('lan_view_mode', mode);
            listBtn.classList.toggle('active', mode === 'list');
            gridBtn.classList.toggle('active', mode === 'grid');
            renderMainView();
        };
        listBtn.onclick = () => setViewMode('list');
        gridBtn.onclick = () => setViewMode('grid');
        setViewMode(state.viewMode);

        // 视图行内与网格事件集中委托绑定 (免疫特殊文件名注入)
        setupFileViewDelegation();

        // 3. 排序绑定 (表头直接点击与下拉菜单双向实时联动)
        const sortSelect = document.getElementById('sortSelect');
        document.querySelectorAll('.file-table th.sortable').forEach(th => {
            th.onclick = () => {
                const sortKey = th.getAttribute('data-sort');
                const [currentField, currentDir] = (state.sortBy || 'name-asc').split('-');
                let nextDir = 'asc';
                if (sortKey === currentField) {
                    nextDir = currentDir === 'asc' ? 'desc' : 'asc';
                } else {
                    // 自然习惯：修改时间与大小默认大到小 (最新/最大置顶)，名称默认 A 到 Z
                    nextDir = (sortKey === 'mtime' || sortKey === 'size') ? 'desc' : 'asc';
                }
                state.sortBy = `${sortKey}-${nextDir}`;
                localStorage.setItem('lan_sort_by', state.sortBy);
                updateTableHeaderSort();
                applyFilterAndSort();
            };
        });

        if (sortSelect) {
            sortSelect.value = state.sortBy;
            sortSelect.onchange = () => {
                state.sortBy = sortSelect.value;
                localStorage.setItem('lan_sort_by', state.sortBy);
                updateTableHeaderSort();
                applyFilterAndSort();
            };
        }
        updateTableHeaderSort();

        // 4. 搜索框与全局递归搜索模式绑定
        const searchInput = document.getElementById('searchInput');
        const clearSearchBtn = document.getElementById('clearSearchBtn');
        const searchModeCurrent = document.getElementById('searchModeCurrent');
        const searchModeGlobal = document.getElementById('searchModeGlobal');

        if (searchModeCurrent) searchModeCurrent.onclick = () => setSearchMode('current');
        if (searchModeGlobal) searchModeGlobal.onclick = () => setSearchMode('global');

        searchInput.oninput = () => {
            const kw = searchInput.value.trim();
            state.searchQuery = kw;
            clearSearchBtn.style.display = searchInput.value ? 'block' : 'none';
            if (state.searchMode === 'global') {
                clearTimeout(searchDebounceTimer);
                searchDebounceTimer = setTimeout(() => {
                    loadDirectory(state.currentPath, false, { searchQuery: kw });
                }, 300);
            } else {
                applyFilterAndSort();
            }
        };
        clearSearchBtn.onclick = () => {
            clearTimeout(searchDebounceTimer);
            searchInput.value = '';
            state.searchQuery = '';
            clearSearchBtn.style.display = 'none';
            if (state.searchMode === 'global') {
                loadDirectory(state.currentPath, false, { searchQuery: '' });
            } else {
                applyFilterAndSort();
            }
        };

        // 5. 上一级按钮
        document.getElementById('upDirBtn').onclick = () => {
            const parts = state.currentPath.split('/').filter(Boolean);
            if (parts.length > 0) {
                parts.pop();
                loadDirectory('/' + parts.join('/'));
            }
        };

        // 6. 全选 / 取消全选
        document.getElementById('selectAllCheckbox').onchange = (e) => {
            if (e.target.checked) {
                state.filteredItems.forEach(it => state.selectedPaths.add(it.name));
            } else {
                state.selectedPaths.clear();
            }
            renderMainView();
            updateBatchDock();
        };

        // 7. 批量操作坞事件
        document.getElementById('batchCancelBtn').onclick = () => {
            state.selectedPaths.clear();
            renderMainView();
            updateBatchDock();
        };

        document.getElementById('batchDownloadBtn').onclick = () => {
            const items = new Map(state.items.map(item => [item.name, item]));
            const files = Array.from(state.selectedPaths).map(name => items.get(name))
                .filter(item => item && !['Dir', 'SymlinkDir'].includes(item.path_type))
                .map(item => ({ name: splitRelativeDir(item.name).base, url: buildItemUrl(item.name), size: item.size }));
            // 在用户点击事件中请求目录选择，保持浏览器要求的用户激活。
            TransferManager.addDownloadFiles(files);
            state.selectedPaths.clear();
            renderMainView();
            updateBatchDock();
        };

        document.getElementById('batchZipBtn').onclick = () => {
            openConfirmModal('打包整目录', '服务端仅支持打包当前整个目录（非仅选中项），确定要打包下载当前目录所有内容吗？', () => {
                const targetUrl = (encodePathSegments(state.currentPath) || '') + '/?zip';
                window.open(targetUrl, '_blank');
            });
        };

        document.getElementById('batchDeleteBtn').onclick = () => {
            const count = state.selectedPaths.size;
            openConfirmModal('批量删除', `确定要彻底删除选中的 ${count} 个项目吗？此操作无法撤销。`, async () => {
                const names = Array.from(state.selectedPaths);
                let successCount = 0;
                let failCount = 0;

                for (const name of names) {
                    const targetUrl = buildItemUrl(name);
                    try {
                        const res = await fetch(targetUrl, { method: 'DELETE' });
                        if (res.ok) {
                            successCount++;
                            state.selectedPaths.delete(name);
                        } else {
                            failCount++;
                        }
                    } catch (e) {
                        failCount++;
                    }
                }
                updateBatchDock();
                if (failCount === 0) {
                    showToast(`已成功删除全部 ${successCount} 项`, 'success');
                } else if (successCount > 0) {
                    showToast(`删除完成：成功 ${successCount} 项，失败 ${failCount} 项（已保留失败项勾选）`, 'error');
                } else {
                    showToast(`批量删除失败 (${failCount} 项未能删除，请检查写权限)`, 'error');
                }
                loadDirectory(state.currentPath, false);
            });
        };

        // 8. 核心按钮: 上传文件与上传目录
        const fileInput = document.getElementById('hiddenFileInput');
        const folderInput = document.getElementById('hiddenFolderInput');
        const zipFolderInput = document.getElementById('hiddenZipFolderInput');
        const multiFileInput = document.getElementById('hiddenFolderMultiFileInput');
        const imageInput = document.getElementById('hiddenImageInput');
        const videoInput = document.getElementById('hiddenVideoInput');
        const cameraInput = document.getElementById('hiddenCameraInput');

        // 移动端仿微信/QQ快捷媒体上传抽屉控制器
        function openMobileMediaActionSheet() {
            const sheet = document.getElementById('mobileMediaActionSheet');
            sheet.classList.add('active');
            const close = () => sheet.classList.remove('active');
            document.getElementById('mobileMediaClose').onclick = close;
            document.getElementById('mobileMediaCancelBtn').onclick = close;

            // 1. 手机相册 (直达图片多选)
            document.getElementById('mediaOptPhotos').onclick = () => {
                close();
                imageInput.click();
            };

            // 2. 手机视频 (直达视频库多选)
            document.getElementById('mediaOptVideos').onclick = () => {
                close();
                videoInput.click();
            };

            // 3. 现场拍摄 (直达后置相机)
            document.getElementById('mediaOptCamera').onclick = () => {
                close();
                cameraInput.click();
            };

            // 4. 手机存储 (通用全类型文件管理器)
            document.getElementById('mediaOptFiles').onclick = () => {
                close();
                fileInput.click();
            };
        }

        // 双端自适应绑定: 移动端弹仿微信底栏，PC端直接打开文件选择
        document.getElementById('uploadFileBtn').onclick = async () => {
            if (isMobileDevice()) {
                openMobileMediaActionSheet();
            } else if (LocalCopy.enabled) {
                try {
                    const res = await LocalCopy.selectFiles(state.currentPath);
                    if (res && (res.ok || res.cancelled)) return;
                } catch (_) { }
                fileInput.click();
            } else {
                fileInput.click();
            }
        };

        // 移动端/桌面端自适应目录上传路由
        let targetCategoryFolderName = '';
        function openMobileFolderModal() {
            const modal = document.getElementById('mobileFolderModal');
            modal.classList.add('active');
            const close = () => modal.classList.remove('active');
            document.getElementById('mobileFolderClose').onclick = close;
            document.getElementById('mobileFolderCancelBtn').onclick = close;

            // 通道 A: 多文件归入新文件夹
            document.getElementById('mobileOptMultiFile').onclick = () => {
                close();
                const defaultName = '新建文件夹_' + new Date().toISOString().slice(0, 10).replace(/-/g, '');
                openPromptModal('新建目录归类上传', defaultName, (folderName) => {
                    if (!folderName) return;
                    targetCategoryFolderName = folderName;
                    multiFileInput.click();
                });
            };

            // 通道 B: ZIP 压缩包解压上传
            document.getElementById('mobileOptZip').onclick = () => {
                close();
                zipFolderInput.click();
            };

            // 通道 C: 尝试调用系统原生目录选择器
            document.getElementById('mobileOptNative').onclick = () => {
                close();
                folderInput.click();
            };
        }

        document.getElementById('uploadFolderBtn').onclick = async () => {
            if (isMobileDevice()) {
                openMobileFolderModal();
            } else if (LocalCopy.enabled) {
                try {
                    const res = await LocalCopy.selectFolder(state.currentPath);
                    if (res && (res.ok || res.cancelled)) return;
                } catch (_) { }
                folderInput.click();
            } else {
                folderInput.click();
            }
        };

        const handleBatchUpload = (inputEl) => {
            if (inputEl.files.length > 0) {
                TransferManager.addUploadFiles(inputEl.files, state.currentPath);
                inputEl.value = '';
            }
        };

        fileInput.onchange = () => handleBatchUpload(fileInput);
        imageInput.onchange = () => handleBatchUpload(imageInput);
        videoInput.onchange = () => handleBatchUpload(videoInput);
        cameraInput.onchange = () => handleBatchUpload(cameraInput);

        folderInput.onchange = () => {
            if (folderInput.files.length > 0) {
                TransferManager.addUploadFiles(folderInput.files, state.currentPath);
                folderInput.value = '';
            }
        };

        // 移动端专用多文件归入新目录选择响应
        multiFileInput.onchange = () => {
            if (multiFileInput.files.length > 0 && targetCategoryFolderName) {
                const folderName = targetCategoryFolderName;
                targetCategoryFolderName = '';
                const fileList = Array.from(multiFileInput.files);
                fileList.forEach(f => {
                    f.relativePath = folderName + '/' + f.name;
                });
                TransferManager.addUploadFiles(fileList, state.currentPath);
                multiFileInput.value = '';
            }
        };

        // 移动端专用 ZIP 压缩包解压还原目录树
        zipFolderInput.onchange = async () => {
            if (zipFolderInput.files.length > 0) {
                const zipFile = zipFolderInput.files[0];
                zipFolderInput.value = '';
                showToast(`正在解析 ZIP: ${zipFile.name} ...`, 'info', 4000);
                try {
                    const extractedFiles = await unpackZipEntries(zipFile);
                    if (!extractedFiles || extractedFiles.length === 0) {
                        showToast('ZIP 压缩包中未检测到有效文件', 'error');
                        return;
                    }
                    showToast(`已从 ZIP 还原 ${extractedFiles.length} 项文件并加入上传队列`, 'success');
                    TransferManager.addUploadFiles(extractedFiles, state.currentPath);
                } catch (err) {
                    showToast(`ZIP 解析失败: ${err.message}`, 'error');
                }
            }
        };

        // 9. 新建文件夹
        document.getElementById('newFolderBtn').onclick = () => {
            openPromptModal('新建文件夹', '新建文件夹', async (folderName) => {
                if (!folderName) return;
                if (folderName.includes('/') || folderName.includes('\\') || folderName === '..' || folderName === '.') {
                    showToast('文件夹名不能包含斜杠或相对路径符号', 'error');
                    return;
                }
                const targetUrl = buildItemUrl(folderName);
                try {
                    const res = await fetch(targetUrl, { method: 'MKCOL' });
                    if (!res.ok) throw new Error(`新建文件夹失败 (HTTP ${res.status})`);
                    showToast(`已创建文件夹: ${folderName}`, 'success');
                    loadDirectory(state.currentPath, false);
                } catch (err) {
                    showToast(err.message, 'error');
                }
            });
        };

        // 10. 打包下载当前目录
        document.getElementById('downloadZipBtn').onclick = () => {
            const targetUrl = (encodePathSegments(state.currentPath) || '') + '/?zip';
            window.open(targetUrl, '_blank');
        };

        // 11. 传输任务中心抽屉与胶囊控制
        const drawer = document.getElementById('transferDrawer');
        const toggleDrawer = () => {
            const open = drawer.classList.toggle('active');
            TransferManager.saveDrawerState(open);
            if (open) TransferManager.onTaskUpdated();
        };
        document.getElementById('transferCapsule').onclick = toggleDrawer;
        document.getElementById('headerTransferBtn').onclick = toggleDrawer;
        document.getElementById('closeDrawerBtn').onclick = () => TransferManager.closeDrawer();

        document.getElementById('resumeAllBtn').onclick = () => TransferManager.resumeAll();
        document.getElementById('pauseAllBtn').onclick = () => TransferManager.pauseAll();
        document.getElementById('clearCompletedBtn').onclick = () => TransferManager.clearCompleted();

        const tabUp = document.getElementById('tabUploadBtn');
        const tabDown = document.getElementById('tabDownloadBtn');
        const upList = document.getElementById('uploadTaskList');
        const downList = document.getElementById('downloadTaskList');

        // 空状态快捷上传按钮事件委托
        if (upList) {
            upList.addEventListener('click', (e) => {
                const btn = e.target.closest('[data-action="quick-upload"]');
                if (!btn) return;
                TransferManager.closeDrawer();
                const uploadBtn = document.getElementById('uploadFileBtn');
                if (uploadBtn) uploadBtn.click();
            });
        }

        tabUp.onclick = () => {
            tabUp.classList.add('active');
            tabDown.classList.remove('active');
            upList.style.display = 'flex';
            downList.style.display = 'none';
            TransferManager.saveDrawerState(undefined, 'upload');
        };
        tabDown.onclick = () => {
            tabDown.classList.add('active');
            tabUp.classList.remove('active');
            upList.style.display = 'none';
            downList.style.display = 'flex';
            TransferManager.saveDrawerState(undefined, 'download');
        };

        // 恢复刷新前的历史传输队列并绑定防误刷新保护
        TransferManager.restoreHistory();
        window.addEventListener('beforeunload', (e) => {
            TransferManager.saveHistory(true);
            if (TransferManager.hasActiveNetworkTransfers()) {
                e.preventDefault();
                e.returnValue = '';
            }
        });
        window.addEventListener('pagehide', () => {
            TransferManager.saveHistory(true);
        });

        // 12. 全屏拖拽上传 (Drag & Drop)
        const dropOverlay = document.getElementById('dropOverlay');
        let dragCounter = 0;

        window.addEventListener('dragenter', (e) => {
            e.preventDefault();
            dragCounter++;
            dropOverlay.classList.add('active');
        });
        window.addEventListener('dragleave', (e) => {
            e.preventDefault();
            dragCounter--;
            if (dragCounter <= 0) {
                dropOverlay.classList.remove('active');
            }
        });
        window.addEventListener('dragover', (e) => e.preventDefault());
        async function scanDataTransferEntries(dataTransfer) {
            const files = [];
            const items = dataTransfer.items;
            if (items && items.length > 0 && typeof items[0].webkitGetAsEntry === 'function') {
                const entries = [];
                for (let i = 0; i < items.length; i++) {
                    const entry = items[i].webkitGetAsEntry();
                    if (entry) entries.push(entry);
                }
                const readEntry = async (entry, path = '') => {
                    if (entry.isFile) {
                        const file = await new Promise((resolve, reject) => entry.file(resolve, reject));
                        file.relativePath = path ? `${path}/${file.name}` : file.name;
                        files.push(file);
                    } else if (entry.isDirectory) {
                        const dirReader = entry.createReader();
                        const dirPath = path ? `${path}/${entry.name}` : entry.name;
                        const readAllEntries = async () => {
                            const subEntries = await new Promise((resolve, reject) => dirReader.readEntries(resolve, reject));
                            if (subEntries.length > 0) {
                                for (const sub of subEntries) {
                                    await readEntry(sub, dirPath);
                                }
                                await readAllEntries();
                            }
                        };
                        await readAllEntries();
                    }
                };
                for (const entry of entries) {
                    await readEntry(entry);
                }
                return files;
            }
            return Array.from(dataTransfer.files || []);
        }

        window.addEventListener('drop', async (e) => {
            e.preventDefault();
            dragCounter = 0;
            dropOverlay.classList.remove('active');

            if (e.dataTransfer) {
                try {
                    const files = await scanDataTransferEntries(e.dataTransfer);
                    if (files.length > 0) {
                        TransferManager.addUploadFiles(files, state.currentPath);
                    }
                } catch (err) {
                    if (e.dataTransfer.files && e.dataTransfer.files.length > 0) {
                        TransferManager.addUploadFiles(e.dataTransfer.files, state.currentPath);
                    }
                }
            }
        });

        // 13. 扫码弹窗 (智能纠正回环 IP，支持多物理网卡切换，彻底移除硬编码兜底 IP)
        const renderQrModalTarget = (targetUrl, box, urlText) => {
            urlText.innerText = targetUrl;
            renderSvgQrCode(targetUrl, box);
        };

        document.getElementById('qrModalBtn').onclick = async () => {
            const modal = document.getElementById('qrModal');
            const urlText = document.getElementById('modalQrUrlText');
            const box = document.getElementById('modalQrCodeBox');
            const nicTabs = document.getElementById('qrInterfaceTabs');

            // 每次打开刷新最新网络拓扑快照（避免切换 Wi-Fi 后使用旧缓存）
            try {
                const assetsUrl = getAssetsBaseUrlGlobal();
                const resp = await fetch(assetsUrl + 'server-info.json?t=' + Date.now(), { cache: 'no-store' });
                if (resp.ok) {
                    state.serverInfo = await resp.json();
                }
            } catch (_) { }

            const info = state.serverInfo;
            const encodedDir = encodePathSegments(state.currentPath) || '/';
            const servicePort = (info && info.port) ? info.port : (window.location.port || (window.location.protocol === 'https:' ? 443 : 80));
            const isLoopback = window.location.hostname === '127.0.0.1' || window.location.hostname === 'localhost';

            // 构建物理网卡候选列表
            let candidates = [];
            if (info && Array.isArray(info.interfaces) && info.interfaces.length > 0) {
                candidates = info.interfaces.map(nic => ({
                    label: `${nic.is_primary ? '主网卡 · ' : ''}${nic.name || nic.ip} (${nic.ip})`,
                    url: `${window.location.protocol}//${nic.ip}:${servicePort}${encodedDir}`
                }));
            } else if (info && Array.isArray(info.all_urls) && info.all_urls.length > 0) {
                candidates = info.all_urls.map((rawUrl, i) => {
                    try {
                        const u = new URL(rawUrl);
                        return {
                            label: `${i === 0 ? '主地址 · ' : '备用 · '}${u.hostname}`,
                            url: `${window.location.protocol}//${u.hostname}:${servicePort}${encodedDir}`
                        };
                    } catch (_) {
                        return null;
                    }
                }).filter(Boolean);
            } else if (info && info.primary_ip) {
                candidates = [{
                    label: `主地址 (${info.primary_ip})`,
                    url: `${window.location.protocol}//${info.primary_ip}:${servicePort}${encodedDir}`
                }];
            }

            if (candidates.length === 0) {
                if (isLoopback) {
                    urlText.innerText = '未检测到局域网 IP 配置';
                    box.innerHTML = `<div style="padding:18px;color:var(--warning,#f59e0b);font-size:13px;line-height:1.6;">未能读取到 <code>server-info.json</code> 中的局域网物理 IP。<br>请通过启动器脚本运行服务，或查看控制台显示的真实局域网网址。</div>`;
                    if (nicTabs) nicTabs.style.display = 'none';
                    modal.classList.add('active');
                    return;
                }
                const hostUrl = `${window.location.protocol}//${window.location.host}${encodedDir}`;
                candidates = [{ label: window.location.hostname, url: hostUrl }];
            }

            if (nicTabs) {
                if (candidates.length > 1) {
                    nicTabs.style.display = 'flex';
                    nicTabs.innerHTML = candidates.map((c, idx) =>
                        `<button type="button" class="qr-nic-btn ${idx === 0 ? 'active' : ''}" data-nic-idx="${idx}" title="${escapeHtml(c.url)}">${escapeHtml(c.label)}</button>`
                    ).join('');
                    nicTabs.querySelectorAll('.qr-nic-btn').forEach(btn => {
                        btn.onclick = () => {
                            nicTabs.querySelectorAll('.qr-nic-btn').forEach(b => b.classList.remove('active'));
                            btn.classList.add('active');
                            const selected = candidates[Number(btn.dataset.nicIdx)];
                            if (selected) renderQrModalTarget(selected.url, box, urlText);
                        };
                    });
                } else {
                    nicTabs.style.display = 'none';
                    nicTabs.innerHTML = '';
                }
            }

            renderQrModalTarget(candidates[0].url, box, urlText);
            modal.classList.add('active');
        };
        document.getElementById('qrModalClose').onclick = () => {
            document.getElementById('qrModal').classList.remove('active');
        };
        document.getElementById('copyUrlBtn').onclick = () => {
            const url = document.getElementById('modalQrUrlText').innerText;
            if (!url || url.startsWith('未检测到')) return;
            copyTextToClipboard(url).then(() => {
                showToast('已复制局域网访问链接！', 'success');
            }).catch(() => {
                showToast('复制失败，请手动长按复制', 'error');
            });
        };

        // 14. 预览弹窗控制与触屏左右滑动
        document.getElementById('previewCloseBtn').onclick = closePreview;
        const previewPrevBtn = document.getElementById('previewPrevBtn');
        const previewNextBtn = document.getElementById('previewNextBtn');
        if (previewPrevBtn) previewPrevBtn.onclick = () => navigatePreview(-1);
        if (previewNextBtn) previewNextBtn.onclick = () => navigatePreview(1);
        const previewBodyEl = document.getElementById('previewBody');
        if (previewBodyEl) {
            previewBodyEl.addEventListener('touchstart', (e) => {
                if (e.touches && e.touches.length === 1) {
                    previewTouchStartX = e.touches[0].clientX;
                    previewTouchStartY = e.touches[0].clientY;
                }
            }, { passive: true });
            previewBodyEl.addEventListener('touchend', (e) => {
                if (!e.changedTouches || e.changedTouches.length !== 1) return;
                const dx = e.changedTouches[0].clientX - previewTouchStartX;
                const dy = e.changedTouches[0].clientY - previewTouchStartY;
                if (Math.abs(dx) > 60 && Math.abs(dx) > Math.abs(dy) * 1.4) {
                    navigatePreview(dx < 0 ? 1 : -1);
                }
            }, { passive: true });
        }

        // 跨设备共享快贴板初始化
        SharedClipboard.init();

        // 全局键盘快捷键 (Esc 关闭弹窗/抽屉、左右键切图、Enter 提交输入框)
        document.addEventListener('keydown', (e) => {
            const previewModal = document.getElementById('previewModal');
            if (e.key === 'ArrowLeft' && previewModal && previewModal.classList.contains('active')) {
                e.preventDefault();
                navigatePreview(-1);
                return;
            }
            if (e.key === 'ArrowRight' && previewModal && previewModal.classList.contains('active')) {
                e.preventDefault();
                navigatePreview(1);
                return;
            }
            if (e.key === 'Enter' && e.target && e.target.id === 'promptInput') {
                const promptModal = document.getElementById('promptModal');
                if (promptModal && promptModal.classList.contains('active')) {
                    e.preventDefault();
                    document.getElementById('promptConfirmBtn').click();
                }
                return;
            }
            if (e.key === 'Escape') {
                const modalOrder = [
                    'confirmModal',
                    'promptModal',
                    'itemActionSheet',
                    'downloadLocationModal',
                    'downloadSettingsModal',
                    'clipboardModal',
                    'qrModal',
                    'mobileFolderModal',
                    'mobileMediaActionSheet'
                ];
                if (previewModal && previewModal.classList.contains('active')) {
                    closePreview();
                    return;
                }
                for (const id of modalOrder) {
                    const el = document.getElementById(id);
                    if (el && el.classList.contains('active')) {
                        el.classList.remove('active');
                        if (id === 'clipboardModal') SharedClipboard.stopPolling();
                        return;
                    }
                }
                const transferDrawer = document.getElementById('transferDrawer');
                if (transferDrawer && transferDrawer.classList.contains('active')) {
                    transferDrawer.classList.remove('active');
                }
            }
        });

        // 15. 下载路径设置初始化与事件绑定 (参考百度网盘与 GitHub)
        DownloadPathManager.init();
        LocalCopy.init();
        // 16. 全局剪贴板复制粘贴支持 (Ctrl+V)
        window.addEventListener('paste', async (e) => {
            const active = document.activeElement;
            if (active && (active.tagName === 'INPUT' || active.tagName === 'TEXTAREA' || active.isContentEditable)) {
                return;
            }

            // 针对本机环境优先尝试系统剪贴板 (直接在磁盘底层高速复制)
            if (LocalCopy.enabled) {
                try {
                    const res = await LocalCopy.paste(state.currentPath);
                    if (res && res.ok && res.count > 0) {
                        showToast(`已从剪贴板粘贴 ${res.count} 个文件/文件夹`, 'info');
                        TransferManager.openDrawer('upload');
                        return;
                    }
                } catch (_) { }
            }

            // 浏览器剪贴板文件对象读取 (如图片截图或外部机器粘贴)
            if (e.clipboardData && e.clipboardData.items) {
                const files = [];
                for (const item of e.clipboardData.items) {
                    if (item.kind === 'file') {
                        const file = item.getAsFile();
                        if (file) files.push(file);
                    }
                }
                if (files.length > 0) {
                    e.preventDefault();
                    TransferManager.addUploadFiles(files, state.currentPath);
                    showToast(`已从剪贴板粘贴 ${files.length} 个文件`, 'info');
                }
            }
        });


        const dlSettingsModal = document.getElementById('downloadSettingsModal');
        const openDlSettings = () => {
            console.log('[LAN Fast Share] 触发下载设置面板唤起');
            DownloadPathManager.updateSettingsUI();
            if (dlSettingsModal) {
                dlSettingsModal.classList.add('active');
            } else {
                console.error('[LAN Fast Share] 未找到 downloadSettingsModal DOM 节点');
            }
        };
        window.openDownloadSettingsModal = openDlSettings;

        const closeDlSettings = () => {
            if (dlSettingsModal) dlSettingsModal.classList.remove('active');
        };
        const dlSettingsBtn = document.getElementById('downloadSettingsBtn');
        if (dlSettingsBtn) dlSettingsBtn.onclick = openDlSettings;
        const drawerSettingsBtn = document.getElementById('drawerSettingsBtn');
        if (drawerSettingsBtn) drawerSettingsBtn.onclick = openDlSettings;
        const dlSettingsClose = document.getElementById('downloadSettingsClose');
        if (dlSettingsClose) dlSettingsClose.onclick = closeDlSettings;
        const dlSettingsCancel = document.getElementById('downloadSettingsCancelBtn');
        if (dlSettingsCancel) dlSettingsCancel.onclick = closeDlSettings;

        // 单选切换
        const radioDefault = document.getElementById('radioDefaultPath');
        const radioCustom = document.getElementById('radioCustomPath');
        if (radioDefault) {
            radioDefault.onchange = () => {
                if (radioDefault.checked) {
                    DownloadPathManager.mode = 'default';
                    DownloadPathManager.setPref('download_mode', 'default');
                    DownloadPathManager.updateSettingsUI();
                }
            };
        }
        if (radioCustom) {
            radioCustom.onchange = async () => {
                if (radioCustom.checked) {
                    if (!DownloadPathManager.customDirHandle) {
                        const ok = await DownloadPathManager.selectCustomDirectory();
                        if (!ok) {
                            DownloadPathManager.mode = 'default';
                            DownloadPathManager.updateSettingsUI();
                            return;
                        }
                    } else {
                        DownloadPathManager.mode = 'custom';
                        DownloadPathManager.setPref('download_mode', 'custom');
                        DownloadPathManager.updateSettingsUI();
                    }
                }
            };
        }

        // 更改目录按钮
        const selectDirBtn = document.getElementById('selectDirectoryBtn');
        if (selectDirBtn) {
            selectDirBtn.onclick = async () => {
                await DownloadPathManager.selectCustomDirectory();
            };
        }

        // 询问保存位置复选框
        const checkAsk = document.getElementById('checkAskSaveLocation');
        if (checkAsk) {
            checkAsk.onchange = () => {
                DownloadPathManager.askSaveLocation = checkAsk.checked;
                DownloadPathManager.setPref('ask_save_location', checkAsk.checked);
            };
        }

        // 保存/确定按钮
        const dlSettingsSave = document.getElementById('downloadSettingsSaveBtn');
        if (dlSettingsSave) {
            dlSettingsSave.onclick = () => {
                closeDlSettings();
                showToast(`下载设置已生效：${DownloadPathManager.askSaveLocation ? '每次下载前选择保存位置' : DownloadPathManager.mode === 'custom' ? '已绑定 ' + DownloadPathManager.customDirName : '使用系统默认下载路径'}`, 'info', 3000);
            };
        }

        // 定位模态框关闭绑定
        const dlLocModal = document.getElementById('downloadLocationModal');
        const dlLocClose = document.getElementById('downloadLocationClose');
        const dlLocBtn = document.getElementById('locationCloseBtn');
        if (dlLocClose) dlLocClose.onclick = () => dlLocModal.classList.remove('active');
        if (dlLocBtn) dlLocBtn.onclick = () => dlLocModal.classList.remove('active');

        // 15. SPA 浏览器历史前进/后退
        window.onpopstate = (e) => {
            const path = (e.state && e.state.path) ? e.state.path : decodePathname(window.location.pathname);
            loadDirectory(path, false);
        };

        // 16. 首屏数据加载 (优先解析 dufs 注入的 window.DUFS_INDEX_DATA，零额外二次请求)
        let firstLoaded = false;
        const rawIndexData = window.DUFS_INDEX_DATA;
        if (typeof rawIndexData === 'string' && rawIndexData.length > 0 && !rawIndexData.includes('__INDEX_DATA__')) {
            try {
                const binary = atob(rawIndexData);
                const bytes = new Uint8Array(binary.length);
                for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
                const jsonStr = new TextDecoder('utf-8').decode(bytes);
                const data = JSON.parse(jsonStr);
                const logicalDir = normalizePath(data.href || decodePathname(window.location.pathname));
                state.currentPath = logicalDir;
                state.uriPrefix = data.uri_prefix || '/';
                state.allowUpload = data.allow_upload !== false;
                state.allowDelete = data.allow_delete !== false;
                state.allowSearch = data.allow_search !== false;
                state.allowArchive = data.allow_archive !== false;
                state.items = filterVisibleItems(data.paths || [], logicalDir);

                renderBreadcrumbs();
                applyFilterAndSort();
                firstLoaded = true;
            } catch (_) {
                // 解码失败时回退至异步拉取
            }
        }

        if (!firstLoaded) {
            loadDirectory(decodePathname(window.location.pathname), false);
        }

        // 17. 启动跨设备文件变动实时感知引擎
        DirectoryWatcher.start();
    }

    // ==========================================================================
    // 跨设备共享快贴板 (Shared Clipboard，基于根目录隐藏文件 .lan-clipboard.json)
    // ==========================================================================
    const SharedClipboard = {
        fileUrl: '/' + CLIPBOARD_FILE,
        maxItems: 20,
        items: [],
        lastSeenMtime: null,
        pollTimer: null,
        saving: false,

        init() {
            const openBtn = document.getElementById('clipboardBtn');
            const closeBtn = document.getElementById('clipboardModalClose');
            const refreshBtn = document.getElementById('clipboardRefreshBtn');
            const clearBtn = document.getElementById('clipboardClearBtn');
            const sendBtn = document.getElementById('clipboardSendBtn');
            const input = document.getElementById('clipboardInput');
            const list = document.getElementById('clipboardList');

            if (openBtn) openBtn.onclick = () => this.open();
            if (closeBtn) closeBtn.onclick = () => this.close();
            if (refreshBtn) refreshBtn.onclick = () => this.load(true);
            if (clearBtn) clearBtn.onclick = () => this.clearAll();
            if (sendBtn) sendBtn.onclick = () => this.sendCurrent();
            if (input) {
                input.addEventListener('keydown', (e) => {
                    if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') {
                        e.preventDefault();
                        this.sendCurrent();
                    }
                });
            }
            if (list) {
                list.addEventListener('click', (e) => {
                    const copyBtn = e.target.closest('[data-cb-copy]');
                    if (copyBtn) {
                        const item = this.items.find(it => it.id === copyBtn.dataset.cbCopy);
                        if (item) {
                            copyTextToClipboard(item.text)
                                .then(() => showToast('已复制到剪贴板', 'success'))
                                .catch(() => showToast('复制失败，请手动选中复制', 'error'));
                        }
                        return;
                    }
                    const delBtn = e.target.closest('[data-cb-del]');
                    if (delBtn) {
                        this.deleteItem(delBtn.dataset.cbDel);
                    }
                });
            }
        },

        isOpen() {
            const modal = document.getElementById('clipboardModal');
            return Boolean(modal && modal.classList.contains('active'));
        },

        setUnread(flag) {
            const dot = document.getElementById('clipboardUnreadDot');
            if (dot) dot.style.display = flag ? 'block' : 'none';
        },

        observeMtime(mtime) {
            if (this.lastSeenMtime === null) {
                this.lastSeenMtime = mtime || 0;
                return;
            }
            if (mtime && mtime > this.lastSeenMtime) {
                this.lastSeenMtime = mtime;
                if (!this.isOpen()) {
                    this.setUnread(true);
                } else {
                    this.load(false);
                }
            }
        },

        async open() {
            const modal = document.getElementById('clipboardModal');
            if (!modal) return;
            modal.classList.add('active');
            this.setUnread(false);
            await this.load(false);
            this.startPolling();
            const input = document.getElementById('clipboardInput');
            if (input && !isMobileDevice()) input.focus();
        },

        close() {
            const modal = document.getElementById('clipboardModal');
            if (modal) modal.classList.remove('active');
            this.stopPolling();
        },

        startPolling() {
            this.stopPolling();
            this.pollTimer = setInterval(() => {
                if (!this.isOpen()) {
                    this.stopPolling();
                    return;
                }
                if (!this.saving) this.load(false);
            }, 2500);
        },

        stopPolling() {
            if (this.pollTimer) {
                clearInterval(this.pollTimer);
                this.pollTimer = null;
            }
        },

        async fetchRemote() {
            const resp = await fetch(`${this.fileUrl}?_t=${Date.now()}`, { cache: 'no-store' });
            if (resp.status === 404) return [];
            if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
            const data = await resp.json();
            return Array.isArray(data && data.items) ? data.items : [];
        },

        async saveRemote(items) {
            const payload = JSON.stringify({ version: 1, items }, null, 2);
            const resp = await fetch(this.fileUrl, {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json; charset=utf-8' },
                body: payload
            });
            if (!resp.ok) throw new Error(`保存失败 (HTTP ${resp.status})`);
            this.lastSeenMtime = Date.now();
        },

        async load(showFeedback = false) {
            try {
                const items = await this.fetchRemote();
                this.items = items;
                this.render();
                if (showFeedback) showToast('快贴板已同步', 'info', 1800);
            } catch (err) {
                if (showFeedback) showToast(`同步快贴板失败：${err.message}`, 'error');
            }
        },

        async sendCurrent() {
            const input = document.getElementById('clipboardInput');
            if (!input || this.saving) return;
            const text = input.value;
            if (!text.trim()) {
                showToast('请输入要共享的文字或链接', 'info');
                return;
            }
            if (text.length > 65536) {
                showToast('单条文本不能超过 64 KB', 'error');
                return;
            }
            this.saving = true;
            try {
                const latest = await this.fetchRemote().catch(() => this.items);
                const newItem = {
                    id: 'cb_' + Date.now() + '_' + Math.random().toString(36).slice(2, 7),
                    text,
                    time: Date.now(),
                    sender: isMobileDevice() ? '手机端' : '桌面端'
                };
                const next = [newItem, ...latest].slice(0, this.maxItems);
                await this.saveRemote(next);
                this.items = next;
                input.value = '';
                this.render();
                showToast('已发送到跨设备快贴板', 'success', 2000);
            } catch (err) {
                showToast(`发送失败：${err.message}`, 'error');
            } finally {
                this.saving = false;
            }
        },

        async deleteItem(id) {
            if (this.saving) return;
            this.saving = true;
            try {
                const latest = await this.fetchRemote().catch(() => this.items);
                const next = latest.filter(it => it.id !== id);
                await this.saveRemote(next);
                this.items = next;
                this.render();
            } catch (err) {
                showToast(`删除失败：${err.message}`, 'error');
            } finally {
                this.saving = false;
            }
        },

        async clearAll() {
            if (!this.items.length) return;
            openConfirmModal('清空快贴板', '确定清空全部共享文本记录吗？', async () => {
                this.saving = true;
                try {
                    await this.saveRemote([]);
                    this.items = [];
                    this.render();
                    showToast('快贴板已清空', 'success');
                } catch (err) {
                    showToast(`清空失败：${err.message}`, 'error');
                } finally {
                    this.saving = false;
                }
            });
        },

        render() {
            const list = document.getElementById('clipboardList');
            if (!list) return;
            if (!this.items.length) {
                list.innerHTML = '<div class="task-empty-state"><p>暂无共享文本记录</p></div>';
                return;
            }
            list.innerHTML = this.items.map(it => {
                const urls = extractSafeUrls(it.text);
                const senderIcon = it.sender === '手机端' ? '📱' : '💻';
                const linkBtns = urls.map(u =>
                    `<a class="task-action-btn clipboard-link-btn" href="${escapeHtml(u)}" target="_blank" rel="noopener noreferrer">↗ 打开链接</a>`
                ).join('');
                return `
                <div class="clipboard-item">
                    <div class="clipboard-item-meta">
                        <span>${senderIcon} ${escapeHtml(it.sender || '未知设备')}</span>
                        <span>${formatTime(it.time)}</span>
                    </div>
                    <div class="clipboard-item-text">${escapeHtml(it.text)}</div>
                    <div class="clipboard-item-actions">
                        <button type="button" class="task-action-btn primary" data-cb-copy="${escapeHtml(it.id)}">📋 复制</button>
                        ${linkBtns}
                        <button type="button" class="task-action-btn danger" data-cb-del="${escapeHtml(it.id)}">删除</button>
                    </div>
                </div>`;
            }).join('');
        }
    };

    // ==========================================================================
    // 跨设备目录变动实时感知引擎 (Directory Watcher)
    // ==========================================================================
    const DirectoryWatcher = {
        timer: null,
        active: false,
        checking: false,
        intervalMs: 2500,

        start() {
            if (this.active) return;
            this.active = true;
            this.schedule();

            // 视窗焦点即时探测：用户切回电脑页面瞬间，立即探测更新
            window.addEventListener('focus', () => this.checkNow());
            document.addEventListener('visibilitychange', () => {
                if (document.visibilityState === 'visible') {
                    this.checkNow();
                }
            });
        },

        schedule() {
            clearTimeout(this.timer);
            if (!this.active) return;
            const delay = document.visibilityState === 'visible' ? this.intervalMs : 10000;
            this.timer = setTimeout(() => this.tick(), delay);
        },

        async tick() {
            if (!this.active) return;
            await this.checkNow();
            this.schedule();
        },

        async checkNow() {
            if (this.checking || directoryLoading) return;
            // 全局搜索模式下不覆盖搜索结果
            if (state.searchMode === 'global' && state.searchQuery) return;
            this.checking = true;
            try {
                const current = state.currentPath;
                const queryUrl = buildDirJsonUrl(current, '');
                const resp = await fetch(queryUrl, {
                    cache: 'no-store',
                    headers: {
                        'Cache-Control': 'no-cache, no-store, must-revalidate',
                        'Pragma': 'no-cache'
                    }
                });
                if (!resp.ok) return;
                const data = await resp.json();

                // 若探测返回时用户已经切换了目录或进入全局搜索，跳过
                if (state.currentPath !== current || (state.searchMode === 'global' && state.searchQuery)) return;

                const newItems = filterVisibleItems(data.paths || [], current);
                if (this.hasChanged(state.items, newItems)) {
                    state.items = newItems;
                    state.uriPrefix = data.uri_prefix || '/';
                    state.allowUpload = data.allow_upload !== false;
                    state.allowDelete = data.allow_delete !== false;
                    state.allowSearch = data.allow_search !== false;
                    state.allowArchive = data.allow_archive !== false;

                    // 保留用户原先选中的文件集合（selectedPaths 存储的是 item.name）
                    const validSelected = new Set();
                    for (const item of newItems) {
                        if (state.selectedPaths.has(item.name)) {
                            validSelected.add(item.name);
                        }
                    }
                    state.selectedPaths = validSelected;
                    updateBatchDock();

                    // 平滑重绘列表与卡片，更新顶部统计
                    applyFilterAndSort();
                }

                // 若当前在子目录且快贴板未打开，用轻量 HEAD 探测快贴板更新以点亮红点
                if (current !== '/' && !SharedClipboard.isOpen()) {
                    try {
                        const headResp = await fetch(`${SharedClipboard.fileUrl}?_t=${Date.now()}`, {
                            method: 'HEAD',
                            cache: 'no-store'
                        });
                        if (headResp.ok) {
                            const lm = headResp.headers.get('Last-Modified');
                            if (lm) {
                                const ts = Date.parse(lm);
                                if (!Number.isNaN(ts)) SharedClipboard.observeMtime(ts);
                            }
                        }
                    } catch (_) { }
                }
            } catch (_) {
                // 静默忽略网络探测波动
            } finally {
                this.checking = false;
            }
        },

        hasChanged(oldList, newList) {
            if (!oldList || !newList) return true;
            if (oldList.length !== newList.length) return true;
            const map = new Map();
            for (let i = 0; i < oldList.length; i++) {
                const it = oldList[i];
                map.set(it.name, `${it.size || 0}_${it.mtime || 0}_${it.path_type || ''}`);
            }
            for (let i = 0; i < newList.length; i++) {
                const it = newList[i];
                const key = `${it.size || 0}_${it.mtime || 0}_${it.path_type || ''}`;
                if (map.get(it.name) !== key) return true;
            }
            return false;
        }
    };

    // 页面加载完毕执行初始化
    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init);
    } else {
        init();
    }
})();
