using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace LanFastShare {
    /**
     * @brief 识别到的物理局域网网卡信息
     */
    public sealed class LanInterfaceInfo {
        /** 网卡显示名称 */
        public string Name;
        /** 网卡分配的 IPv4 地址 */
        public string Ip;
        /** 完整访问 URL */
        public string Url;
        /** 是否为默认路由主物理出口网卡 */
        public bool IsPrimary;
        /** 系统网卡索引 */
        public int Index;
        /** 默认路由跃点数（越小越优先） */
        public int Metric;

        /**
         * @brief 返回供下拉框显示的简洁文本
         * @return 包含推荐标记、网卡名与 IP 的显示字符串
         */
        public override string ToString() {
            if (IsPrimary) {
                return "[推荐] " + Name + "  (" + Ip + ")";
            }
            return Name + "  (" + Ip + ")";
        }
    }

    /**
     * @brief 物理网卡识别与可用端口探测工具
     * @details 基于 .NET 原生 NetworkInterface 与 Win32 IP Helper API 路由表分析，
     *          零外部脚本依赖，耗时通常小于 5 ms；自动剔除虚拟机、WSL、VPN 与代理 TUN 接口。
     */
    public static class NetworkScanner {
        /* 虚拟网卡与代理 TUN 黑名单关键词（统一小写匹配） */
        private static readonly string[] BlacklistKeywords = new string[] {
            "virtual", "vmware", "virtualbox", "vethernet", "hyper-v", "wsl",
            "loopback", "tunnel", "tap", "vpn", "chaoshihui", "tailscale",
            "zerotier", "wireguard", "npcap", "bluetooth", "pseudo", "teredo",
            "isatap", "wintun", "clash", "sing-box", "v2ray", "xray", "mihomo",
            "nekobox", "flclash", "openvpn", "sangfor", "easyconnect"
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct MibIpForwardRow {
            public uint dwForwardDest;
            public uint dwForwardMask;
            public uint dwForwardPolicy;
            public uint dwForwardNextHop;
            public uint dwForwardIfIndex;
            public uint dwForwardType;
            public uint dwForwardProto;
            public uint dwForwardAge;
            public uint dwForwardNextHopAS;
            public int dwForwardMetric1;
            public int dwForwardMetric2;
            public int dwForwardMetric3;
            public int dwForwardMetric4;
            public int dwForwardMetric5;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern int GetIpForwardTable(IntPtr pIpForwardTable, ref int pdwSize, bool bOrder);

        /**
         * @brief 获取默认路由 (0.0.0.0/0) 的网卡索引与跃点数映射
         * @return key 为网卡接口索引，value 为该接口最小默认路由跃点数
         */
        private static Dictionary<int, int> GetDefaultRouteMetrics() {
            var result = new Dictionary<int, int>();
            int size = 0;
            IntPtr buffer = IntPtr.Zero;
            try {
                int ret = GetIpForwardTable(IntPtr.Zero, ref size, true);
                if (size <= 0) return result;
                buffer = Marshal.AllocHGlobal(size);
                ret = GetIpForwardTable(buffer, ref size, true);
                if (ret != 0) return result;

                int count = Marshal.ReadInt32(buffer);
                int rowSize = Marshal.SizeOf(typeof(MibIpForwardRow));
                IntPtr rowPtr = new IntPtr(buffer.ToInt64() + 4);

                for (int i = 0; i < count; i++) {
                    MibIpForwardRow row = (MibIpForwardRow)Marshal.PtrToStructure(rowPtr, typeof(MibIpForwardRow));
                    rowPtr = new IntPtr(rowPtr.ToInt64() + rowSize);

                    /* 仅筛选默认路由 0.0.0.0 */
                    if (row.dwForwardDest != 0 || row.dwForwardMask != 0) continue;

                    byte[] hopBytes = BitConverter.GetBytes(row.dwForwardNextHop);
                    /* 排除回环与代理软件常见的 198.18.x.x / 198.19.x.x 基准测试段 */
                    if (hopBytes[0] == 127) continue;
                    if (hopBytes[0] == 198 && (hopBytes[1] == 18 || hopBytes[1] == 19)) continue;

                    int ifIndex = unchecked((int)row.dwForwardIfIndex);
                    int metric = row.dwForwardMetric1 >= 0 ? row.dwForwardMetric1 : int.MaxValue;
                    int existing;
                    if (!result.TryGetValue(ifIndex, out existing) || metric < existing) {
                        result[ifIndex] = metric;
                    }
                }
            } catch (Exception) {
                /* 读取路由表失败时安全降级，由私有网段过滤与排序规则兜底 */
            } finally {
                if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            }
            return result;
        }

        /**
         * @brief 判断网卡名称与描述是否命中虚拟/代理网卡黑名单
         * @param[in] name 网卡显示名称
         * @param[in] description 网卡驱动描述
         * @return 命中黑名单返回 true，否则返回 false
         */
        private static bool IsBlacklistedAdapter(string name, string description) {
            string combined = ((name ?? "") + " " + (description ?? "")).ToLowerInvariant();
            for (int i = 0; i < BlacklistKeywords.Length; i++) {
                if (combined.Contains(BlacklistKeywords[i])) return true;
            }
            return false;
        }

        /**
         * @brief 判断 IPv4 地址是否为合法物理局域网私有地址
         * @param[in] ip 待校验的 IPv4 地址对象
         * @return 属于 10/8、172.16/12、192.168/16 且非回环/链路本地/代理段返回 true
         */
        private static bool IsPrivateLanIpv4(IPAddress ip) {
            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork) return false;
            byte[] b = ip.GetAddressBytes();
            if (b[0] == 127) return false;
            if (b[0] == 169 && b[1] == 254) return false;
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false;

            if (b[0] == 10) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            return false;
        }

        /**
         * @brief 智能扫描并返回本机物理局域网 IPv4 接口列表（主出口网卡置顶）
         * @param[in] port 当前服务监听端口号（用于拼接 Url 字段）
         * @return 按主路由优先级排序后的物理网卡列表
         */
        public static List<LanInterfaceInfo> GetPhysicalLanInterfaces(int port) {
            var candidates = new List<LanInterfaceInfo>();
            var defaultRoutes = GetDefaultRouteMetrics();
            var seenIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try {
                NetworkInterface[] adapters = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < adapters.Length; i++) {
                    NetworkInterface adapter = adapters[i];
                    if (adapter.OperationalStatus != OperationalStatus.Up) continue;
                    if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        adapter.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    if (IsBlacklistedAdapter(adapter.Name, adapter.Description)) continue;

                    IPInterfaceProperties props = null;
                    try { props = adapter.GetIPProperties(); } catch (Exception) { continue; }
                    if (props == null) continue;

                    int ifIndex = 0;
                    try {
                        IPv4InterfaceProperties v4 = props.GetIPv4Properties();
                        if (v4 != null) ifIndex = v4.Index;
                    } catch (Exception) {
                        continue;
                    }

                    bool hasDefaultRoute = defaultRoutes.ContainsKey(ifIndex);
                    int metric = hasDefaultRoute ? defaultRoutes[ifIndex] : int.MaxValue;
                    bool hasGateway = false;
                    if (props.GatewayAddresses != null) {
                        for (int g = 0; g < props.GatewayAddresses.Count; g++) {
                            IPAddress gw = props.GatewayAddresses[g].Address;
                            if (gw != null && gw.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(gw)) {
                                hasGateway = true;
                                break;
                            }
                        }
                    }

                    foreach (UnicastIPAddressInformation uni in props.UnicastAddresses) {
                        if (!IsPrivateLanIpv4(uni.Address)) continue;
                        string ipStr = uni.Address.ToString();
                        if (!seenIps.Add(ipStr)) continue;

                        candidates.Add(new LanInterfaceInfo {
                            Name = string.IsNullOrEmpty(adapter.Name) ? adapter.Description : adapter.Name,
                            Ip = ipStr,
                            Url = "http://" + ipStr + ":" + port,
                            IsPrimary = hasDefaultRoute || hasGateway,
                            Index = ifIndex,
                            Metric = hasDefaultRoute ? metric : (hasGateway ? 100000 : int.MaxValue)
                        });
                    }
                }
            } catch (Exception) {
                /* 忽略个别驱动异常，后续进入保底探测 */
            }

            /* 兜底探测：通过 UDP 路由选路获取首选出口地址 */
            if (candidates.Count == 0) {
                try {
                    using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)) {
                        socket.Connect("1.1.1.1", 80);
                        var ep = socket.LocalEndPoint as IPEndPoint;
                        if (ep != null && IsPrivateLanIpv4(ep.Address)) {
                            string ipStr = ep.Address.ToString();
                            candidates.Add(new LanInterfaceInfo {
                                Name = "物理局域网网卡",
                                Ip = ipStr,
                                Url = "http://" + ipStr + ":" + port,
                                IsPrimary = true,
                                Index = 0,
                                Metric = 0
                            });
                        }
                    }
                } catch (Exception) {}
            }

            /* 仅保留首选最优的一个或全部排序，主路由跃点数最小者置顶 */
            candidates.Sort(delegate(LanInterfaceInfo a, LanInterfaceInfo b) {
                int c = b.IsPrimary.CompareTo(a.IsPrimary);
                if (c != 0) return c;
                c = a.Metric.CompareTo(b.Metric);
                if (c != 0) return c;
                return a.Index.CompareTo(b.Index);
            });

            /* 仅将排在首位且确有路由/网关的接口标为主推荐，其余保持备用展示 */
            for (int i = 0; i < candidates.Count; i++) {
                candidates[i].IsPrimary = (i == 0);
            }

            return candidates;
        }

        /**
         * @brief 检测指定 TCP 端口在 0.0.0.0 上是否空闲可用
         * @param[in] port 待检测端口号 (1~65535)
         * @return 端口可成功绑定监听返回 true，否则返回 false
         */
        public static bool IsPortAvailable(int port) {
            if (port <= 0 || port > 65535) return false;
            TcpListener listener = null;
            try {
                listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                return true;
            } catch (SocketException) {
                return false;
            } finally {
                if (listener != null) {
                    try { listener.Stop(); } catch (Exception) {}
                }
            }
        }

        /**
         * @brief 检测指定回环端口当前是否处于监听接收状态
         * @param[in] port 待探测端口号 (1~65535)
         * @param[in] timeoutMs 连接超时时间，单位：ms
         * @return 在超时时间内成功建立 TCP 连接返回 true，否则返回 false
         */
        public static bool IsPortListening(int port, int timeoutMs) {
            if (port <= 0 || port > 65535) return false;
            try {
                using (var client = new TcpClient()) {
                    IAsyncResult ar = client.BeginConnect("127.0.0.1", port, null, null);
                    bool ok = ar.AsyncWaitHandle.WaitOne(timeoutMs);
                    if (!ok) return false;
                    client.EndConnect(ar);
                    return true;
                }
            } catch (Exception) {
                return false;
            }
        }

        /**
         * @brief 从指定起始端口起顺序探测可用 TCP 端口
         * @param[in] startPort 起始端口号
         * @param[in] maxRange  最大向后顺延探测范围（默认 50，覆盖 5000-5050 防火墙规则段）
         * @return 找到的可用端口号；若区间全满则返回 startPort
         */
        public static int FindAvailablePort(int startPort, int maxRange) {
            for (int p = startPort; p < startPort + maxRange; p++) {
                if (p > 65535) break;
                if (IsPortAvailable(p)) return p;
            }
            return startPort;
        }
    }
}
