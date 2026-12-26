using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace LanFastSharePacker {
    /**
     * @brief 局域网极速快传绿色便携版独立打包工具 (打包便携发行版.exe)
     * @details 支持双击图形界面一键打包与 --cli 静默命令行打包模式；
     *          产物为纯净无 .bat/.ps1/.py 胶水脚本的 LAN-Fast-Share-Portable.zip。
     */
    public static class PackerProgram {
        private const string OutputZipName = "LAN-Fast-Share-Portable.zip";
        private const string ArchiveRootFolder = "LAN-Fast-Share";

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        public static int Main(string[] args) {
            try { SetProcessDPIAware(); } catch (Exception) {}

            bool cliMode = false;
            for (int i = 0; i < args.Length; i++) {
                if (args[i].Equals("--cli", StringComparison.OrdinalIgnoreCase) ||
                    args[i].Equals("--silent", StringComparison.OrdinalIgnoreCase)) {
                    cliMode = true;
                }
            }

            string baseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            if (cliMode) {
                string zipPath;
                string summary;
                bool ok = ExecutePack(baseDir, delegate(string msg) {
                    try { Console.WriteLine(msg); } catch (Exception) {}
                }, out zipPath, out summary);
                if (!ok) {
                    try { Console.Error.WriteLine("[失败] " + summary); } catch (Exception) {}
                    return 1;
                }
                return 0;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var form = new PackerForm(baseDir)) {
                Application.Run(form);
                return form.Succeeded ? 0 : 1;
            }
        }

        /**
         * @brief 执行便携发行包纯净校验与原子压缩打包
         * @param[in]  baseDir 工程根目录
         * @param[in]  log     实时日志回调
         * @param[out] zipPath 输出 ZIP 完整路径
         * @param[out] summary 结果摘要说明
         * @return 打包并校验通过返回 true，否则返回 false
         */
        public static bool ExecutePack(string baseDir, Action<string> log, out string zipPath, out string summary) {
            zipPath = Path.Combine(baseDir, OutputZipName);
            string tmpZipPath = zipPath + ".tmp";

            string[] requiredFiles = new string[] {
                "启动局域网快传.exe",
                Path.Combine("bin", "dufs.exe"),
                Path.Combine("web", "index.html"),
                Path.Combine("web", "app.js"),
                Path.Combine("web", "style.css"),
                Path.Combine("web", "qrcode.min.js")
            };

            log("[*] 正在校验核心发行资产...");
            for (int i = 0; i < requiredFiles.Length; i++) {
                string full = Path.Combine(baseDir, requiredFiles[i]);
                if (!File.Exists(full)) {
                    summary = "缺少必要发行文件：" + requiredFiles[i] + "（请先编译生成 启动局域网快传.exe）";
                    return false;
                }
                log("  ✓ 已校验: " + requiredFiles[i]);
            }

            var excludedRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
                "web/server-info.json"
            };
            var excludedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
                ".bat", ".ps1", ".py", ".cs", ".tmp", ".log"
            };

            int fileCount = 0;
            try {
                if (File.Exists(tmpZipPath)) File.Delete(tmpZipPath);

                log("[*] 正在构建纯净便携压缩包...");
                using (var fs = new FileStream(tmpZipPath, FileMode.Create, FileAccess.ReadWrite))
                using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, false, Encoding.UTF8)) {
                    /* 1. 主程序与说明文档 */
                    string[] rootFiles = new string[] { "启动局域网快传.exe", "README.md" };
                    for (int i = 0; i < rootFiles.Length; i++) {
                        string src = Path.Combine(baseDir, rootFiles[i]);
                        if (File.Exists(src)) {
                            AddFileEntry(archive, src, ArchiveRootFolder + "/" + rootFiles[i], log);
                            fileCount++;
                        }
                    }

                    /* 2. bin 与 web 目录（剔除动态运行状态与脚本文件） */
                    string[] dirs = new string[] { "bin", "web" };
                    for (int d = 0; d < dirs.Length; d++) {
                        string dirPath = Path.Combine(baseDir, dirs[d]);
                        if (!Directory.Exists(dirPath)) continue;
                        string[] files = Directory.GetFiles(dirPath, "*", SearchOption.AllDirectories);
                        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                        for (int i = 0; i < files.Length; i++) {
                            string file = files[i];
                            string rel = GetRelativePath(baseDir, file).Replace('\\', '/');
                            string ext = Path.GetExtension(file);
                            if (excludedRelPaths.Contains(rel)) {
                                log("  - 跳过运行时文件: " + rel);
                                continue;
                            }
                            if (excludedExtensions.Contains(ext)) {
                                log("  - 跳过脚本文件: " + rel);
                                continue;
                            }
                            AddFileEntry(archive, file, ArchiveRootFolder + "/" + rel, log);
                            fileCount++;
                        }
                    }

                    /* 3. 创建默认空共享目录说明占位文件 */
                    ZipArchiveEntry tipEntry = archive.CreateEntry(
                        ArchiveRootFolder + "/shared_files/请将要分享的文件放入此目录.txt",
                        CompressionLevel.Optimal
                    );
                    using (var es = tipEntry.Open()) {
                        string tip = "【局域网极速快传 - 默认共享文件夹】\r\n" +
                                     "请将需要与手机、平板或局域网其他电脑互传的文件直接放入本文件夹中。\r\n" +
                                     "双击根目录【启动局域网快传.exe】即可免安装极速运行！\r\n";
                        byte[] tipBytes = new UTF8Encoding(false).GetBytes(tip);
                        es.Write(tipBytes, 0, tipBytes.Length);
                    }
                    log("  + 创建默认共享目录占位: shared_files/");
                    fileCount++;
                }

                /* 原子校验并替换正式压缩包 */
                using (ZipArchive verify = ZipFile.OpenRead(tmpZipPath)) {
                    if (verify.Entries.Count != fileCount) {
                        throw new InvalidDataException("归档条目完整性校验不一致");
                    }
                }
                if (File.Exists(zipPath)) File.Delete(zipPath);
                File.Move(tmpZipPath, zipPath);

                double sizeMb = new FileInfo(zipPath).Length / (1024.0 * 1024.0);
                summary = string.Format("打包成功！共 {0} 个文件，体积 {1:F2} MiB", fileCount, sizeMb);
                log("\r\n[OK] " + summary);
                log("输出路径: " + zipPath);
                log("解压后直接双击【启动局域网快传.exe】即可在任意 Windows 电脑运行！");
                return true;
            } catch (Exception ex) {
                try { if (File.Exists(tmpZipPath)) File.Delete(tmpZipPath); } catch (Exception) {}
                summary = ex.Message;
                log("[错误] 打包失败: " + ex.Message);
                return false;
            }
        }

        private static void AddFileEntry(ZipArchive archive, string filePath, string entryName, Action<string> log) {
            archive.CreateEntryFromFile(filePath, entryName, CompressionLevel.Optimal);
            log("  + 打包: " + entryName.Substring(ArchiveRootFolder.Length + 1));
        }

        private static string GetRelativePath(string rootDir, string fullPath) {
            string prefix = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(fullPath);
            if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
                return full.Substring(prefix.Length);
            }
            return Path.GetFileName(full);
        }
    }

    /**
     * @brief 打包便携发行版原生图形进度窗口
     */
    internal sealed class PackerForm : Form {
        private readonly string baseDir;
        private readonly Label statusLabel;
        private readonly ProgressBar progressBar;
        private readonly TextBox logBox;
        private readonly Button openBtn;
        private readonly Button closeBtn;
        private string outputZipPath;

        public bool Succeeded { get; private set; }

        public PackerForm(string baseDir) {
            this.baseDir = baseDir;
            Text = "局域网极速快传 - 便携发行版打包工具";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(244, 246, 250);
            Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
            ClientSize = new Size(560, 390);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) {}

            var header = new Panel { BackColor = Color.White, Location = new Point(0, 0), Size = new Size(560, 62) };
            header.Paint += delegate(object s, PaintEventArgs e) {
                using (var pen = new Pen(Color.FromArgb(226, 232, 240))) {
                    e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1);
                }
            };
            var title = new Label {
                Text = "便携发行版一键打包工具",
                Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                AutoSize = true,
                Location = new Point(22, 12)
            };
            statusLabel = new Label {
                Text = "准备打包纯净绿色版压缩包（无任何 .bat / .ps1 脚本）...",
                Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular),
                ForeColor = Color.FromArgb(100, 116, 139),
                AutoSize = true,
                Location = new Point(23, 36)
            };
            header.Controls.Add(title);
            header.Controls.Add(statusLabel);
            Controls.Add(header);

            progressBar = new ProgressBar {
                Style = ProgressBarStyle.Marquee,
                MarqueeAnimationSpeed = 25,
                Location = new Point(22, 78),
                Size = new Size(516, 12)
            };
            Controls.Add(progressBar);

            logBox = new TextBox {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.White,
                ForeColor = Color.FromArgb(30, 41, 59),
                Font = new Font("Consolas", 9f, FontStyle.Regular),
                Location = new Point(22, 102),
                Size = new Size(516, 224),
                BorderStyle = BorderStyle.FixedSingle
            };
            Controls.Add(logBox);

            openBtn = new Button {
                Text = "定位生成的压缩包",
                Enabled = false,
                Location = new Point(268, 340),
                Size = new Size(160, 34),
                BackColor = Color.FromArgb(16, 185, 129),
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            openBtn.FlatAppearance.BorderSize = 0;
            openBtn.Click += delegate {
                if (!string.IsNullOrEmpty(outputZipPath) && File.Exists(outputZipPath)) {
                    try { Process.Start("explorer.exe", "/select,\"" + outputZipPath + "\""); } catch (Exception) {}
                }
            };

            closeBtn = new Button {
                Text = "关闭",
                Enabled = false,
                Location = new Point(440, 340),
                Size = new Size(98, 34),
                BackColor = Color.White,
                ForeColor = Color.FromArgb(51, 65, 85),
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            closeBtn.FlatAppearance.BorderSize = 1;
            closeBtn.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            closeBtn.Click += delegate { Close(); };

            Controls.Add(openBtn);
            Controls.Add(closeBtn);

            Shown += delegate {
                ThreadPool.QueueUserWorkItem(delegate { RunAsync(); });
            };
        }

        private void RunAsync() {
            string zipPath;
            string summary;
            bool ok = PackerProgram.ExecutePack(baseDir, delegate(string line) {
                AppendLog(line);
            }, out zipPath, out summary);

            Succeeded = ok;
            outputZipPath = zipPath;
            SafeInvoke(delegate {
                progressBar.Style = ProgressBarStyle.Blocks;
                progressBar.Value = ok ? 100 : 0;
                statusLabel.Text = summary;
                statusLabel.ForeColor = ok ? Color.FromArgb(5, 150, 105) : Color.FromArgb(185, 28, 28);
                openBtn.Enabled = ok;
                closeBtn.Enabled = true;
                AcceptButton = ok ? openBtn : closeBtn;
            });
        }

        private void AppendLog(string line) {
            SafeInvoke(delegate {
                logBox.AppendText(line + "\r\n");
            });
        }

        private void SafeInvoke(Action action) {
            if (IsDisposed || !IsHandleCreated) return;
            try {
                if (InvokeRequired) BeginInvoke(action);
                else action();
            } catch (Exception) {}
        }
    }
}
