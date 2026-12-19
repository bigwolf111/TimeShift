using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows.Forms;
using TimeShift.Core;

namespace TimeShift.App
{
    public sealed class MainForm : Form
    {
        private readonly TextBox _txtProgram = new TextBox();
        private readonly TextBox _txtArgs = new TextBox();
        private readonly TextBox _txtWorkDir = new TextBox();
        private readonly TextBox _txtExt = new TextBox();
        private readonly DateTimePicker _dtpBase = new DateTimePicker();
        private readonly Label _lblSimNow = new Label();
        private readonly Label _lblStatus = new Label();
        private readonly CheckBox _chkTrack = new CheckBox();
        private readonly CheckBox _chkWrite = new CheckBox();
        private readonly Button _btnStart = new Button();
        private readonly Button _btnClear = new Button();
        private readonly ListView _lvEvents = new ListView();
        private readonly ListView _lvStats = new ListView();
        private readonly Timer _timer = new Timer();
        private readonly Dictionary<string, int> _statCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _statLast = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private SessionController _session;
        private DateTime _idleBaseLocal = DateTime.Now;

        public MainForm()
        {
            Text = "TimeShift - 时间模拟启动器 (32/64 位)";
            Font = new Font("Microsoft YaHei UI", 9F);
            ClientSize = new Size(1076, 800);
            MinimumSize = new Size(1000, 700);
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            BuildUi();
            _timer.Interval = 200;
            _timer.Tick += (s, e) => UpdateClockLabel();
            _timer.Start();
            UpdateClockLabel();
            FormClosing += OnFormClosing;
        }

        private static Label MakeLabel(string text, int x, int y, int w, int h = 20)
        {
            return new Label { Text = text, Location = new Point(x, y), Size = new Size(w, h), TextAlign = ContentAlignment.MiddleLeft };
        }

        private void BuildUi()
        {
            // ---------- 目标程序 ----------
            var grpProgram = new GroupBox { Text = "目标程序", Location = new Point(12, 10), Size = new Size(1052, 128), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            grpProgram.Controls.Add(MakeLabel("程序路径:", 16, 28, 84));
            _txtProgram.Location = new Point(110, 24);
            _txtProgram.Size = new Size(840, 23);
            _txtProgram.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            grpProgram.Controls.Add(_txtProgram);
            var btnBrowse = new Button { Text = "浏览...", Location = new Point(958, 22), Size = new Size(80, 26), Anchor = AnchorStyles.Top | AnchorStyles.Right };
            btnBrowse.Click += (s, e) => BrowseProgram();
            grpProgram.Controls.Add(btnBrowse);

            grpProgram.Controls.Add(MakeLabel("命令行参数:", 16, 58, 84));
            _txtArgs.Location = new Point(110, 54);
            _txtArgs.Size = new Size(928, 23);
            _txtArgs.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            grpProgram.Controls.Add(_txtArgs);

            grpProgram.Controls.Add(MakeLabel("工作目录:", 16, 88, 84));
            _txtWorkDir.Location = new Point(110, 84);
            _txtWorkDir.Size = new Size(840, 23);
            _txtWorkDir.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            grpProgram.Controls.Add(_txtWorkDir);
            var btnBrowseDir = new Button { Text = "浏览...", Location = new Point(958, 82), Size = new Size(80, 26), Anchor = AnchorStyles.Top | AnchorStyles.Right };
            btnBrowseDir.Click += (s, e) => BrowseWorkDir();
            grpProgram.Controls.Add(btnBrowseDir);
            Controls.Add(grpProgram);

            // ---------- 模拟时间 ----------
            var grpTime = new GroupBox { Text = "模拟时间", Location = new Point(12, 146), Size = new Size(1052, 96), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            grpTime.Controls.Add(MakeLabel("起始时间:", 16, 28, 84));
            _dtpBase.Format = DateTimePickerFormat.Custom;
            _dtpBase.CustomFormat = "yyyy-MM-dd HH:mm:ss";
            _dtpBase.Location = new Point(110, 24);
            _dtpBase.Size = new Size(200, 24);
            _dtpBase.Value = DateTime.Now;
            grpTime.Controls.Add(_dtpBase);
            var btnNow = new Button { Text = "设为当前时间", Location = new Point(318, 23), Size = new Size(110, 26) };
            btnNow.Click += (s, e) => { _dtpBase.Value = DateTime.Now; _idleBaseLocal = _dtpBase.Value; UpdateClockLabel(); };
            grpTime.Controls.Add(btnNow);
            grpTime.Controls.Add(MakeLabel("模拟时钟从起始时间开始，按真实时间 1:1 前进（不冻结时间）", 444, 28, 560));

            grpTime.Controls.Add(MakeLabel("模拟时钟:", 16, 62, 84));
            _lblSimNow.Location = new Point(110, 54);
            _lblSimNow.Size = new Size(900, 32);
            _lblSimNow.Font = new Font("Consolas", 14F, FontStyle.Bold);
            _lblSimNow.TextAlign = ContentAlignment.MiddleLeft;
            _lblSimNow.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            grpTime.Controls.Add(_lblSimNow);
            Controls.Add(grpTime);

            // ---------- 文件跟踪 ----------
            var grpTrack = new GroupBox { Text = "文件跟踪（NTFS 时间字段回写）", Location = new Point(12, 250), Size = new Size(1052, 92), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            grpTrack.Controls.Add(MakeLabel("扩展名过滤:", 16, 28, 84));
            _txtExt.Location = new Point(110, 24);
            _txtExt.Size = new Size(380, 23);
            _txtExt.Text = "*";
            _txtExt.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            grpTrack.Controls.Add(_txtExt);
            grpTrack.Controls.Add(MakeLabel("多个用分号分隔，如 .txt;.log;.dat；* 表示全部类型", 504, 28, 520));
            _chkTrack.Text = "跟踪目标进程新建的文件（按扩展名记录）";
            _chkTrack.Location = new Point(16, 56);
            _chkTrack.Size = new Size(440, 22);
            _chkTrack.Checked = true;
            grpTrack.Controls.Add(_chkTrack);
            _chkWrite.Text = "文件关闭时用模拟时间回写 NTFS 时间字段（创建/修改/访问/变更）";
            _chkWrite.Location = new Point(470, 56);
            _chkWrite.Size = new Size(560, 22);
            _chkWrite.Checked = true;
            grpTrack.Controls.Add(_chkWrite);
            Controls.Add(grpTrack);

            // ---------- 控制行 ----------
            _btnStart.Text = "启动";
            _btnStart.Location = new Point(12, 350);
            _btnStart.Size = new Size(150, 36);
            _btnStart.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);
            _btnStart.Click += (s, e) => StartSession();
            Controls.Add(_btnStart);
            _btnClear.Text = "清空记录";
            _btnClear.Location = new Point(172, 350);
            _btnClear.Size = new Size(110, 36);
            _btnClear.Click += (s, e) => ClearRecords();
            Controls.Add(_btnClear);
            _lblStatus.Text = "状态: 空闲";
            _lblStatus.Location = new Point(300, 356);
            _lblStatus.Size = new Size(764, 24);
            _lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            _lblStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(_lblStatus);

            // ---------- 事件记录 ----------
            var grpEvents = new GroupBox { Text = "事件记录", Location = new Point(12, 396), Size = new Size(748, 392), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
            _lvEvents.Dock = DockStyle.Fill;
            _lvEvents.View = View.Details;
            _lvEvents.FullRowSelect = true;
            _lvEvents.GridLines = true;
            _lvEvents.HideSelection = false;
            _lvEvents.Columns.Add("模拟时间", 150);
            _lvEvents.Columns.Add("事件", 52);
            _lvEvents.Columns.Add("PID", 46);
            _lvEvents.Columns.Add("扩展名", 62);
            _lvEvents.Columns.Add("说明", 122);
            _lvEvents.Columns.Add("文件路径", 290);
            grpEvents.Controls.Add(_lvEvents);
            Controls.Add(grpEvents);

            // ---------- 扩展名统计 ----------
            var grpStats = new GroupBox { Text = "按扩展名统计（新建）", Location = new Point(770, 396), Size = new Size(294, 392), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Right };
            _lvStats.Dock = DockStyle.Fill;
            _lvStats.View = View.Details;
            _lvStats.FullRowSelect = true;
            _lvStats.GridLines = true;
            _lvStats.HideSelection = false;
            _lvStats.Columns.Add("扩展名", 70);
            _lvStats.Columns.Add("新建数量", 60);
            _lvStats.Columns.Add("最近文件", 145);
            grpStats.Controls.Add(_lvStats);
            Controls.Add(grpStats);
        }

        private void BrowseProgram()
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "选择要运行的程序";
                dlg.Filter = "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*";
                if (File.Exists(_txtProgram.Text.Trim())) dlg.FileName = _txtProgram.Text.Trim();
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                _txtProgram.Text = dlg.FileName;
                try { _txtWorkDir.Text = Path.GetDirectoryName(dlg.FileName); } catch { }
            }
        }

        private void BrowseWorkDir()
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择工作目录";
                if (Directory.Exists(_txtWorkDir.Text.Trim())) dlg.SelectedPath = _txtWorkDir.Text.Trim();
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                _txtWorkDir.Text = dlg.SelectedPath;
            }
        }

        private void ClearRecords()
        {
            _lvEvents.Items.Clear();
            _lvStats.Items.Clear();
            _statCounts.Clear();
            _statLast.Clear();
        }

        private void StartSession()
        {
            if (_session != null && _session.IsRunning)
            {
                MessageBox.Show(this, "目标进程仍在运行。", "TimeShift", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string exe = _txtProgram.Text.Trim();
            if (exe.Length == 0 || !File.Exists(exe))
            {
                MessageBox.Show(this, "请选择存在可执行文件作为目标程序。", "TimeShift", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string workDir = _txtWorkDir.Text.Trim();
            if (workDir.Length == 0) workDir = Path.GetDirectoryName(Path.GetFullPath(exe));
            if (!Directory.Exists(workDir))
            {
                MessageBox.Show(this, "工作目录不存在：" + workDir, "TimeShift", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            DisposeSession();
            _idleBaseLocal = _dtpBase.Value;
            string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TimeShift", "logs");
            string logPath = Path.Combine(logDir, "session_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".log");
            var opts = new LaunchOptions
            {
                ProgramPath = exe,
                Arguments = _txtArgs.Text,
                WorkingDirectory = workDir,
                BaseLocalTime = _dtpBase.Value,
                TrackFiles = _chkTrack.Checked,
                WriteTimestamps = _chkWrite.Checked,
                ExtensionFilter = string.IsNullOrWhiteSpace(_txtExt.Text) ? "*" : _txtExt.Text.Trim(),
                ToolsDirectory = AppDomain.CurrentDomain.BaseDirectory,
                LogFilePath = logPath
            };
            var session = new SessionController(opts);
            session.EventReceived += ev => OnSessionEvent(session, ev);
            var result = session.Start();
            if (!result.Success)
            {
                session.Dispose();
                UpdateClockLabel();
                MessageBox.Show(this, "启动失败：\r\n" + result.Error, "TimeShift", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            _session = session;
            _btnStart.Enabled = false;
            _lblStatus.Text = string.Format(CultureInfo.InvariantCulture, "状态: 运行中   PID = {0}   日志: {1}", result.Pid, logPath);
            AddEventRow(new SessionEvent
            {
                Kind = SessionEventKind.Launched,
                Pid = result.Pid,
                Path = exe,
                SimulatedUtcTime = session.Simulator.GetSimulatedUtcNow()
            }, "启动", "目标进程已启动（模拟时钟生效）", Color.DarkGreen);
            UpdateClockLabel();
        }

        private void OnSessionEvent(SessionController source, SessionEvent ev)
        {
            if (IsDisposed) return;
            try
            {
                if (IsHandleCreated) BeginInvoke(new Action(() => HandleEventUi(source, ev)));
            }
            catch (InvalidOperationException)
            {
                // Form is closing.
            }
        }

        private void HandleEventUi(SessionController source, SessionEvent ev)
        {
            if (IsDisposed || !ReferenceEquals(source, _session)) return;
            switch (ev.Kind)
            {
                case SessionEventKind.FileCreated:
                    AddEventRow(ev, "新建", ev.Message, Color.Black);
                    UpdateStat(ev);
                    break;
                case SessionEventKind.FileClosed:
                    AddEventRow(ev, "关闭", ev.Message, ev.TimestampWritten ? Color.FromArgb(0, 80, 160) : Color.Firebrick);
                    break;
                case SessionEventKind.ProcessExited:
                    _btnStart.Enabled = true;
                    _lblStatus.Text = string.Format(CultureInfo.InvariantCulture, "状态: 目标进程已退出 (PID = {0}, 退出码 = {1})", ev.Pid, ev.Message);
                    AddEventRow(ev, "退出", "目标进程已退出，退出码 " + ev.Message, Color.DimGray);
                    break;
                case SessionEventKind.Launched:
                    break;
            }
        }

        private static string EventKindText(SessionEventKind kind)
        {
            switch (kind)
            {
                case SessionEventKind.Launched: return "启动";
                case SessionEventKind.FileCreated: return "新建";
                case SessionEventKind.FileClosed: return "关闭";
                case SessionEventKind.ProcessExited: return "退出";
                case SessionEventKind.Error: return "错误";
                default: return "信息";
            }
        }

        private void AddEventRow(SessionEvent ev, string kindText, string message, Color color)
        {
            if (_lvEvents.Items.Count > 3000) _lvEvents.Items.RemoveAt(0);
            string simTime;
            try { simTime = ev.SimulatedUtcTime == default(DateTime) ? "" : ev.SimulatedUtcTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture); }
            catch { simTime = ""; }
            var item = new ListViewItem(simTime);
            item.SubItems.Add(string.IsNullOrEmpty(kindText) ? EventKindText(ev.Kind) : kindText);
            item.SubItems.Add(ev.Pid > 0 ? ev.Pid.ToString(CultureInfo.InvariantCulture) : "");
            item.SubItems.Add(ev.Kind == SessionEventKind.FileCreated || ev.Kind == SessionEventKind.FileClosed ? SessionController.ExtDisplay(ev.Extension) : "");
            item.SubItems.Add(message ?? "");
            item.SubItems.Add(ev.Path ?? "");
            item.ForeColor = color;
            _lvEvents.Items.Add(item);
            if (_lvEvents.Items.Count > 0) _lvEvents.EnsureVisible(_lvEvents.Items.Count - 1);
        }

        private void UpdateStat(SessionEvent ev)
        {
            string key = SessionController.ExtDisplay(ev.Extension);
            int n;
            _statCounts.TryGetValue(key, out n);
            _statCounts[key] = n + 1;
            string last;
            try { last = Path.GetFileName(ev.Path); } catch { last = ev.Path; }
            _statLast[key] = last;

            ListViewItem found = null;
            foreach (ListViewItem it in _lvStats.Items)
            {
                if (string.Equals(it.Text, key, StringComparison.OrdinalIgnoreCase)) { found = it; break; }
            }
            if (found == null)
            {
                found = new ListViewItem(key);
                found.SubItems.Add("");
                found.SubItems.Add("");
                _lvStats.Items.Add(found);
            }
            found.SubItems[1].Text = _statCounts[key].ToString(CultureInfo.InvariantCulture);
            found.SubItems[2].Text = last ?? "";
        }

        private void UpdateClockLabel()
        {
            DateTime local;
            string suffix;
            if (_session != null && _session.IsRunning)
            {
                local = _session.Simulator.GetSimulatedLocalNow();
                suffix = "  [模拟时钟运行中]";
            }
            else if (_session != null)
            {
                local = _session.Simulator.GetSimulatedLocalNow();
                suffix = "  [已停止]";
            }
            else
            {
                local = _idleBaseLocal;
                suffix = "  [未启动]";
            }
            _lblSimNow.Text = local.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + suffix;
        }

        private void DisposeSession()
        {
            var s = _session;
            _session = null;
            _btnStart.Enabled = true;
            if (s != null)
            {
                try { s.Dispose(); } catch { }
            }
        }

        private void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (_session != null && _session.IsRunning)
            {
                var r = MessageBox.Show(this,
                    "目标进程仍在运行。退出本程序后，将不再记录文件事件，也不会回写文件时间戳。\r\n\r\n确定退出吗？",
                    "TimeShift", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (r != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }
            DisposeSession();
            _timer.Stop();
        }
    }
}
