using System;
using System.Drawing;
using System.Windows.Forms;

namespace LanFastShare {
    /**
     * @brief 重复启动时用户选择的冲突处理动作
     */
    public enum ConflictAction {
        /** 取消启动，保持当前服务不变 */
        Cancel = 0,
        /** 唤醒已运行窗口并在浏览器打开当前服务 */
        OpenExisting = 1,
        /** 强制关闭旧服务并立即启动全新服务实例 */
        ForceRestart = 2,
        /** 仅停止当前运行中的服务并退出 */
        StopOnly = 3
    }

    /**
     * @brief 检测到服务已在运行时弹出的原生交互管理对话框
     */
    public sealed class ConflictDialog : Form {
        /** 用户最终选择的操作 */
        public ConflictAction SelectedAction { get; private set; }

        /**
         * @brief 构造服务运行冲突选择对话框
         * @param[in] existing       检测到的正在运行的服务实例信息
         * @param[in] requestedDir   本次启动时用户拖拽/传入的新共享目录（为空表示默认启动）
         * @param[in] appIcon        窗体左上角图标
         */
        public ConflictDialog(RunningInstanceInfo existing, string requestedDir, Icon appIcon) {
            SelectedAction = ConflictAction.Cancel;

            Text = "局域网极速快传 - 服务已在运行";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ShowInTaskbar = true;
            BackColor = Color.FromArgb(248, 250, 252);
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);
            ClientSize = new Size(500, string.IsNullOrEmpty(requestedDir) ? 310 : 342);
            if (appIcon != null) Icon = appIcon;

            /* ---------- 顶部标题区 ---------- */
            var headerPanel = new Panel {
                BackColor = Color.White,
                Location = new Point(0, 0),
                Size = new Size(500, 74)
            };
            headerPanel.Paint += delegate(object s, PaintEventArgs e) {
                using (var pen = new Pen(Color.FromArgb(226, 232, 240))) {
                    e.Graphics.DrawLine(pen, 0, headerPanel.Height - 1, headerPanel.Width, headerPanel.Height - 1);
                }
            };

            var badgeLabel = new Label {
                Text = "●",
                ForeColor = Color.FromArgb(22, 163, 74),
                Font = new Font("Microsoft YaHei UI", 16f, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(22, 20)
            };
            var titleLabel = new Label {
                Text = existing.is_orphan_dufs
                    ? "检测到后台残留快传引擎正在运行"
                    : "检测到局域网快传服务已在运行",
                ForeColor = Color.FromArgb(15, 23, 42),
                Font = new Font("Microsoft YaHei UI", 11.5f, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(48, 17)
            };
            var subLabel = new Label {
                Text = "请选择直接访问现有服务，或强制关闭旧服务并重新启动：",
                ForeColor = Color.FromArgb(100, 116, 139),
                Font = new Font("Microsoft YaHei UI", 8.75f, FontStyle.Regular),
                AutoSize = true,
                Location = new Point(49, 43)
            };
            headerPanel.Controls.Add(badgeLabel);
            headerPanel.Controls.Add(titleLabel);
            headerPanel.Controls.Add(subLabel);
            Controls.Add(headerPanel);

            /* ---------- 当前实例信息卡片 ---------- */
            int cardHeight = string.IsNullOrEmpty(requestedDir) ? 104 : 134;
            var infoCard = new Panel {
                BackColor = Color.White,
                Location = new Point(22, 92),
                Size = new Size(456, cardHeight),
                BorderStyle = BorderStyle.FixedSingle
            };

            string displayUrl = string.IsNullOrEmpty(existing.primary_url)
                ? ("http://127.0.0.1:" + (existing.dufs_port > 0 ? existing.dufs_port : 5000))
                : existing.primary_url;
            string pidText = existing.is_orphan_dufs
                ? ("dufs PID " + existing.dufs_pid + "（未受主控托管）")
                : ("主控 PID " + existing.pid + (existing.dufs_pid > 0 ? " / 引擎 PID " + existing.dufs_pid : ""));

            AddInfoRow(infoCard, 14, "访问地址：", displayUrl, Color.FromArgb(37, 99, 235), true);
            AddInfoRow(infoCard, 44, "进程状态：", pidText, Color.FromArgb(51, 65, 85), false);
            AddInfoRow(infoCard, 74, "共享目录：", existing.shared_dir ?? "(未记录)", Color.FromArgb(51, 65, 85), false);

            if (!string.IsNullOrEmpty(requestedDir)) {
                AddInfoRow(infoCard, 104, "待切目录：", requestedDir, Color.FromArgb(217, 119, 6), true);
            }
            Controls.Add(infoCard);

            /* ---------- 操作按钮区 ---------- */
            int btnY1 = 92 + cardHeight + 18;
            int btnY2 = btnY1 + 48;

            var btnOpen = CreateActionButton(
                "直接打开当前服务",
                new Point(22, btnY1),
                new Size(222, 40),
                Color.FromArgb(37, 99, 235),
                Color.White
            );
            btnOpen.Click += delegate {
                SelectedAction = ConflictAction.OpenExisting;
                DialogResult = DialogResult.OK;
                Close();
            };

            var btnRestart = CreateActionButton(
                "强制关闭并重启新服务",
                new Point(256, btnY1),
                new Size(222, 40),
                Color.FromArgb(234, 88, 12),
                Color.White
            );
            btnRestart.Click += delegate {
                SelectedAction = ConflictAction.ForceRestart;
                DialogResult = DialogResult.OK;
                Close();
            };

            var btnStop = CreateActionButton(
                "仅停止当前服务",
                new Point(22, btnY2),
                new Size(222, 34),
                Color.FromArgb(254, 242, 242),
                Color.FromArgb(185, 28, 28)
            );
            btnStop.FlatAppearance.BorderSize = 1;
            btnStop.FlatAppearance.BorderColor = Color.FromArgb(252, 165, 165);
            btnStop.Click += delegate {
                SelectedAction = ConflictAction.StopOnly;
                DialogResult = DialogResult.OK;
                Close();
            };

            var btnCancel = CreateActionButton(
                "取消",
                new Point(256, btnY2),
                new Size(222, 34),
                Color.White,
                Color.FromArgb(71, 85, 105)
            );
            btnCancel.FlatAppearance.BorderSize = 1;
            btnCancel.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            btnCancel.Click += delegate {
                SelectedAction = ConflictAction.Cancel;
                DialogResult = DialogResult.Cancel;
                Close();
            };

            Controls.Add(btnOpen);
            Controls.Add(btnRestart);
            Controls.Add(btnStop);
            Controls.Add(btnCancel);

            AcceptButton = btnOpen;
            CancelButton = btnCancel;
        }

        private static void AddInfoRow(Panel parent, int top, string label, string value, Color valueColor, bool bold) {
            var lbl = new Label {
                Text = label,
                ForeColor = Color.FromArgb(100, 116, 139),
                Location = new Point(14, top),
                Size = new Size(76, 22)
            };
            var val = new Label {
                Text = value,
                ForeColor = valueColor,
                Font = new Font("Microsoft YaHei UI", 9f, bold ? FontStyle.Bold : FontStyle.Regular),
                Location = new Point(92, top),
                Size = new Size(348, 22),
                AutoEllipsis = true
            };
            parent.Controls.Add(lbl);
            parent.Controls.Add(val);
        }

        private static Button CreateActionButton(string text, Point location, Size size, Color back, Color fore) {
            var btn = new Button {
                Text = text,
                Location = location,
                Size = size,
                BackColor = back,
                ForeColor = fore,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Microsoft YaHei UI", 9.25f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 0;
            return btn;
        }
    }
}
