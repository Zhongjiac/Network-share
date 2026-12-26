using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace LanFastShare {
    /**
     * @brief 启动局域网快传.exe 程序主入口
     * @details 支持参数：
     *          - [目录路径]        指定共享目录（支持文件夹直接拖拽至 exe 图标）
     *          - --check           纯环境自检模式（输出物理网卡与二维码矩阵信息，不占端口）
     *          - --setup-firewall  以管理员权限配置 Windows 防火墙入站规则
     *          - --stop            无弹窗停止当前已运行服务
     *          - --restart         无弹窗强制关闭旧服务并立即重启新服务
     *          - --no-browser      启动后不自动打开系统默认浏览器
     *          - --port <端口>     指定期望起始监听端口（默认 5000）
     */
    public static class Program {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        public static int Main(string[] args) {
            try { SetProcessDPIAware(); } catch (Exception) {}
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string baseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            string dufsExe = Path.Combine(baseDir, "bin", "dufs.exe");
            string webDir = Path.Combine(baseDir, "web");
            string defaultShared = Path.Combine(baseDir, "shared_files");

            bool flagCheck = false;
            bool flagFirewall = false;
            bool flagStop = false;
            bool flagRestart = false;
            bool flagNoBrowser = false;
            bool flagSilent = false;
            int preferredPort = 5000;
            string requestedSharedDir = null;

            for (int i = 0; i < args.Length; i++) {
                string a = args[i];
                if (a.Equals("--check", StringComparison.OrdinalIgnoreCase)) flagCheck = true;
                else if (a.Equals("--setup-firewall", StringComparison.OrdinalIgnoreCase)) flagFirewall = true;
                else if (a.Equals("--stop", StringComparison.OrdinalIgnoreCase)) flagStop = true;
                else if (a.Equals("--restart", StringComparison.OrdinalIgnoreCase)) flagRestart = true;
                else if (a.Equals("--no-browser", StringComparison.OrdinalIgnoreCase)) flagNoBrowser = true;
                else if (a.Equals("--silent", StringComparison.OrdinalIgnoreCase)) flagSilent = true;
                else if (a.Equals("--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) {
                    int parsed;
                    if (int.TryParse(args[++i], out parsed) && parsed > 0 && parsed <= 65535) preferredPort = parsed;
                } else if (!a.StartsWith("--", StringComparison.Ordinal) && Directory.Exists(a)) {
                    requestedSharedDir = Path.GetFullPath(a);
                }
            }

            /* 1. 管理员防火墙配置分支 */
            if (flagFirewall) {
                if (!FirewallHelper.IsAdministrator()) {
                    bool ok = FirewallHelper.RequestElevationAndApply(Application.ExecutablePath);
                    return ok ? 0 : 1;
                }
                string msg;
                bool success = FirewallHelper.ApplyRulesAsAdmin(dufsExe, Application.ExecutablePath, out msg);
                if (!flagSilent) {
                    MessageBox.Show(msg, success ? "防火墙规则配置成功" : "防火墙规则配置提示",
                        MessageBoxButtons.OK, success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                }
                return success ? 0 : 1;
            }

            /* 2. 停止已有服务分支 */
            if (flagStop) {
                int selfPid = Process.GetCurrentProcess().Id;
                InstanceCoordinator.RunWithStartupLock(5000, delegate {
                    RunningInstanceInfo running = InstanceCoordinator.DetectRunningInstance(baseDir, selfPid);
                    if (running != null) {
                        InstanceCoordinator.StopExistingInstance(running, baseDir);
                    }
                });
                return 0;
            }

            /* 3. 自检分支 (--check) */
            if (flagCheck) {
                return RunSelfCheck(baseDir, dufsExe, webDir, preferredPort);
            }

            /* 4. 校验核心资产完整性 */
            if (!File.Exists(dufsExe) || !Directory.Exists(webDir)) {
                MessageBox.Show(
                    "未检测到核心运行资产（bin\\dufs.exe 或 web\\ 目录）。\n\n请确认您已完整解压便携发行包后再双击运行！",
                    "局域网极速快传 - 缺少运行文件",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error
                );
                return 1;
            }

            Icon appIcon = null;
            try { appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) {}

            /* 5. 单实例检测与冲突接管（直接打开 / 强制关闭并重启 / 仅停止） */
            bool shouldContinueStart = true;
            int currentPid = Process.GetCurrentProcess().Id;
            InstanceCoordinator.RunWithStartupLock(5000, delegate {
                RunningInstanceInfo existing = InstanceCoordinator.DetectRunningInstance(baseDir, currentPid);
                if (existing == null) return;

                if (flagRestart) {
                    InstanceCoordinator.StopExistingInstance(existing, baseDir);
                    return;
                }

                using (var dlg = new ConflictDialog(existing, requestedSharedDir, appIcon)) {
                    dlg.ShowDialog();
                    switch (dlg.SelectedAction) {
                        case ConflictAction.OpenExisting:
                            InstanceCoordinator.SendActivate(existing);
                            string openUrl = string.IsNullOrEmpty(existing.local_url)
                                ? ("http://127.0.0.1:" + (existing.dufs_port > 0 ? existing.dufs_port : 5000))
                                : existing.local_url;
                            try { Process.Start(openUrl); } catch (Exception) {}
                            shouldContinueStart = false;
                            break;
                        case ConflictAction.ForceRestart:
                            InstanceCoordinator.StopExistingInstance(existing, baseDir);
                            shouldContinueStart = true;
                            break;
                        case ConflictAction.StopOnly:
                            InstanceCoordinator.StopExistingInstance(existing, baseDir);
                            shouldContinueStart = false;
                            break;
                        default:
                            shouldContinueStart = false;
                            break;
                    }
                }
            });

            if (!shouldContinueStart) return 0;

            /* 6. 启动原生桌面主控面板与核心服务 */
            string finalSharedDir = !string.IsNullOrEmpty(requestedSharedDir) ? requestedSharedDir : defaultShared;
            if (!Directory.Exists(finalSharedDir)) {
                try { Directory.CreateDirectory(finalSharedDir); } catch (Exception) {}
            }

            using (var mainForm = new MainForm(baseDir, finalSharedDir, preferredPort, !flagNoBrowser, appIcon)) {
                Application.Run(mainForm);
            }
            return 0;
        }

        private static int RunSelfCheck(string baseDir, string dufsExe, string webDir, int preferredPort) {
            var report = new StringBuilder();
            bool ok = true;
            report.AppendLine("[LAN Fast Share Self-Check]");
            report.AppendLine("BaseDir: " + baseDir);
            report.AppendLine("DufsExists: " + File.Exists(dufsExe));
            report.AppendLine("WebExists: " + Directory.Exists(webDir));
            if (!File.Exists(dufsExe) || !Directory.Exists(webDir)) ok = false;

            int port = NetworkScanner.FindAvailablePort(preferredPort, 50);
            List<LanInterfaceInfo> ifs = NetworkScanner.GetPhysicalLanInterfaces(port);
            report.AppendLine("SelectedPort: " + port);
            report.AppendLine("InterfaceCount: " + ifs.Count);
            for (int i = 0; i < ifs.Count; i++) {
                report.AppendLine(string.Format("  NIC[{0}]: {1} ({2}) primary={3}", i, ifs[i].Name, ifs[i].Ip, ifs[i].IsPrimary));
            }

            string testUrl = ifs.Count > 0 ? ifs[0].Url : ("http://127.0.0.1:" + port);
            bool[,] qr = QrCodeGenerator.EncodeMatrix(testUrl);
            report.AppendLine("QrMatrixSize: " + qr.GetLength(0) + "x" + qr.GetLength(1));

            RunningInstanceInfo running = InstanceCoordinator.DetectRunningInstance(baseDir, Process.GetCurrentProcess().Id);
            report.AppendLine("RunningInstanceDetected: " + (running != null));
            report.AppendLine("Status: " + (ok ? "OK" : "FAIL"));

            string outFile = Path.Combine(baseDir, "self_check_result.txt");
            try { File.WriteAllText(outFile, report.ToString(), new UTF8Encoding(false)); } catch (Exception) {}
            try { Console.Write(report.ToString()); } catch (Exception) {}
            return ok ? 0 : 1;
        }
    }
}
