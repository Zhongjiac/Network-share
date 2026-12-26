using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace LanFastShare {
    /**
     * @brief 构建期专属高清多尺寸软件图标 (.ico) 生成器
     * @details 绘制现代蓝紫渐变圆角矩形底板 + 极速双向快传箭头与局域网信号弧线，
     *          输出含 16/32/48/256 px 的标准 PNG-in-ICO 图标文件（分别支持主程序蓝标与打包器绿标）。
     */
    public static class IconGenerator {
        public static void Main(string[] args) {
            if (args.Length < 1) {
                Console.WriteLine("Usage: IconGenerator.exe <output.ico> [app|packer]");
                Environment.Exit(1);
            }
            string outPath = args[0];
            string style = args.Length >= 2 ? args[1].ToLowerInvariant() : "app";
            int[] sizes = new int[] { 16, 32, 48, 256 };
            var pngBuffers = new List<byte[]>();

            for (int i = 0; i < sizes.Length; i++) {
                using (Bitmap bmp = RenderIcon(sizes[i], style == "packer")) {
                    using (var ms = new MemoryStream()) {
                        bmp.Save(ms, ImageFormat.Png);
                        pngBuffers.Add(ms.ToArray());
                    }
                }
            }

            WriteIcoFile(outPath, sizes, pngBuffers);
            Console.WriteLine("Generated icon: " + outPath);
        }

        private static Bitmap RenderIcon(int size, bool isPacker) {
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp)) {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.Clear(Color.Transparent);

                float pad = size * 0.05f;
                float side = size - pad * 2f;
                float radius = side * 0.24f;

                Color c1 = isPacker ? Color.FromArgb(16, 185, 129) : Color.FromArgb(37, 99, 235);
                Color c2 = isPacker ? Color.FromArgb(5, 150, 105) : Color.FromArgb(79, 70, 229);

                using (GraphicsPath bg = RoundedRect(new RectangleF(pad, pad, side, side), radius)) {
                    using (var brush = new LinearGradientBrush(
                        new PointF(0, 0), new PointF(size, size), c1, c2)) {
                        g.FillPath(brush, bg);
                    }
                    using (var pen = new Pen(Color.FromArgb(55, 255, 255, 255), Math.Max(1f, size * 0.025f))) {
                        g.DrawPath(pen, bg);
                    }
                }

                float s = size / 100f;
                using (var whitePen = new Pen(Color.White, Math.Max(1.6f, 8.5f * s))) {
                    whitePen.StartCap = LineCap.Round;
                    whitePen.EndCap = LineCap.Round;
                    whitePen.LineJoin = LineJoin.Round;

                    if (isPacker) {
                        /* 打包盒子图标 */
                        float bx = 24f * s;
                        float by = 33f * s;
                        float bw = 52f * s;
                        float bh = 43f * s;
                        using (GraphicsPath box = RoundedRect(new RectangleF(bx, by, bw, bh), 6f * s)) {
                            g.DrawPath(whitePen, box);
                        }
                        g.DrawLine(whitePen, bx + 2f * s, 46f * s, bx + bw - 2f * s, 46f * s);
                        /* 向下打包箭头 */
                        g.DrawLine(whitePen, 50f * s, 19f * s, 50f * s, 63f * s);
                        g.DrawLine(whitePen, 39f * s, 53f * s, 50f * s, 64f * s);
                        g.DrawLine(whitePen, 61f * s, 53f * s, 50f * s, 64f * s);
                    } else {
                        /* 局域网极速双向箭头 + 中心圆点图标 */
                        /* 上箭头向右 */
                        g.DrawLine(whitePen, 24f * s, 39f * s, 74f * s, 39f * s);
                        g.DrawLine(whitePen, 60f * s, 25f * s, 75f * s, 39f * s);
                        g.DrawLine(whitePen, 60f * s, 53f * s, 75f * s, 39f * s);

                        /* 下箭头向左 */
                        g.DrawLine(whitePen, 76f * s, 63f * s, 26f * s, 63f * s);
                        g.DrawLine(whitePen, 40f * s, 49f * s, 25f * s, 63f * s);
                        g.DrawLine(whitePen, 40f * s, 77f * s, 25f * s, 63f * s);
                    }
                }
            }
            return bmp;
        }

        private static GraphicsPath RoundedRect(RectangleF bounds, float radius) {
            float d = radius * 2f;
            var path = new GraphicsPath();
            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static void WriteIcoFile(string path, int[] sizes, List<byte[]> pngBuffers) {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) {
                Directory.CreateDirectory(dir);
            }
            using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs)) {
                bw.Write((ushort)0); /* Reserved */
                bw.Write((ushort)1); /* Icon type */
                bw.Write((ushort)sizes.Length);

                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++) {
                    int sz = sizes[i];
                    bw.Write((byte)(sz >= 256 ? 0 : sz));
                    bw.Write((byte)(sz >= 256 ? 0 : sz));
                    bw.Write((byte)0); /* Palette */
                    bw.Write((byte)0); /* Reserved */
                    bw.Write((ushort)1); /* Planes */
                    bw.Write((ushort)32); /* Bits per pixel */
                    bw.Write((uint)pngBuffers[i].Length);
                    bw.Write((uint)offset);
                    offset += pngBuffers[i].Length;
                }

                for (int i = 0; i < pngBuffers.Count; i++) {
                    bw.Write(pngBuffers[i]);
                }
            }
        }
    }
}
