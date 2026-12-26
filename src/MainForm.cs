using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace LanFastShare {
    /**
     * @brief 局域网极速快传原生桌面主控窗口与系统托盘管理
     * @details 提供高识别率离线二维码、多物理网卡切换、一键打开网页/目录、
     *          共享目录热切换（支持文件夹拖放）、防火墙检测提权放行及托盘驻留防误关。
     */
    public sealed class MainForm : Form {
        private readonly string baseDir;
        private readonly string dufsExePath;
        private readonly string webDir;
        private readonly int preferredStartPort;
        private readonly bool autoOpenBrowser;
        private readonly Icon appIcon;

        private readonly ProcessSupervisor supervisor = new ProcessSupervisor();
        private InstanceCoordinator coordinator;
        private LanNativeServer nativeServer;
        private DownloadProgressServer downloadServer;

        private string currentSharedDir;
        private int currentPort;
        private int currentDownloadPort;
        private int currentHelperPort;
        private string currentToken;
        private List<LanInterfaceInfo> currentInterfaces = new List<LanInterfaceInfo>();
        private bool allowRealClose;
        private bool shownTrayTip;

        /* 界面控件 */
        private Label statusBadgeLabel;
        private PictureBox qrPictureBox;
        private ComboBox nicComboBox;
        private TextBox urlTextBox;
        private Button copyUrlButton;
        private TextBox sharedDirTextBox;
        private Button firewallButton;
        private Label footerStatusLabel;
        private NotifyIcon trayIcon;
        private ContextMenuStrip trayMenu;
        private Bitmap currentQrBitmap;

        /**
         * @brief 构造主控窗体
         * @param[in] baseDir         程序所在根目录
         * @param[in] initialShared   初始共享目录
         * @param[in] preferredPort   期望起始监听端口
         * @param[in] openBrowserInit 启动就绪后是否自动打开系统默认浏览器
         * @param[in] icon            程序图标
         */
        public MainForm(string baseDir, string initialShared, int preferredPort, bool openBrowserInit, Icon icon) {
            this.baseDir = baseDir;
            this.dufsExePath = Path.Combine(baseDir, "bin", "dufs.exe");
            this.webDir = Path.Combine(baseDir, "web");
            this.currentSharedDir = initialShared;
            this.preferredStartPort = preferredPort > 0 ? preferredPort : 5000;
            this.autoOpenBrowser = openBrowserInit;
            this.appIcon = icon;

            BuildUI();
            BuildTrayIcon();

            Shown += OnMainFormShown;
            FormClosing += OnMainFormClosing;
            DragEnter += OnFormDragEnter;
            DragDrop += OnFormDragDrop;
        }

        /* ---------- 界面布局构建 ---------- */

        private void BuildUI() {
            Text = "局域网极速快传 (LAN Fast Share)";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(244, 246, 250);
            Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
            ClientSize = new Size(712, 430);
            AllowDrop = true;
            DoubleBuffered = true;
            if (appIcon != null) Icon = appIcon;

            /* 顶部品牌与状态栏 */
            var topBar = new Panel {
                BackColor = Color.White,
                Location = new Point(0, 0),
                Size = new Size(712, 66)
            };
            topBar.Paint += delegate(object s, PaintEventArgs e) {
                using (var pen = new Pen(Color.FromArgb(226, 232, 240))) {
                    e.Graphics.DrawLine(pen, 0, topBar.Height - 1, topBar.Width, topBar.Height - 1);
                }
            };

            if (appIcon != null) {
                var logoBox = new PictureBox {
                    Image = appIcon.ToBitmap(),
                    SizeMode = PictureBoxSizeMode.Zoom,
                    Location = new Point(22, 15),
                    Size = new Size(36, 36)
                };
                topBar.Controls.Add(logoBox);
            }

            var titleLbl = new Label {
                Text = "局域网极速快传",
                Font = new Font("Microsoft YaHei UI", 13f, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                AutoSize = true,
                Location = new Point(68, 13)
            };
            var subTitleLbl = new Label {
                Text = "免装 App · 高速直传 · 断点续传 · 本机物理极速复制",
                Font = new Font("Microsoft YaHei UI", 8.25f, FontStyle.Regular),
                ForeColor = Color.FromArgb(100, 116, 139),
                AutoSize = true,
                Location = new Point(69, 39)
            };

            statusBadgeLabel = new Label {
                Text = "● 正在启动...",
                Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
                ForeColor = Color.FromArgb(217, 119, 6),
                BackColor = Color.FromArgb(254, 243, 199),
                TextAlign = ContentAlignment.MiddleCenter,
                Location = new Point(552, 19),
                Size = new Size(138, 28)
            };

            topBar.Controls.Add(titleLbl);
            topBar.Controls.Add(subTitleLbl);
            topBar.Controls.Add(statusBadgeLabel);
            Controls.Add(topBar);

            /* 左侧二维码卡片 */
            var qrCard = CreateCard(new Point(22, 84), new Size(248, 294));
            var qrTitle = new Label {
                Text = "手机扫码秒连",
                Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
                ForeColor = Color.FromArgb(15, 23, 42),
                TextAlign = ContentAlignment.MiddleCenter,
                Location = new Point(12, 12),
                Size = new Size(224, 24)
            };
            qrPictureBox = new PictureBox {
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                SizeMode = PictureBoxSizeMode.Zoom,
                Location = new Point(19, 42),
                Size = new Size(210, 210),
                Cursor = Cursors.Hand
            };
            qrPictureBox.Click += delegate { CopySelectedUrl(); };

            var qrTip = new Label {
                Text = "连接同一 Wi-Fi，用相机或微信扫一扫\n点击二维码可复制当前网址",
                Font = new Font("Microsoft YaHei UI", 8f, FontStyle.Regular),
                ForeColor = Color.FromArgb(100, 116, 139),
                TextAlign = ContentAlignment.MiddleCenter,
                Location = new Point(12, 256),
                Size = new Size(224, 32)
            };
            qrCard.Controls.Add(qrTitle);
            qrCard.Controls.Add(qrPictureBox);
            qrCard.Controls.Add(qrTip);
            Controls.Add(qrCard);

            /* 右侧信息与控制卡片 */
            var rightCard = CreateCard(new Point(286, 84), new Size(404, 294));

            var nicLbl = new Label {
                Text = "物理网卡与访问地址（自动过滤虚拟网卡/VPN）",
                Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold),
                ForeColor = Color.FromArgb(71, 85, 105),
                Location = new Point(18, 14),
                Size = new Size(368, 20)
            };
            nicComboBox = new ComboBox {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Location = new Point(18, 36),
                Size = new Size(368, 28),
                Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular)
            };
            nicComboBox.SelectedIndexChanged += OnNicSelectionChanged;

            urlTextBox = new TextBox {
                ReadOnly = true,
                Location = new Point(18, 74),
                Size = new Size(276, 28),
                BackColor = Color.FromArgb(241, 245, 249),
                ForeColor = Color.FromArgb(37, 99, 235),
                Font = new Font("Consolas", 11f, FontStyle.Bold),
                BorderStyle = BorderStyle.FixedSingle
            };
            copyUrlButton = CreateButton("复制链接", new Point(302, 73), new Size(84, 29),
                Color.FromArgb(37, 99, 235), Color.White, false);
            copyUrlButton.Click += delegate { CopySelectedUrl(); };

            var dirLbl = new Label {
                Text = "当前共享目录（支持将任意文件夹直接拖放到本窗口切换）",
                Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold),
                ForeColor = Color.FromArgb(71, 85, 105),
                Location = new Point(18, 114),
                Size = new Size(368, 20)
            };
            sharedDirTextBox = new TextBox {
                ReadOnly = true,
                Text = currentSharedDir,
                Location = new Point(18, 136),
                Size = new Size(232, 26),
                BackColor = Color.FromArgb(248, 250, 252),
                ForeColor = Color.FromArgb(30, 41, 59),
                BorderStyle = BorderStyle.FixedSingle
            };
            var btnOpenDir = CreateButton("打开", new Point(256, 135), new Size(62, 27),
                Color.White, Color.FromArgb(30, 41, 59), true);
            btnOpenDir.Click += delegate { OpenSharedFolder(); };

            var btnSwitchDir = CreateButton("切换...", new Point(324, 135), new Size(62, 27),
                Color.White, Color.FromArgb(37, 99, 235), true);
            btnSwitchDir.Click += delegate { BrowseAndSwitchSharedFolder(); };

            /* 分隔线 */
            var sep = new Panel {
                BackColor = Color.FromArgb(226, 232, 240),
                Location = new Point(18, 178),
                Size = new Size(368, 1)
            };

            /* 主操作按钮网格 */
            var btnOpenWeb = CreateButton("打开网页端", new Point(18, 194), new Size(178, 38),
                Color.FromArgb(37, 99, 235), Color.White, false);
            btnOpenWeb.Click += delegate { OpenWebInBrowser(); };

            firewallButton = CreateButton("检测防火墙...", new Point(208, 194), new Size(178, 38),
                Color.White, Color.FromArgb(30, 41, 59), true);
            firewallButton.Click += delegate { HandleFirewallClick(); };

            var btnHideTray = CreateButton("隐藏到托盘", new Point(18, 242), new Size(116, 34),
                Color.White, Color.FromArgb(71, 85, 105), true);
            btnHideTray.Click += delegate { HideToTray(); };

            var btnRestart = CreateButton("刷新网络/重启", new Point(144, 242), new Size(116, 34),
                Color.White, Color.FromArgb(217, 119, 6), true);
            btnRestart.Click += delegate { RestartCoreServices(currentSharedDir, false); };

            var btnExit = CreateButton("停止并退出", new Point(270, 242), new Size(116, 34),
                Color.FromArgb(254, 242, 242), Color.FromArgb(185, 28, 28), true);
            btnExit.FlatAppearance.BorderColor = Color.FromArgb(252, 165, 165);
            btnExit.Click += delegate { ExitApplication(); };

            rightCard.Controls.Add(nicLbl);
            rightCard.Controls.Add(nicComboBox);
            rightCard.Controls.Add(urlTextBox);
            rightCard.Controls.Add(copyUrlButton);
            rightCard.Controls.Add(dirLbl);
            rightCard.Controls.Add(sharedDirTextBox);
            rightCard.Controls.Add(btnOpenDir);
            rightCard.Controls.Add(btnSwitchDir);
            rightCard.Controls.Add(sep);
            rightCard.Controls.Add(btnOpenWeb);
            rightCard.Controls.Add(firewallButton);
            rightCard.Controls.Add(btnHideTray);
            rightCard.Controls.Add(btnRestart);
            rightCard.Controls.Add(btnExit);
            Controls.Add(rightCard);

            /* 底部状态栏 */
            var footerPanel = new Panel {
                BackColor = Color.White,
                Location = new Point(0, 394),
                Size = new Size(712, 36)
            };
            footerPanel.Paint += delegate(object s, PaintEventArgs e) {
                using (var pen = new Pen(Color.FromArgb(226, 232, 240))) {
                    e.Graphics.DrawLine(pen, 0, 0, footerPanel.Width, 0);
                }
            };
            footerStatusLabel = new Label {
                Text = "正在初始化局域网极速引擎...",
                Font = new Font("Microsoft YaHei UI", 8.25f, FontStyle.Regular),
                ForeColor = Color.FromArgb(100, 116, 139),
                Location = new Point(22, 9),
                Size = new Size(668, 20),
                AutoEllipsis = true
            };
            footerPanel.Controls.Add(footerStatusLabel);
            Controls.Add(footerPanel);
        }

        private void BuildTrayIcon() {
            trayMenu = new ContextMenuStrip();
            var itemShow = new ToolStripMenuItem("显示主控面板", null, delegate { RestoreFromTray(); });
            itemShow.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            var itemWeb = new ToolStripMenuItem("打开网页端", null, delegate { OpenWebInBrowser(); });
            var itemCopy = new ToolStripMenuItem("复制访问链接", null, delegate { CopySelectedUrl(); });
            var itemFolder = new ToolStripMenuItem("打开共享文件夹", null, delegate { OpenSharedFolder(); });
            var itemRestart = new ToolStripMenuItem("重启服务", null, delegate { RestartCoreServices(currentSharedDir, false); });
            var itemExit = new ToolStripMenuItem("退出并停止服务", null, delegate { ExitApplication(); });

            trayMenu.Items.Add(itemShow);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(itemWeb);
            trayMenu.Items.Add(itemCopy);
            trayMenu.Items.Add(itemFolder);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(itemRestart);
            trayMenu.Items.Add(itemExit);

            trayIcon = new NotifyIcon {
                Text = "局域网极速快传",
                Icon = appIcon ?? SystemIcons.Application,
                ContextMenuStrip = trayMenu,
                Visible = true
            };
            trayIcon.DoubleClick += delegate { RestoreFromTray(); };
        }

        private static Panel CreateCard(Point loc, Size size) {
            var p = new Panel {
                BackColor = Color.White,
                Location = loc,
                Size = size
            };
            p.Paint += delegate(object s, PaintEventArgs e) {
                using (var pen = new Pen(Color.FromArgb(226, 232, 240))) {
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
                }
            };
            return p;
        }

        private static Button CreateButton(string text, Point loc, Size size, Color back, Color fore, bool bordered) {
            var btn = new Button {
                Text = text,
                Location = loc,
                Size = size,
                BackColor = back,
                ForeColor = fore,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = bordered ? 1 : 0;
            if (bordered) btn.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            return btn;
        }

        /* ---------- 生命周期与核心服务启停 ---------- */

        private void OnMainFormShown(object sender, EventArgs e) {
            coordinator = new InstanceCoordinator(
                delegate { SafeInvoke(new Action(RestoreFromTray)); },
                delegate { SafeInvoke(new Action(ExitApplication)); }
            );
            coordinator.StartControlListener();

            bool started = RestartCoreServices(currentSharedDir, autoOpenBrowser);
            if (started) {
                ThreadPool.QueueUserWorkItem(delegate { RefreshFirewallStatus(); });
            }
        }

        private bool RestartCoreServices(string targetSharedDir, bool openBrowserAfterStart) {
            try {
                if (!Directory.Exists(targetSharedDir)) {
                    Directory.CreateDirectory(targetSharedDir);
                }
                currentSharedDir = Path.GetFullPath(targetSharedDir);
                sharedDirTextBox.Text = currentSharedDir;

                SetStatus("● 正在启动...", Color.FromArgb(217, 119, 6), Color.FromArgb(254, 243, 199));

                /* 停止现有服务组件 */
                StopCoreServices();

                /* 分配可用主端口、下载进度通道端口（优先复用防火墙已放行 5000-5050 段）与回环辅助端口 */
                currentPort = NetworkScanner.FindAvailablePort(preferredStartPort, 50);
                currentDownloadPort = FindDownloadPort(currentPort);
                currentHelperPort = NetworkScanner.FindAvailablePort(Math.Max(currentPort + 50, currentDownloadPort + 1), 50);
                currentToken = InstanceCoordinator.GenerateRandomToken();

                /* 毫秒级识别真实物理网卡 */
                currentInterfaces = NetworkScanner.GetPhysicalLanInterfaces(currentPort);
                if (currentInterfaces.Count == 0) {
                    currentInterfaces.Add(new LanInterfaceInfo {
                        Name = "仅本机回环（未检测到局域网）",
                        Ip = "127.0.0.1",
                        Url = "http://127.0.0.1:" + currentPort,
                        IsPrimary = true
                    });
                }

                /* 写入 web/server-info.json 供前端精准映射二维码与本机辅助鉴权 */
                WriteServerInfoJson();

                /* 进程内直接启动本机 CopyFileEx 物理极速复制辅助服务 */
                nativeServer = new LanNativeServer(currentSharedDir, currentPort, currentHelperPort, currentToken);
                nativeServer.Start();

                /* 进程内启动全网卡大文件下载进度追踪通道 */
                downloadServer = new DownloadProgressServer(currentSharedDir, currentPort, currentDownloadPort);
                downloadServer.Start();

                /* 隐藏黑框启动 dufs.exe 并通过 Job Object 绑定生命周期 */
                supervisor.StartDufs(dufsExePath, currentSharedDir, webDir, currentPort);

                /* 刷新界面网卡下拉列表与二维码 */
                PopulateInterfaces();

                /* 登记实例状态快照供二次双击检测 */
                string primaryUrl = currentInterfaces[0].Url;
                int selfPid = Process.GetCurrentProcess().Id;
                int dufsPid = supervisor.DufsPid;
                coordinator.WriteState(new RunningInstanceInfo {
                    pid = selfPid,
                    start_ticks = InstanceCoordinator.TryGetProcessStartTicks(selfPid),
                    exe_path = Application.ExecutablePath,
                    shared_dir = currentSharedDir,
                    dufs_pid = dufsPid,
                    dufs_start_ticks = InstanceCoordinator.TryGetProcessStartTicks(dufsPid),
                    dufs_port = currentPort,
                    download_port = currentDownloadPort,
                    helper_port = currentHelperPort,
                    primary_url = primaryUrl,
                    local_url = "http://127.0.0.1:" + currentPort
                });

                SetStatus("● 服务运行中", Color.FromArgb(22, 163, 74), Color.FromArgb(220, 252, 231));
                footerStatusLabel.Text = string.Format(
                    "主端口：{0}  |  下载进度通道：{1}  |  本机直拷：{2}  |  拖放文件夹可热切换目录",
                    currentPort, currentDownloadPort, currentHelperPort
                );
                trayIcon.Text = TruncateTrayText("局域网极速快传 - " + primaryUrl);

                if (openBrowserAfterStart) {
                    ThreadPool.QueueUserWorkItem(delegate { WaitAndOpenBrowser(currentPort); });
                }
                return true;
            } catch (Exception ex) {
                SetStatus("● 启动失败", Color.FromArgb(185, 28, 28), Color.FromArgb(254, 226, 226));
                footerStatusLabel.Text = "启动异常：" + ex.Message;
                MessageBox.Show(this, "启动局域网快传服务失败：\n\n" + ex.Message,
                    "启动错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        private void StopCoreServices() {
            if (downloadServer != null) {
                try { downloadServer.Stop(); } catch (Exception) {}
                downloadServer = null;
            }
            if (nativeServer != null) {
                try { nativeServer.Stop(); } catch (Exception) {}
                nativeServer = null;
            }
            supervisor.StopDufs();
        }

        private static int FindDownloadPort(int dufsPort) {
            /* 优先复用 5000-5050 已放行防火墙端口区间 */
            for (int p = dufsPort + 1; p <= 5049; p++) {
                if (NetworkScanner.IsPortAvailable(p)) return p;
            }
            return NetworkScanner.FindAvailablePort(dufsPort + 100, 50);
        }

        private void WriteServerInfoJson() {
            var allUrls = new List<string>();
            var ifList = new List<object>();
            for (int i = 0; i < currentInterfaces.Count; i++) {
                LanInterfaceInfo item = currentInterfaces[i];
                allUrls.Add(item.Url);
                ifList.Add(new {
                    name = item.Name,
                    ip = item.Ip,
                    url = item.Url,
                    is_primary = item.IsPrimary
                });
            }

            var payload = new {
                primary_ip = currentInterfaces[0].Ip,
                port = currentPort,
                download_port = currentDownloadPort,
                helper_port = currentHelperPort,
                primary_url = currentInterfaces[0].Url,
                local_url = "http://127.0.0.1:" + currentHelperPort,
                local_token = currentToken,
                all_urls = allUrls,
                interfaces = ifList
            };

            var serializer = new JavaScriptSerializer();
            string json = serializer.Serialize(payload);
            string infoPath = Path.Combine(webDir, "server-info.json");
            File.WriteAllText(infoPath, json, new UTF8Encoding(false));
        }

        private void PopulateInterfaces() {
            nicComboBox.BeginUpdate();
            try {
                nicComboBox.Items.Clear();
                for (int i = 0; i < currentInterfaces.Count; i++) {
                    nicComboBox.Items.Add(currentInterfaces[i]);
                }
                if (nicComboBox.Items.Count > 0) nicComboBox.SelectedIndex = 0;
            } finally {
                nicComboBox.EndUpdate();
            }
            UpdateSelectedEndpointVisual();
        }

        private void OnNicSelectionChanged(object sender, EventArgs e) {
            UpdateSelectedEndpointVisual();
        }

        private void UpdateSelectedEndpointVisual() {
            LanInterfaceInfo selected = nicComboBox.SelectedItem as LanInterfaceInfo;
            string url = selected != null ? selected.Url : ("http://127.0.0.1:" + currentPort);
            urlTextBox.Text = url;

            try {
                Bitmap newBmp = QrCodeGenerator.RenderBitmap(url, 210, 4);
                Bitmap oldBmp = currentQrBitmap;
                currentQrBitmap = newBmp;
                qrPictureBox.Image = newBmp;
                if (oldBmp != null) oldBmp.Dispose();
            } catch (Exception) {
                qrPictureBox.Image = null;
            }
        }

        private void SetStatus(string text, Color fore, Color back) {
            statusBadgeLabel.Text = text;
            statusBadgeLabel.ForeColor = fore;
            statusBadgeLabel.BackColor = back;
        }

        /* ---------- 用户交互操作 ---------- */

        private void CopySelectedUrl() {
            if (string.IsNullOrEmpty(urlTextBox.Text)) return;
            try {
                Clipboard.SetText(urlTextBox.Text);
                string orig = copyUrlButton.Text;
                copyUrlButton.Text = "已复制 ✓";
                copyUrlButton.BackColor = Color.FromArgb(22, 163, 74);
                var timer = new System.Windows.Forms.Timer { Interval = 1400 };
                timer.Tick += delegate {
                    timer.Stop();
                    timer.Dispose();
                    if (!IsDisposed) {
                        copyUrlButton.Text = orig;
                        copyUrlButton.BackColor = Color.FromArgb(37, 99, 235);
                    }
                };
                timer.Start();
            } catch (Exception) {}
        }

        private void OpenWebInBrowser() {
            string localUrl = "http://127.0.0.1:" + currentPort;
            try { Process.Start(localUrl); } catch (Exception) {}
        }

        private void WaitAndOpenBrowser(int port) {
            for (int i = 0; i < 60; i++) {
                if (NetworkScanner.IsPortListening(port, 120)) break;
                Thread.Sleep(100);
            }
            try { Process.Start("http://127.0.0.1:" + port); } catch (Exception) {}
        }

        private void OpenSharedFolder() {
            try {
                if (!Directory.Exists(currentSharedDir)) Directory.CreateDirectory(currentSharedDir);
                Process.Start("explorer.exe", "\"" + currentSharedDir + "\"");
            } catch (Exception) {}
        }

        private void BrowseAndSwitchSharedFolder() {
            using (var dlg = new FolderBrowserDialog()) {
                dlg.Description = "选择新的局域网共享目录（选择后立即热切换）";
                dlg.SelectedPath = currentSharedDir;
                if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dlg.SelectedPath)) {
                    RestartCoreServices(dlg.SelectedPath, false);
                }
            }
        }

        private void OnFormDragEnter(object sender, DragEventArgs e) {
            if (e.Data.GetDataPresent(DataFormats.FileDrop)) {
                string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (paths != null && paths.Length > 0 && Directory.Exists(paths[0])) {
                    e.Effect = DragDropEffects.Link;
                    return;
                }
            }
            e.Effect = DragDropEffects.None;
        }

        private void OnFormDragDrop(object sender, DragEventArgs e) {
            string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths != null && paths.Length > 0 && Directory.Exists(paths[0])) {
                RestartCoreServices(paths[0], false);
            }
        }

        private void RefreshFirewallStatus() {
            bool configured = FirewallHelper.AreRulesConfigured();
            SafeInvoke(delegate {
                if (configured) {
                    firewallButton.Text = "防火墙已放行 ✓";
                    firewallButton.ForeColor = Color.FromArgb(22, 163, 74);
                    firewallButton.FlatAppearance.BorderColor = Color.FromArgb(134, 239, 172);
                    firewallButton.BackColor = Color.FromArgb(240, 253, 244);
                } else {
                    firewallButton.Text = "一键放行防火墙";
                    firewallButton.ForeColor = Color.FromArgb(180, 83, 9);
                    firewallButton.FlatAppearance.BorderColor = Color.FromArgb(252, 211, 77);
                    firewallButton.BackColor = Color.FromArgb(254, 249, 195);
                }
            });
        }

        private void HandleFirewallClick() {
            firewallButton.Enabled = false;
            firewallButton.Text = "正在配置...";
            ThreadPool.QueueUserWorkItem(delegate {
                bool ok;
                if (FirewallHelper.IsAdministrator()) {
                    string msg;
                    ok = FirewallHelper.ApplyRulesAsAdmin(dufsExePath, Application.ExecutablePath, out msg);
                    SafeInvoke(delegate {
                        MessageBox.Show(this, msg, ok ? "防火墙配置成功" : "防火墙配置提示",
                            MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                    });
                } else {
                    ok = FirewallHelper.RequestElevationAndApply(Application.ExecutablePath);
                }
                SafeInvoke(delegate { firewallButton.Enabled = true; });
                RefreshFirewallStatus();
            });
        }

        /* ---------- 系统托盘控制 ---------- */

        private void HideToTray() {
            Hide();
            if (!shownTrayTip && trayIcon != null) {
                shownTrayTip = true;
                trayIcon.ShowBalloonTip(2500, "局域网极速快传仍在后台运行",
                    "双击右下角托盘图标可恢复窗口；再次双击 EXE 可打开或强制重启服务。", ToolTipIcon.Info);
            }
        }

        private void RestoreFromTray() {
            Show();
            WindowState = FormWindowState.Normal;
            BringToFront();
            Activate();
        }

        private void OnMainFormClosing(object sender, FormClosingEventArgs e) {
            if (!allowRealClose && e.CloseReason == CloseReason.UserClosing) {
                e.Cancel = true;
                HideToTray();
                return;
            }
            CleanupAndRelease();
        }

        private void ExitApplication() {
            allowRealClose = true;
            CleanupAndRelease();
            Close();
            Application.Exit();
        }

        private void CleanupAndRelease() {
            StopCoreServices();
            if (coordinator != null) {
                coordinator.ClearStateIfOwner(Process.GetCurrentProcess().Id);
                coordinator.Dispose();
                coordinator = null;
            }
            if (trayIcon != null) {
                trayIcon.Visible = false;
                trayIcon.Dispose();
                trayIcon = null;
            }
            supervisor.Dispose();
            if (currentQrBitmap != null) {
                currentQrBitmap.Dispose();
                currentQrBitmap = null;
            }
        }

        private void SafeInvoke(Action action) {
            if (IsDisposed || !IsHandleCreated) return;
            try {
                if (InvokeRequired) BeginInvoke(action);
                else action();
            } catch (Exception) {}
        }

        private static string TruncateTrayText(string text) {
            /* Windows NotifyIcon.Text 最长限制 63 字符 */
            if (string.IsNullOrEmpty(text)) return "局域网极速快传";
            return text.Length > 63 ? text.Substring(0, 63) : text;
        }
    }
}
