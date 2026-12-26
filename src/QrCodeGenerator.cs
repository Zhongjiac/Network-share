using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text;

namespace LanFastShare {
    /**
     * @brief 纯原生离线 QR Code 矩阵生成与 GDI+ 像素级锐利位图渲染器
     * @details 严格遵循 ISO/IEC 18004 国际标准（M 级纠错、4 模块纯白安全静区），
     *          零第三方库依赖，用于桌面控制台窗口实时绘制高识别率二维码。
     */
    public static class QrCodeGenerator {
        private static readonly int[] ExpTable = new int[256];
        private static readonly int[] LogTable = new int[256];

        /* Version 1~10 的 RS 纠错块配置（每行依次为 L, M, Q, H，格式：数量,总字节数,数据字节数） */
        private static readonly int[][] RsBlockTable = new int[][] {
            new int[] { 1, 26, 19 }, new int[] { 1, 26, 16 }, new int[] { 1, 26, 13 }, new int[] { 1, 26, 9 },
            new int[] { 1, 44, 34 }, new int[] { 1, 44, 28 }, new int[] { 1, 44, 22 }, new int[] { 1, 44, 16 },
            new int[] { 1, 70, 55 }, new int[] { 1, 70, 44 }, new int[] { 2, 35, 17 }, new int[] { 2, 35, 13 },
            new int[] { 1, 100, 80 }, new int[] { 2, 50, 32 }, new int[] { 2, 50, 24 }, new int[] { 4, 25, 9 },
            new int[] { 1, 134, 108 }, new int[] { 2, 67, 43 }, new int[] { 2, 33, 15, 2, 34, 16 }, new int[] { 2, 33, 11, 2, 34, 12 },
            new int[] { 2, 86, 68 }, new int[] { 4, 43, 27 }, new int[] { 4, 43, 19 }, new int[] { 4, 43, 15 },
            new int[] { 2, 98, 78 }, new int[] { 4, 49, 31 }, new int[] { 2, 32, 14, 4, 33, 15 }, new int[] { 4, 39, 13, 1, 40, 14 },
            new int[] { 2, 121, 97 }, new int[] { 2, 60, 38, 2, 61, 39 }, new int[] { 4, 40, 18, 2, 41, 19 }, new int[] { 4, 40, 14, 2, 41, 15 },
            new int[] { 2, 146, 116 }, new int[] { 3, 58, 36, 2, 59, 37 }, new int[] { 4, 36, 16, 4, 37, 17 }, new int[] { 4, 36, 12, 4, 37, 13 },
            new int[] { 2, 86, 68, 2, 87, 69 }, new int[] { 4, 69, 43, 1, 70, 44 }, new int[] { 6, 43, 19, 2, 44, 20 }, new int[] { 6, 43, 15, 2, 44, 16 }
        };

        /* 对齐图形中心坐标表（Version 1~10） */
        private static readonly int[][] PatternPositions = new int[][] {
            new int[0],
            new int[] { 6, 18 },
            new int[] { 6, 22 },
            new int[] { 6, 26 },
            new int[] { 6, 30 },
            new int[] { 6, 34 },
            new int[] { 6, 22, 38 },
            new int[] { 6, 24, 42 },
            new int[] { 6, 26, 46 },
            new int[] { 6, 28, 50 }
        };

        private const int G15 = (1 << 10) | (1 << 8) | (1 << 5) | (1 << 4) | (1 << 2) | (1 << 1) | (1 << 0);
        private const int G18 = (1 << 12) | (1 << 11) | (1 << 10) | (1 << 9) | (1 << 8) | (1 << 5) | (1 << 2) | (1 << 0);
        private const int G15Mask = (1 << 14) | (1 << 12) | (1 << 10) | (1 << 4) | (1 << 1);
        private const int ErrorCorrectLevelM = 0;

        static QrCodeGenerator() {
            for (int i = 0; i < 8; i++) ExpTable[i] = 1 << i;
            for (int i = 8; i < 256; i++) {
                ExpTable[i] = ExpTable[i - 4] ^ ExpTable[i - 5] ^ ExpTable[i - 6] ^ ExpTable[i - 8];
            }
            for (int i = 0; i < 255; i++) {
                LogTable[ExpTable[i]] = i;
            }
        }

        private static int GLog(int n) {
            if (n < 1) throw new ArgumentOutOfRangeException("n");
            return LogTable[n];
        }

        private static int GExp(int n) {
            while (n < 0) n += 255;
            while (n >= 255) n -= 255;
            return ExpTable[n];
        }

        private static int GMult(int a, int b) {
            if (a == 0 || b == 0) return 0;
            return GExp(GLog(a) + GLog(b));
        }

        private sealed class Polynomial {
            public readonly int[] Num;

            public Polynomial(int[] num, int shift) {
                int offset = 0;
                while (offset < num.Length && num[offset] == 0) offset++;
                Num = new int[num.Length - offset + shift];
                for (int i = 0; i < num.Length - offset; i++) Num[i] = num[i + offset];
            }

            public Polynomial Multiply(Polynomial e) {
                int[] res = new int[Num.Length + e.Num.Length - 1];
                for (int i = 0; i < Num.Length; i++) {
                    for (int j = 0; j < e.Num.Length; j++) {
                        res[i + j] ^= GMult(Num[i], e.Num[j]);
                    }
                }
                return new Polynomial(res, 0);
            }

            public Polynomial Mod(Polynomial e) {
                if (Num.Length - e.Num.Length < 0) return this;
                int ratio = GLog(Num[0]) - GLog(e.Num[0]);
                int[] res = new int[Num.Length];
                Array.Copy(Num, res, Num.Length);
                for (int i = 0; i < e.Num.Length; i++) {
                    res[i] ^= GExp(GLog(e.Num[i]) + ratio);
                }
                return new Polynomial(res, 0).Mod(e);
            }
        }

        private sealed class BitBuffer {
            public readonly List<int> Buffer = new List<int>();
            public int Length;

            public void Put(int num, int length) {
                for (int i = 0; i < length; i++) {
                    PutBit(((num >> (length - i - 1)) & 1) == 1);
                }
            }

            public void PutBit(bool bit) {
                int bufIndex = Length / 8;
                if (Buffer.Count <= bufIndex) Buffer.Add(0);
                if (bit) Buffer[bufIndex] |= (0x80 >> (Length % 8));
                Length++;
            }
        }

        private struct RsBlock {
            public int TotalCount;
            public int DataCount;
        }

        private static List<RsBlock> GetRsBlocks(int typeNumber, int levelIndex) {
            int[] table = RsBlockTable[(typeNumber - 1) * 4 + levelIndex];
            var list = new List<RsBlock>();
            for (int i = 0; i < table.Length / 3; i++) {
                int count = table[i * 3];
                int total = table[i * 3 + 1];
                int data = table[i * 3 + 2];
                for (int j = 0; j < count; j++) {
                    list.Add(new RsBlock { TotalCount = total, DataCount = data });
                }
            }
            return list;
        }

        private static int GetLengthInBits(int typeNumber) {
            if (typeNumber < 10) return 8;
            return 16;
        }

        private static int GetBchDigit(int data) {
            int digit = 0;
            uint u = unchecked((uint)data);
            while (u != 0) {
                digit++;
                u >>= 1;
            }
            return digit;
        }

        private static int GetBchTypeInfo(int data) {
            int d = data << 10;
            while (GetBchDigit(d) - GetBchDigit(G15) >= 0) {
                d ^= (G15 << (GetBchDigit(d) - GetBchDigit(G15)));
            }
            return ((data << 10) | d) ^ G15Mask;
        }

        private static int GetBchTypeNumber(int data) {
            int d = data << 12;
            while (GetBchDigit(d) - GetBchDigit(G18) >= 0) {
                d ^= (G18 << (GetBchDigit(d) - GetBchDigit(G18)));
            }
            return (data << 12) | d;
        }

        private static Polynomial GetErrorCorrectPolynomial(int ecLength) {
            var a = new Polynomial(new int[] { 1 }, 0);
            for (int i = 0; i < ecLength; i++) {
                a = a.Multiply(new Polynomial(new int[] { 1, GExp(i) }, 0));
            }
            return a;
        }

        private static bool ApplyMask(int pattern, int r, int c) {
            switch (pattern) {
                case 0: return (r + c) % 2 == 0;
                case 1: return r % 2 == 0;
                case 2: return c % 3 == 0;
                case 3: return (r + c) % 3 == 0;
                case 4: return ((r / 2) + (c / 3)) % 2 == 0;
                case 5: return ((r * c) % 2) + ((r * c) % 3) == 0;
                case 6: return (((r * c) % 2) + ((r * c) % 3)) % 2 == 0;
                case 7: return (((r * c) % 3) + ((r + c) % 2)) % 2 == 0;
                default: return false;
            }
        }

        private static byte[] CreateDataBytes(int typeNumber, byte[] payload) {
            List<RsBlock> blocks = GetRsBlocks(typeNumber, 1 /* M 级索引 */);
            var buffer = new BitBuffer();
            /* 8-bit Byte 模式标识: 0100 */
            buffer.Put(4, 4);
            buffer.Put(payload.Length, GetLengthInBits(typeNumber));
            for (int i = 0; i < payload.Length; i++) buffer.Put(payload[i], 8);

            int totalData = 0;
            for (int i = 0; i < blocks.Count; i++) totalData += blocks[i].DataCount;
            if (buffer.Length > totalData * 8) throw new InvalidOperationException("二维码数据长度超出容量");

            if (buffer.Length + 4 <= totalData * 8) buffer.Put(0, 4);
            while (buffer.Length % 8 != 0) buffer.PutBit(false);
            while (buffer.Length < totalData * 8) {
                buffer.Put(0xEC, 8);
                if (buffer.Length >= totalData * 8) break;
                buffer.Put(0x11, 8);
            }

            int offset = 0;
            int maxDc = 0;
            int maxEc = 0;
            var dcData = new int[blocks.Count][];
            var ecData = new int[blocks.Count][];

            for (int r = 0; r < blocks.Count; r++) {
                int dc = blocks[r].DataCount;
                int ec = blocks[r].TotalCount - dc;
                if (dc > maxDc) maxDc = dc;
                if (ec > maxEc) maxEc = ec;
                dcData[r] = new int[dc];
                for (int i = 0; i < dc; i++) dcData[r][i] = 0xFF & buffer.Buffer[i + offset];
                offset += dc;

                Polynomial rsPoly = GetErrorCorrectPolynomial(ec);
                var rawPoly = new Polynomial(dcData[r], rsPoly.Num.Length - 1);
                Polynomial modPoly = rawPoly.Mod(rsPoly);
                ecData[r] = new int[rsPoly.Num.Length - 1];
                for (int i = 0; i < ecData[r].Length; i++) {
                    int modIdx = i + modPoly.Num.Length - ecData[r].Length;
                    ecData[r][i] = modIdx >= 0 ? modPoly.Num[modIdx] : 0;
                }
            }

            int totalCode = 0;
            for (int i = 0; i < blocks.Count; i++) totalCode += blocks[i].TotalCount;
            byte[] data = new byte[totalCode];
            int idx = 0;
            for (int i = 0; i < maxDc; i++) {
                for (int r = 0; r < blocks.Count; r++) {
                    if (i < dcData[r].Length) data[idx++] = (byte)dcData[r][i];
                }
            }
            for (int i = 0; i < maxEc; i++) {
                for (int r = 0; r < blocks.Count; r++) {
                    if (i < ecData[r].Length) data[idx++] = (byte)ecData[r][i];
                }
            }
            return data;
        }

        private static bool?[,] BuildMatrix(int typeNumber, byte[] dataCache, bool test, int maskPattern) {
            int count = typeNumber * 4 + 17;
            var modules = new bool?[count, count];

            SetupProbe(modules, count, 0, 0);
            SetupProbe(modules, count, count - 7, 0);
            SetupProbe(modules, count, 0, count - 7);
            SetupAlign(modules, typeNumber);
            SetupTiming(modules, count);
            SetupTypeInfo(modules, count, test, maskPattern);
            if (typeNumber >= 7) SetupTypeNumber(modules, count, typeNumber, test);

            /* 之字形填充数据与掩码 */
            int inc = -1;
            int row = count - 1;
            int bitIndex = 7;
            int byteIndex = 0;
            for (int col = count - 1; col > 0; col -= 2) {
                if (col == 6) col--;
                while (true) {
                    for (int c = 0; c < 2; c++) {
                        if (modules[row, col - c] == null) {
                            bool dark = false;
                            if (byteIndex < dataCache.Length) {
                                dark = (((dataCache[byteIndex] >> bitIndex) & 1) == 1);
                            }
                            if (ApplyMask(maskPattern, row, col - c)) dark = !dark;
                            modules[row, col - c] = dark;
                            bitIndex--;
                            if (bitIndex == -1) {
                                byteIndex++;
                                bitIndex = 7;
                            }
                        }
                    }
                    row += inc;
                    if (row < 0 || row >= count) {
                        row -= inc;
                        inc = -inc;
                        break;
                    }
                }
            }
            return modules;
        }

        private static void SetupProbe(bool?[,] modules, int count, int row, int col) {
            for (int r = -1; r <= 7; r++) {
                if (row + r < 0 || row + r >= count) continue;
                for (int c = -1; c <= 7; c++) {
                    if (col + c < 0 || col + c >= count) continue;
                    bool dark = (0 <= r && r <= 6 && (c == 0 || c == 6)) ||
                                (0 <= c && c <= 6 && (r == 0 || r == 6)) ||
                                (2 <= r && r <= 4 && 2 <= c && c <= 4);
                    modules[row + r, col + c] = dark;
                }
            }
        }

        private static void SetupAlign(bool?[,] modules, int typeNumber) {
            int[] pos = PatternPositions[typeNumber - 1];
            for (int i = 0; i < pos.Length; i++) {
                for (int j = 0; j < pos.Length; j++) {
                    int row = pos[i];
                    int col = pos[j];
                    if (modules[row, col] != null) continue;
                    for (int r = -2; r <= 2; r++) {
                        for (int c = -2; c <= 2; c++) {
                            modules[row + r, col + c] = (r == -2 || r == 2 || c == -2 || c == 2 || (r == 0 && c == 0));
                        }
                    }
                }
            }
        }

        private static void SetupTiming(bool?[,] modules, int count) {
            for (int r = 8; r < count - 8; r++) {
                if (modules[r, 6] == null) modules[r, 6] = (r % 2 == 0);
            }
            for (int c = 8; c < count - 8; c++) {
                if (modules[6, c] == null) modules[6, c] = (c % 2 == 0);
            }
        }

        private static void SetupTypeInfo(bool?[,] modules, int count, bool test, int maskPattern) {
            int data = (ErrorCorrectLevelM << 3) | maskPattern;
            int bits = GetBchTypeInfo(data);
            for (int i = 0; i < 15; i++) {
                bool mod = (!test && ((bits >> i) & 1) == 1);
                if (i < 6) modules[i, 8] = mod;
                else if (i < 8) modules[i + 1, 8] = mod;
                else modules[count - 15 + i, 8] = mod;
            }
            for (int i = 0; i < 15; i++) {
                bool mod = (!test && ((bits >> i) & 1) == 1);
                if (i < 8) modules[8, count - i - 1] = mod;
                else if (i < 9) modules[8, 15 - i] = mod;
                else modules[8, 15 - i - 1] = mod;
            }
            modules[count - 8, 8] = !test;
        }

        private static void SetupTypeNumber(bool?[,] modules, int count, int typeNumber, bool test) {
            int bits = GetBchTypeNumber(typeNumber);
            for (int i = 0; i < 18; i++) {
                bool mod = (!test && ((bits >> i) & 1) == 1);
                modules[i / 3, (i % 3) + count - 11] = mod;
                modules[(i % 3) + count - 11, i / 3] = mod;
            }
        }

        private static int CalculatePenalty(bool?[,] modules, int count) {
            int lost = 0;
            for (int r = 0; r < count; r++) {
                for (int c = 0; c < count; c++) {
                    bool dark = modules[r, c] == true;
                    int same = 0;
                    for (int dr = -1; dr <= 1; dr++) {
                        int nr = r + dr;
                        if (nr < 0 || nr >= count) continue;
                        for (int dc = -1; dc <= 1; dc++) {
                            int nc = c + dc;
                            if (nc < 0 || nc >= count || (dr == 0 && dc == 0)) continue;
                            if (dark == (modules[nr, nc] == true)) same++;
                        }
                    }
                    if (same > 5) lost += 3 + same - 5;
                }
            }
            return lost;
        }

        /**
         * @brief 计算指定文本的 QR Code 布尔矩阵（M 级纠错）
         * @param[in] text 待编码文本或 URL（按 UTF-8 字节编码）
         * @return 二维布尔矩阵，true 表示深色模块，false 表示浅色模块
         */
        public static bool[,] EncodeMatrix(string text) {
            if (text == null) text = "";
            byte[] payload = Encoding.UTF8.GetBytes(text);

            int typeNumber = 1;
            for (; typeNumber <= 10; typeNumber++) {
                List<RsBlock> blocks = GetRsBlocks(typeNumber, 1);
                int totalData = 0;
                for (int i = 0; i < blocks.Count; i++) totalData += blocks[i].DataCount;
                int bitsNeeded = 4 + GetLengthInBits(typeNumber) + payload.Length * 8;
                if (bitsNeeded <= totalData * 8) break;
            }
            if (typeNumber > 10) {
                throw new InvalidOperationException("URL 过长，超出内置二维码 Version 10 容量");
            }

            byte[] dataCache = CreateDataBytes(typeNumber, payload);
            int count = typeNumber * 4 + 17;

            int bestMask = 0;
            int minPenalty = int.MaxValue;
            for (int mask = 0; mask < 8; mask++) {
                bool?[,] testMatrix = BuildMatrix(typeNumber, dataCache, true, mask);
                int penalty = CalculatePenalty(testMatrix, count);
                if (penalty < minPenalty) {
                    minPenalty = penalty;
                    bestMask = mask;
                }
            }

            bool?[,] finalModules = BuildMatrix(typeNumber, dataCache, false, bestMask);
            var result = new bool[count, count];
            for (int r = 0; r < count; r++) {
                for (int c = 0; c < count; c++) {
                    result[r, c] = finalModules[r, c] == true;
                }
            }
            return result;
        }

        /**
         * @brief 将 URL 渲染为高清晰度、无锯齿的二维码位图（含 4 模块标准白边静区）
         * @param[in] text 待编码 URL
         * @param[in] targetSizePx 目标正方形画布像素尺寸，单位：px
         * @param[in] quietModules 静区白边宽度（ISO/IEC 18004 建议为 4 模块）
         * @return 渲染完成的白底黑块高清 Bitmap（调用方负责 Dispose）
         */
        public static Bitmap RenderBitmap(string text, int targetSizePx, int quietModules) {
            bool[,] matrix = EncodeMatrix(text);
            int count = matrix.GetLength(0);
            int totalModules = count + quietModules * 2;
            int cellSize = Math.Max(2, targetSizePx / totalModules);
            int canvasSize = totalModules * cellSize;

            var bmp = new Bitmap(canvasSize, canvasSize);
            using (Graphics g = Graphics.FromImage(bmp)) {
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.SmoothingMode = SmoothingMode.None;
                g.Clear(Color.White);

                using (var brush = new SolidBrush(Color.FromArgb(15, 23, 42))) {
                    for (int r = 0; r < count; r++) {
                        for (int c = 0; c < count; c++) {
                            if (matrix[r, c]) {
                                g.FillRectangle(
                                    brush,
                                    (c + quietModules) * cellSize,
                                    (r + quietModules) * cellSize,
                                    cellSize,
                                    cellSize
                                );
                            }
                        }
                    }
                }
            }
            return bmp;
        }
    }
}
