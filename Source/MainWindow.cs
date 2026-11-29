using System;
using System.IO;
using System.Text;
using System.Drawing;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("USB Refresh")]
[assembly: System.Reflection.AssemblyDescription("USB file refresh and SHA-256 verification")]
[assembly: System.Reflection.AssemblyProduct("USB Refresh")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace UsbRefresh {
    sealed class MainWindow : Form {
        readonly TextBox folder = new TextBox { ReadOnly = true, Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle };
        readonly Button pick = new Button { Text = "選擇 USB 資料夾", AutoSize = true };
        readonly Button scan = new Button { Text = "掃描", AutoSize = true };
        readonly Button start = new Button { Text = "開始重寫", AutoSize = true };
        readonly Button recover = new Button { Text = "復原中斷交易", AutoSize = true };
        readonly Button stop = new Button { Text = "停止", AutoSize = true };
        readonly Button export = new Button { Text = "匯出紀錄", AutoSize = true };
        readonly ProgressBar bar = new ProgressBar { Dock = DockStyle.Fill, Maximum = 1000 };
        readonly TextBox activity = new TextBox { ReadOnly = true, Dock = DockStyle.Fill, BorderStyle = BorderStyle.None,
            WordWrap = false, Multiline = true, ScrollBars = ScrollBars.Both, BackColor = Color.White };
        readonly Label summary = new Label { Text = "尚未掃描。", AutoSize = true, ForeColor = Color.FromArgb(29, 59, 83) };
        readonly Label status = new Label { Text = "準備就緒", Dock = DockStyle.Fill, AutoEllipsis = true };
        readonly StringBuilder report = new StringBuilder();
        CancellationTokenSource active;
        Target target;
        Plan plan;
        const int PreviewLimit = 130000;
        long lastTick;

        internal MainWindow() {
            Text = "USB Refresh";
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft JhengHei UI", 10);
            BackColor = Color.FromArgb(241, 246, 250);
            ForeColor = Color.FromArgb(24, 43, 61);
            Size = new Size(890, 650);
            MinimumSize = new Size(630, 470);
            StartPosition = FormStartPosition.CenterScreen;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(24), ColumnCount = 1, RowCount = 9 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < 8; i++) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(layout);
            layout.Controls.Add(new Label { Text = "USB 檔案重寫", AutoSize = true, Font = new Font(Font.FontFamily, 23, FontStyle.Bold), Margin = new Padding(0, 0, 0, 4) });
            layout.Controls.Add(new Label { Text = "逐檔在同一支 USB 寫入，經 SHA-256 驗證後換回原本檔名。", AutoSize = true, Margin = new Padding(0, 0, 0, 18) });
            var path = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 2, Margin = new Padding(0, 0, 0, 8) };
            path.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            path.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            folder.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            path.Controls.Add(folder);
            path.Controls.Add(pick);
            layout.Controls.Add(path);
            var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Dock = DockStyle.Top, Margin = new Padding(0, 0, 0, 14) };
            buttons.Controls.AddRange(new Control[] { scan, start, recover, stop, export });
            layout.Controls.Add(buttons);
            start.FlatStyle = FlatStyle.Flat;
            start.FlatAppearance.BorderSize = 0;
            start.BackColor = Color.FromArgb(10, 94, 125);
            start.ForeColor = Color.White;
            layout.Controls.Add(summary);
            bar.Margin = new Padding(0, 12, 0, 6);
            bar.Height = 13;
            layout.Controls.Add(bar);
            status.Margin = new Padding(0, 0, 0, 11);
            layout.Controls.Add(status);
            layout.Controls.Add(new Label { Text = "作業紀錄", AutoSize = true, Font = new Font(Font, FontStyle.Bold) });
            layout.Controls.Add(activity);
            pick.Click += Pick;
            scan.Click += async (sender, args) => await Scan();
            start.Click += async (sender, args) => await Run(false);
            recover.Click += async (sender, args) => await Run(true);
            stop.Click += (sender, args) => { active.Cancel(); status.Text = "已要求停止，正在等待目前的檔案作業結束…"; };
            export.Click += Export;
            FormClosing += (sender, args) => {
                if (active != null) {
                    args.Cancel = true;
                    MessageBox.Show(this, "請先按「停止」，待作業結束後再關閉。", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            };
            UpdateControls();
        }
        void Pick(object sender, EventArgs args) {
            using (var chooser = new FolderBrowserDialog { Description = "選擇 USB 磁碟機或 USB 內的資料夾", ShowNewFolderButton = false }) {
                if (chooser.ShowDialog(this) != DialogResult.OK) return;
                folder.Text = chooser.SelectedPath;
                plan = null;
                target = null;
                summary.Text = "尚未掃描。";
                status.Text = "按「掃描」預覽處理範圍。";
                bar.Value = 0;
                UpdateControls();
            }
        }
        void UpdateControls() {
            bool idle = active == null;
            pick.Enabled = idle;
            scan.Enabled = idle && folder.Text.Length != 0;
            start.Enabled = idle && plan != null && plan.Files.Count > 0 && plan.Pending.Count == 0;
            recover.Enabled = idle && plan != null && plan.Pending.Count != 0;
            stop.Enabled = !idle;
            export.Enabled = idle && report.Length != 0;
        }
        void Log(string line) {
            string entry = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + line + Environment.NewLine;
            report.Append(entry);
            if (activity.TextLength > PreviewLimit) activity.Clear();
            activity.AppendText(entry);
        }
        void LogFromWorker(string line) { Invoke(new Action(() => Log(line))); }

        async Task Scan() {
            string selected = folder.Text;
            plan = null;
            target = null;
            summary.Text = "正在掃描…";
            await Work(async token => {
                Log("掃描　" + selected);
                var detected = await Task.Run(() => new Target(selected, false));
                var result = await Task.Run(() => Engine.Scan(detected, token, LogFromWorker));
                var free = new DriveInfo(detected.Root).AvailableFreeSpace;
                detected.CheckVolume();
                target = detected;
                plan = result;
                summary.Text = String.Format("{0} {1} · {2} · {3:N0} 個檔案 / {4} · 可用 {5}",
                    detected.Root, detected.Label, detected.Format, result.Files.Count, SizeText(result.Bytes), SizeText(free));
                status.Text = result.Pending.Count > 0 ? "找到 " + result.Pending.Count + " 筆未完成交易。請先復原。" :
                    "掃描完成。最大單檔 " + SizeText(result.Largest) + "。略過 " + result.Skipped + " 項。";
                Log(status.Text);
            }, () => summary.Text = "掃描未完成。");
        }

        async Task Run(bool recovery) {
            var selected = target;
            var current = plan;
            string action = recovery ? "復原交易" : "重寫檔案";
            string message = recovery
                ? "將驗證中斷交易的檔案。若原路徑已有不同內容，程式會保留副本並停止。"
                : String.Format("將在 {0} 逐檔重寫 {1:N0} 個檔案（{2}）。\n需要最大單檔大小加 8 MiB 可用空間。作業期間請勿拔除隨身碟或使用其中檔案。",
                    selected.Folder, current.Files.Count, SizeText(current.Bytes));
            if (MessageBox.Show(this, message, action, MessageBoxButtons.OKCancel, MessageBoxIcon.Information,
                MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
            plan = null;
            await Work(async token => {
                int done = 0;
                lastTick = 0;
                var paths = recovery ? current.Pending : current.Files;
                Log(action + "　" + selected.Folder);
                try {
                    await Task.Run(() => {
                        if (!recovery) {
                            var live = Engine.Scan(selected, token, delegate { });
                            if (live.Pending.Count > 0) throw new IOException("已發現新的待復原交易，請重新掃描。");
                            if (!new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase).SetEquals(live.Files) ||
                                live.Bytes != current.Bytes || live.Largest != current.Largest)
                                throw new IOException("掃描後檔案清單或容量有變動，請重新掃描。");
                            Engine.RequireSpace(selected, current.Largest);
                        }
                        foreach (string path in paths) {
                            int index = done;
                            var name = Path.GetFileName(path);
                            Action<string, long, long> update = (phase, count, size) => {
                                long now = System.Diagnostics.Stopwatch.GetTimestamp() * 1000 / System.Diagnostics.Stopwatch.Frequency;
                                if (now - lastTick < 180 && lastTick != 0) return;
                                lastTick = now;
                                Invoke(new Action(() => {
                                    status.Text = String.Format("{0:N0} / {1:N0}　{2} {3:P0}　{4}", index + 1, paths.Count, phase, (double)count / size, name);
                                    bar.Value = (int)(1000.0 * index / paths.Count);
                                }));
                            };
                            try {
                                if (recovery) Engine.Recover(selected, path, token, update);
                                else Engine.Refresh(selected, path, token, update, null);
                            } catch (OperationCanceledException) { throw; }
                            catch (Exception error) {
                                throw new IOException(path + "　" + error.Message, error);
                            }
                            done++;
                            LogFromWorker((recovery ? "已復原　" : "SHA-256 通過　") + path);
                        }
                    });
                    status.Text = action + "完成。";
                    bar.Value = 1000;
                } finally {
                    summary.Text = String.Format("{0}　已完成 {1:N0} / {2:N0}　請重新掃描以確認剩餘項目。", action, done, paths.Count);
                    Log(summary.Text);
                }
            }, delegate { });
        }
        async Task Work(Func<CancellationToken, Task> action, Action onAbort) {
            active = new CancellationTokenSource();
            UpdateControls();
            bar.Value = 0;
            try { await action(active.Token); }
            catch (OperationCanceledException) { onAbort(); status.Text = "已停止。"; Log(status.Text); }
            catch (Exception error) {
                onAbort();
                status.Text = "作業已停止，詳見紀錄。";
                Log("錯誤　" + error.Message);
            }
            finally { active.Dispose(); active = null; UpdateControls(); }
        }
        static string SizeText(long bytes) {
            if (bytes >= 1073741824L) return (bytes / 1073741824.0).ToString("N2") + " GiB";
            if (bytes >= 1048576L) return (bytes / 1048576.0).ToString("N2") + " MiB";
            if (bytes >= 1024L) return (bytes / 1024.0).ToString("N2") + " KiB";
            return bytes.ToString("N0") + " B";
        }
        void Export(object sender, EventArgs args) {
            using (var picker = new SaveFileDialog { Filter = "文字檔 (*.txt)|*.txt", FileName = "USBRefresh-log.txt" }) {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                try { File.WriteAllText(picker.FileName, report.ToString(), new UTF8Encoding(true)); }
                catch (Exception error) { MessageBox.Show(this, error.Message, "匯出失敗"); }
            }
        }
    }

    static class Program {
        [STAThread]
        static void Main() {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainWindow());
        }
    }
}
