using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;

namespace LanFastShare {
    /**
     * @brief Windows 防火墙入站规则状态检测与一键 UAC 管理员提权放行助手
     * @details 管理三条规则：
     *          1. LAN-Fast-Share-Dufs (bin\dufs.exe)
     *          2. LAN-Fast-Share-App  (启动局域网快传.exe，承载下载进度通道)
     *          3. LAN-Fast-Share-Port-5000 (TCP 5000-5050 完整端口段)
     */
    public static class FirewallHelper {
        private const string DufsRuleName = "LAN-Fast-Share-Dufs";
        private const string AppRuleName = "LAN-Fast-Share-App";
        private const string PortRuleName = "LAN-Fast-Share-Port-5000";

        /**
         * @brief 判断当前进程是否已具备管理员权限
         * @return 具备管理员权限返回 true，否则返回 false
         */
        public static bool IsAdministrator() {
            try {
                var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            } catch (Exception) {
                return false;
            }
        }

        /**
         * @brief 严格检测防火墙入站规则是否完整覆盖核心引擎、主程序及 TCP 5000-5050 端口段
         * @return 三项条件全部满足返回 true；若存在旧版单端口 5000 规则则返回 false 提醒更新
         */
        public static bool AreRulesConfigured() {
            string portOutput;
            if (!TryGetRuleOutput(PortRuleName, out portOutput)) return false;
            if (!portOutput.Contains("5000-5050")) return false;
            string dufsOutput;
            if (!TryGetRuleOutput(DufsRuleName, out dufsOutput)) return false;
            string appOutput;
            if (!TryGetRuleOutput(AppRuleName, out appOutput)) return false;
            return true;
        }

        private static bool TryGetRuleOutput(string ruleName, out string output) {
            output = "";
            try {
                var psi = new ProcessStartInfo {
                    FileName = "netsh.exe",
                    Arguments = "advfirewall firewall show rule name=\"" + ruleName + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (Process p = Process.Start(psi)) {
                    if (p == null) return false;
                    output = p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(3000)) {
                        try { p.Kill(); } catch (Exception) {}
                        return false;
                    }
                    return p.ExitCode == 0;
                }
            } catch (Exception) {
                return false;
            }
        }

        /**
         * @brief 在管理员权限下写入全部防火墙入站规则（dufs.exe + 主程序 exe + TCP 5000-5050）
         * @param[in]  dufsExePath 当前目录 bin\dufs.exe 绝对路径
         * @param[in]  appExePath  当前目录 启动局域网快传.exe 绝对路径
         * @param[out] message     配置结果说明文本
         * @return 全部规则均添加成功返回 true，否则返回 false
         */
        public static bool ApplyRulesAsAdmin(string dufsExePath, string appExePath, out string message) {
            var sb = new StringBuilder();

            RunNetsh("advfirewall firewall delete rule name=\"" + DufsRuleName + "\"");
            int r1 = RunNetsh(string.Format(
                "advfirewall firewall add rule name=\"{0}\" dir=in action=allow program=\"{1}\" enable=yes profile=any description=\"局域网极速快传核心引擎\"",
                DufsRuleName, dufsExePath
            ));
            bool ok1 = (r1 == 0);
            sb.AppendLine(ok1 ? "✓ 核心引擎 dufs.exe 入站规则已放行" : "× 核心引擎规则添加失败（退出码 " + r1 + "）");

            RunNetsh("advfirewall firewall delete rule name=\"" + AppRuleName + "\"");
            int r2 = RunNetsh(string.Format(
                "advfirewall firewall add rule name=\"{0}\" dir=in action=allow program=\"{1}\" enable=yes profile=any description=\"局域网极速快传主程序(含下载进度通道)\"",
                AppRuleName, appExePath
            ));
            bool ok2 = (r2 == 0);
            sb.AppendLine(ok2 ? "✓ 主程序 启动局域网快传.exe 入站规则已放行" : "× 主程序规则添加失败（退出码 " + r2 + "）");

            RunNetsh("advfirewall firewall delete rule name=\"" + PortRuleName + "\"");
            int r3 = RunNetsh(string.Format(
                "advfirewall firewall add rule name=\"{0}\" dir=in action=allow protocol=TCP localport=5000-5050 enable=yes profile=any description=\"局域网极速快传TCP端口段(含下载进度通道与顺延)\"",
                PortRuleName
            ));
            bool ok3 = (r3 == 0);
            sb.AppendLine(ok3 ? "✓ TCP 端口段 5000-5050 入站规则已放行" : "× 端口段规则添加失败（退出码 " + r3 + "）");

            message = sb.ToString().Trim();
            return ok1 && ok2 && ok3;
        }

        /**
         * @brief 请求 UAC 管理员提权运行自身 --setup-firewall 参数并等待完成
         * @param[in] exePath 当前主程序 exe 完整路径
         * @return 提权子进程成功退出返回 true，用户取消或失败返回 false
         */
        public static bool RequestElevationAndApply(string exePath) {
            try {
                var psi = new ProcessStartInfo {
                    FileName = exePath,
                    Arguments = "--setup-firewall",
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = Path.GetDirectoryName(exePath)
                };
                using (Process p = Process.Start(psi)) {
                    if (p == null) return false;
                    p.WaitForExit(30000);
                    return p.ExitCode == 0;
                }
            } catch (Exception) {
                return false;
            }
        }

        private static int RunNetsh(string arguments) {
            try {
                var psi = new ProcessStartInfo {
                    FileName = "netsh.exe",
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (Process p = Process.Start(psi)) {
                    if (p == null) return -1;
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(5000);
                    return p.ExitCode;
                }
            } catch (Exception) {
                return -1;
            }
        }
    }
}
