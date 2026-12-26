using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;

namespace LanFastShare {
    /**
     * @brief Windows 防火墙入站规则状态检测与一键 UAC 管理员提权放行助手
     * @details 管理规则 LAN-Fast-Share-Dufs (bin\dufs.exe) 与 LAN-Fast-Share-Port-5000 (TCP 5000-5050)。
     */
    public static class FirewallHelper {
        private const string DufsRuleName = "LAN-Fast-Share-Dufs";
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
         * @brief 快速检测防火墙入站放行规则是否已配置
         * @return 两项规则均存在返回 true，否则返回 false
         */
        public static bool AreRulesConfigured() {
            return RuleExists(DufsRuleName) && RuleExists(PortRuleName);
        }

        private static bool RuleExists(string ruleName) {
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
                    p.StandardOutput.ReadToEnd();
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
         * @brief 在管理员权限下写入防火墙入站规则（允许 dufs.exe 与 TCP 5000-5050 全网络配置）
         * @param[in]  dufsExePath 当前目录 bin\dufs.exe 绝对路径
         * @param[out] message     配置结果说明文本
         * @return 两项规则均添加成功返回 true，否则返回 false
         */
        public static bool ApplyRulesAsAdmin(string dufsExePath, out string message) {
            var sb = new StringBuilder();
            bool ok1 = false;
            bool ok2 = false;

            RunNetsh("advfirewall firewall delete rule name=\"" + DufsRuleName + "\"");
            int r1 = RunNetsh(string.Format(
                "advfirewall firewall add rule name=\"{0}\" dir=in action=allow program=\"{1}\" enable=yes profile=any description=\"局域网极速快传核心引擎\"",
                DufsRuleName, dufsExePath
            ));
            ok1 = (r1 == 0);
            sb.AppendLine(ok1 ? "✓ 核心引擎 dufs.exe 入站规则已放行" : "× 核心引擎规则添加失败（退出码 " + r1 + "）");

            RunNetsh("advfirewall firewall delete rule name=\"" + PortRuleName + "\"");
            int r2 = RunNetsh(string.Format(
                "advfirewall firewall add rule name=\"{0}\" dir=in action=allow protocol=TCP localport=5000-5050 enable=yes profile=any description=\"局域网极速快传TCP端口段(含自动顺延)\"",
                PortRuleName
            ));
            ok2 = (r2 == 0);
            sb.AppendLine(ok2 ? "✓ TCP 端口 5000-5050 入站规则已放行" : "× 端口规则添加失败（退出码 " + r2 + "）");

            message = sb.ToString().Trim();
            return ok1 && ok2;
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
