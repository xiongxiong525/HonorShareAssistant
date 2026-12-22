using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("荣耀分享助手")]
[assembly: AssemblyDescription("荣耀分享后台 IPC 直连控制面板")]
[assembly: AssemblyProduct("Honor Share Assistant")]
[assembly: AssemblyVersion("2.1.0.0")]
[assembly: AssemblyFileVersion("2.1.0.0")]

namespace HonorShareAssistant
{
    internal static class Native
    {
        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    }

    internal sealed class BridgeException : Exception
    {
        public BridgeException(string message) : base(message) { }
        public BridgeException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// Runs the embedded bridge.js inside the official Hihonornote.exe binary
    /// with ELECTRON_RUN_AS_NODE=1. The official GUI is not opened or automated.
    /// </summary>
    internal sealed class BackendClient : IDisposable
    {
        private const string OfficialExe = @"C:\Program Files\Hihonornote\Hihonornote.exe";
        private const string AddonPath = @"C:\Program Files\Hihonornote\resources\app.asar.unpacked\dist\Release\HnOfficeSdk.node";
        private const string Marker = "@@HS@@ ";
        public static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HonorShareAssistant");
        public static readonly string BridgePath = Path.Combine(DataDir, "bridge.js");

        private readonly Dictionary<int, TaskCompletionSource<int>> _pending = new Dictionary<int, TaskCompletionSource<int>>();
        private readonly object _sync = new object();
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private readonly TaskCompletionSource<bool> _ready = new TaskCompletionSource<bool>();
        private readonly Queue<string> _tail = new Queue<string>();
        private Process _process;
        private int _nextId;
        private volatile bool _disposed;
        private string _fatal;

        public bool IsReady
        {
            get
            {
                Process p = _process;
                if (_disposed || p == null || _ready.Task.Status != TaskStatus.RanToCompletion) return false;
                try { return !p.HasExited; }
                catch { return false; }
            }
        }

        public async Task StartAsync()
        {
            if (!File.Exists(OfficialExe)) throw new BridgeException("未找到荣耀超级工作台，请确认已安装官方工作台。");
            if (!File.Exists(AddonPath)) throw new BridgeException("未找到荣耀后台通信组件，请确认荣耀工作台完整安装。");
            if (_process != null) throw new InvalidOperationException("Backend already started.");

            Directory.CreateDirectory(DataDir);
            using (Stream input = Assembly.GetExecutingAssembly().GetManifestResourceStream("HonorShare.bridge.js"))
            {
                if (input == null) throw new BridgeException("程序资源缺失：bridge.js");
                using (FileStream output = new FileStream(BridgePath, FileMode.Create, FileAccess.Write, FileShare.Read))
                    input.CopyTo(output);
            }

            ProcessStartInfo psi = new ProcessStartInfo(OfficialExe, "\"" + BridgePath + "\"");
            psi.WorkingDirectory = Path.GetDirectoryName(OfficialExe);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.EnvironmentVariables["ELECTRON_RUN_AS_NODE"] = "1";

            Process p = new Process();
            p.StartInfo = psi;
            p.OutputDataReceived += OnOutput;
            p.ErrorDataReceived += OnError;
            p.EnableRaisingEvents = true;
            p.Exited += OnExited;
            lock (_sync) _process = p;

            try
            {
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
            }
            catch (Exception ex)
            {
                Dispose();
                throw new BridgeException("无法启动荣耀后台桥接：" + ex.Message, ex);
            }

            Task completed = await Task.WhenAny(_ready.Task, Task.Delay(12000)).ConfigureAwait(false);
            if (completed != _ready.Task)
            {
                Dispose();
                throw new BridgeException("连接荣耀后台超时。");
            }
            try { await _ready.Task.ConfigureAwait(false); }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void OnError(object sender, DataReceivedEventArgs e)
        {
            if (e.Data == null) return;
            lock (_sync) { AddTail(e.Data); }
        }

        private void AddTail(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            _tail.Enqueue(line.Length > 240 ? line.Substring(0, 240) : line);
            while (_tail.Count > 12) _tail.Dequeue();
        }

        private void OnOutput(object sender, DataReceivedEventArgs e)
        {
            string line = e.Data;
            if (line == null) return;
            int at = line.IndexOf(Marker, StringComparison.Ordinal);
            if (at < 0)
            {
                lock (_sync) AddTail(line);
                return;
            }
            string body = line.Substring(at + Marker.Length).Trim();
            string[] parts = body.Split(new char[] { ' ' }, 4);
            if (parts.Length == 0) return;
            try
            {
                if (parts[0] == "READY")
                {
                    _ready.TrySetResult(true);
                }
                else if (parts[0] == "STATUS" || parts[0] == "SET_DONE")
                {
                    int id = int.Parse(parts[1]);
                    int value = int.Parse(parts[2]);
                    Complete(id, value);
                }
                else if (parts[0] == "ERROR")
                {
                    int id = int.Parse(parts[1]);
                    string message = parts.Length > 2 ? parts[2] : "荣耀后台返回错误。";
                    Fail(id, new BridgeException(message));
                }
                else if (parts[0] == "FATAL")
                {
                    _fatal = parts.Length > 1 ? parts[1] : "荣耀后台初始化失败。";
                    BridgeException ex = new BridgeException("荣耀后台初始化失败：" + _fatal);
                    _ready.TrySetException(ex);
                    FailAll(ex);
                }
                else if (parts[0] == "BYE")
                {
                    // Expected graceful shutdown acknowledgement.
                }
            }
            catch
            {
                // Ignore a malformed diagnostic line; timeouts still protect pending commands.
            }
        }

        private void OnExited(object sender, EventArgs e)
        {
            if (_disposed) return;
            string detail;
            lock (_sync)
            {
                detail = _tail.Count == 0 ? "" : " 最后日志：" + string.Join(" | ", _tail.ToArray());
            }
            BridgeException ex = new BridgeException("荣耀后台桥接进程已退出。" + detail);
            _ready.TrySetException(ex);
            FailAll(ex);
        }

        private void Complete(int id, int value)
        {
            TaskCompletionSource<int> tcs = null;
            lock (_sync)
            {
                if (_pending.TryGetValue(id, out tcs)) _pending.Remove(id);
            }
            if (tcs != null) tcs.TrySetResult(value);
        }

        private void Fail(int id, Exception ex)
        {
            TaskCompletionSource<int> tcs = null;
            lock (_sync)
            {
                if (_pending.TryGetValue(id, out tcs)) _pending.Remove(id);
            }
            if (tcs != null) tcs.TrySetException(ex);
        }

        private void FailAll(Exception ex)
        {
            List<TaskCompletionSource<int>> list = new List<TaskCompletionSource<int>>();
            lock (_sync)
            {
                foreach (TaskCompletionSource<int> t in _pending.Values) list.Add(t);
                _pending.Clear();
            }
            foreach (TaskCompletionSource<int> t in list) t.TrySetException(ex);
        }

        public Task<int> GetStatusAsync()
        {
            return SendCommandAsync("GET", null, 5500, "读取荣耀分享状态超时。");
        }

        public Task<int> SetDiscoveryAsync(bool enabled)
        {
            return SendCommandAsync("SET", enabled ? "1" : "0", 8500,
                enabled ? "开启荣耀分享超时，未确认状态。" : "关闭荣耀分享超时，未确认状态。");
        }

        private async Task<int> SendCommandAsync(string verb, string argument, int timeoutMs, string timeoutMessage)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!IsReady) throw new BridgeException("荣耀后台桥接尚未就绪。");
                int id = Interlocked.Increment(ref _nextId);
                TaskCompletionSource<int> tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_sync) _pending[id] = tcs;
                try
                {
                    string line = verb + " " + id + (argument == null ? "" : " " + argument);
                    _process.StandardInput.WriteLine(line);
                    _process.StandardInput.Flush();
                }
                catch (Exception ex)
                {
                    Fail(id, ex);
                    throw new BridgeException("无法写入荣耀后台桥接进程。", ex);
                }

                Task completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
                if (completed != tcs.Task)
                {
                    Fail(id, new TimeoutException(timeoutMessage));
                    throw new TimeoutException(timeoutMessage);
                }
                return await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Process p = _process;
            _process = null;
            if (p != null)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        try
                        {
                            p.StandardInput.WriteLine("SHUTDOWN 0");
                            p.StandardInput.Close();
                        }
                        catch { }
                        if (!p.WaitForExit(700))
                        {
                            try { p.Kill(); } catch { }
                            try { p.WaitForExit(500); } catch { }
                        }
                    }
                }
                catch { }
                try { p.Dispose(); } catch { }
            }
            BridgeException ex = new BridgeException("荣耀后台桥接已关闭。");
            _ready.TrySetException(ex);
            FailAll(ex);
        }
    }

    internal sealed class PillButton : Control
    {
        private bool _hover;
        private bool _down;
        private readonly bool _outline;
        private bool _danger;

        public PillButton(string text, bool outline)
        {
            _outline = outline;
            Text = text;
            Font = new Font("Microsoft YaHei UI", outline ? 10f : 11.5f, outline ? FontStyle.Regular : FontStyle.Bold);
            Cursor = Cursors.Hand;
            TabStop = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
            BackColor = Color.Transparent;
        }

        public bool Danger
        {
            get { return _danger; }
            set { if (_danger != value) { _danger = value; Invalidate(); } }
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { _down = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (Enabled && (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space))
            {
                OnClick(EventArgs.Empty);
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            RectangleF bounds = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            float radius = bounds.Height / 2f;
            using (GraphicsPath path = Theme.RoundRect(bounds, radius))
            {
                if (_outline)
                {
                    Color fill = !Enabled ? Color.FromArgb(244, 247, 252) : (_down ? Color.FromArgb(231, 240, 254) : (_hover ? Color.FromArgb(244, 249, 255) : Color.White));
                    using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, path);
                    using (Pen p = new Pen(Color.FromArgb(214, 226, 246), Math.Max(1f, Height / 58f))) g.DrawPath(p, path);
                }
                else
                {
                    if (!Enabled)
                    {
                        using (SolidBrush b = new SolidBrush(Color.FromArgb(174, 195, 242))) g.FillPath(b, path);
                    }
                    else
                    {
                        Color top, bottom;
                        if (_danger)
                        {
                            top = _down ? Color.FromArgb(209, 62, 86) : (_hover ? Color.FromArgb(230, 70, 95) : Color.FromArgb(225, 76, 100));
                            bottom = _down ? Color.FromArgb(220, 71, 93) : Color.FromArgb(239, 91, 112);
                        }
                        else
                        {
                            top = _down ? Color.FromArgb(23, 80, 220) : (_hover ? Color.FromArgb(36, 94, 238) : Color.FromArgb(47, 108, 255));
                            bottom = _down ? Color.FromArgb(30, 92, 236) : Color.FromArgb(47, 111, 255);
                        }
                        using (LinearGradientBrush b = new LinearGradientBrush(new RectangleF(0, -2, Width, Height + 4), top, bottom, 90f))
                            g.FillPath(b, path);
                    }
                }

                Color textColor = _outline ? Color.FromArgb(49, 72, 112) : Color.White;
                if (_outline && !Enabled) textColor = Color.FromArgb(152, 166, 191);
                using (SolidBrush tb = new SolidBrush(textColor))
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                {
                    g.DrawString(Text, Font, tb, new RectangleF(8, 0, Width - 16, Height - 1), sf);
                }
            }

            if (Focused && Enabled)
            {
                RectangleF focus = new RectangleF(4, 4, Width - 9, Height - 9);
                using (Pen fp = new Pen(Color.FromArgb(150, 255, 255, 255), 1.5f) { DashStyle = DashStyle.Dot })
                    g.DrawEllipse(fp, focus);
            }
        }
    }

    internal sealed class CaptionButton : Control
    {
        private bool _hover;
        private readonly bool _close;
        public CaptionButton(string text, bool close)
        {
            _close = close;
            Text = text;
            TabStop = false;
            Cursor = Cursors.Hand;
            Font = new Font("Segoe UI Symbol", 10f, FontStyle.Regular);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
        }
        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (_hover)
            {
                using (GraphicsPath path = Theme.RoundRect(new RectangleF(1, 1, Width - 2, Height - 2), Height / 2f))
                using (SolidBrush b = new SolidBrush(_close ? Color.FromArgb(255, 82, 95) : Color.FromArgb(226, 235, 250)))
                    g.FillPath(b, path);
            }
            using (SolidBrush b = new SolidBrush(_hover && _close ? Color.White : Color.FromArgb(102, 121, 153)))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(Text, Font, b, new RectangleF(0, -1, Width, Height), sf);
        }
    }

    internal static class Theme
    {
        public static GraphicsPath RoundRect(RectangleF bounds, float radius)
        {
            float d = radius * 2f;
            GraphicsPath path = new GraphicsPath();
            if (radius <= 0.1f) { path.AddRectangle(bounds); return path; }
            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal sealed class MainForm : Form
    {
        private readonly float _s;
        private readonly PillButton _primary;
        private readonly PillButton _refreshButton;
        private readonly PillButton _folderButton;
        private readonly CaptionButton _minButton;
        private readonly CaptionButton _closeButton;
        private readonly Font _fTitle, _fHero, _fHeroSub, _fStatusTitle, _fStatusDetail, _fSection, _fStep, _fFooter, _fSymbol;
        private string _statusTitle = "正在连接荣耀后台…";
        private string _statusDetail = "通过本机 IPC 读取荣耀分享状态。";
        private StatusKind _statusKind = StatusKind.Busy;
        private bool _busy;
        private bool _isOn;
        private bool _hasStatus;
        private BackendClient _client;

        private enum StatusKind { Idle, Busy, Success, Error }

        public static readonly string LogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"HonorShareAssistant\launcher.log");

        public MainForm()
        {
            Text = "荣耀分享助手";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(245, 249, 255);
            DoubleBuffered = true;
            KeyPreview = true;
            Icon = AppIcon.Extract();
            _s = Math.Max(1f, CreateGraphics().DpiX / 96f);
            ClientSize = new Size(Px(450), Px(612));
            Rectangle workArea = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(
                workArea.Left + (workArea.Width - Width) / 2,
                workArea.Top + (workArea.Height - Height) / 2);

            _fTitle = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
            _fHero = new Font("Microsoft YaHei UI", 23f, FontStyle.Bold);
            _fHeroSub = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);
            _fStatusTitle = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
            _fStatusDetail = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
            _fSection = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            _fStep = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular);
            _fFooter = new Font("Microsoft YaHei UI", 8f, FontStyle.Regular);
            _fSymbol = new Font("Segoe UI Symbol", 36f, FontStyle.Regular);

            _primary = new PillButton("正在连接…", false);
            _primary.Bounds = ScaledRect(20, 310, 410, 54);
            _primary.Click += async delegate { await PrimaryAsync(); };
            Controls.Add(_primary);

            _refreshButton = new PillButton("刷新状态", true);
            _refreshButton.Bounds = ScaledRect(20, 376, 198, 40);
            _refreshButton.Click += async delegate { await RefreshAsync(); };
            Controls.Add(_refreshButton);

            _folderButton = new PillButton("打开接收文件夹", true);
            _folderButton.Bounds = ScaledRect(230, 376, 200, 40);
            _folderButton.Click += delegate { OpenReceiveFolder(); };
            Controls.Add(_folderButton);

            _minButton = new CaptionButton("—", false);
            _minButton.Bounds = ScaledRect(374, 12, 30, 28);
            _minButton.Click += delegate { WindowState = FormWindowState.Minimized; };
            Controls.Add(_minButton);

            _closeButton = new CaptionButton("×", true);
            _closeButton.Bounds = ScaledRect(408, 12, 30, 28);
            _closeButton.Click += delegate { Close(); };
            Controls.Add(_closeButton);

            Shown += async delegate { await RefreshAsync(); };
            FormClosed += delegate { DisposeBackend(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ClassStyle |= 0x20000;
                return cp;
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            using (GraphicsPath path = Theme.RoundRect(new RectangleF(0, 0, Width, Height), Px(20)))
                Region = new Region(path);
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                Native.ReleaseCapture();
                Native.SendMessage(Handle, 0x00A1, (IntPtr)2, IntPtr.Zero);
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) Close();
            base.OnKeyDown(e);
        }

        private int Px(float logical) { return (int)Math.Round(logical * _s); }
        private Rectangle ScaledRect(int x, int y, int w, int h) { return new Rectangle(Px(x), Px(y), Px(w), Px(h)); }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            _primary.Enabled = !busy;
            _refreshButton.Enabled = !busy;
            _folderButton.Enabled = !busy;
            UseWaitCursor = busy;
            Invalidate();
        }

        private async Task RefreshAsync()
        {
            if (_busy) return;
            SetBusy(true);
            SetStatus("正在读取荣耀分享状态…", "通过本机 IPC 直接查询荣耀后台服务。", StatusKind.Busy);
            try
            {
                if (_client == null || !_client.IsReady)
                {
                    DisposeBackend();
                    _client = new BackendClient();
                    Log("CONNECT");
                    await _client.StartAsync();
                }
                int value = await _client.GetStatusAsync();
                ApplyStatus(value);
                Log("STATUS " + value);
            }
            catch (Exception ex)
            {
                Log("ERROR refresh: " + ex);
                DisposeBackend();
                _hasStatus = false;
                _isOn = false;
                _primary.Danger = false;
                _primary.Text = "重试连接";
                SetStatus("连接失败", Friendly(ex), StatusKind.Error);
            }
            finally
            {
                SetBusy(false);
                Invalidate();
            }
        }

        private async Task PrimaryAsync()
        {
            if (_busy) return;
            if (_client == null || !_client.IsReady || !_hasStatus)
            {
                await RefreshAsync();
                return;
            }

            bool target = !_isOn;
            SetBusy(true);
            string action = target ? "开启" : "关闭";
            _primary.Text = "正在" + action + "…";
            _primary.Danger = false;
            SetStatus("正在" + action + "荣耀分享…",
                target ? "通过荣耀后台 IPC 打开“允许被其他设备发现”。" : "通过荣耀后台 IPC 关闭“允许被其他设备发现”。",
                StatusKind.Busy);
            try
            {
                int value = await _client.SetDiscoveryAsync(target);
                ApplyStatus(value);
                Log("SET " + (target ? "ON" : "OFF") + " -> " + value);
            }
            catch (Exception ex)
            {
                Log("ERROR set: " + ex);
                _hasStatus = false;
                _primary.Danger = false;
                _primary.Text = "重试连接";
                SetStatus(action + "失败", Friendly(ex), StatusKind.Error);
            }
            finally
            {
                SetBusy(false);
                Invalidate();
            }
        }

        private void ApplyStatus(int value)
        {
            _isOn = value == 1;
            _hasStatus = true;
            if (_isOn)
            {
                _primary.Text = "关闭荣耀分享";
                _primary.Danger = true;
                SetStatus("允许被发现 · 已开启", "荣耀后台已允许附近设备发现这台电脑。", StatusKind.Success);
            }
            else
            {
                _primary.Text = "开启荣耀分享";
                _primary.Danger = false;
                SetStatus("荣耀分享已关闭", "当前不允许被其他设备发现。点击下方按钮即可开启。", StatusKind.Idle);
            }
        }

        private static string Friendly(Exception ex)
        {
            if (ex is TimeoutException) return "荣耀后台没有及时响应，请点击“刷新状态”重试。";
            string m = ex.Message;
            if (m.Length > 90) m = m.Substring(0, 90) + "…";
            return m;
        }

        private void DisposeBackend()
        {
            BackendClient c = _client;
            _client = null;
            if (c != null) { try { c.Dispose(); } catch { } }
        }

        private void SetStatus(string title, string detail, StatusKind kind)
        {
            _statusTitle = title;
            _statusDetail = detail;
            _statusKind = kind;
            Invalidate();
            Update();
        }

        private void Log(string text)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                File.AppendAllText(LogPath, string.Format("[{0:yyyy-MM-dd HH:mm:ss}] {1}\r\n", DateTime.Now, text), Encoding.UTF8);
            }
            catch { }
        }

        private void OpenReceiveFolder()
        {
            try
            {
                string path = null;
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\HONOR\PCManager\Synergy"))
                {
                    if (key != null) path = key.GetValue("ReceivePath") as string;
                }
                if (string.IsNullOrEmpty(path))
                    path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "HONOR Share");
                if (!Directory.Exists(path)) Directory.CreateDirectory(path);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "打不开接收文件夹：\r\n" + ex.Message, "荣耀分享助手", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;

            using (LinearGradientBrush background = new LinearGradientBrush(ClientRectangle,
                Color.FromArgb(247, 251, 255), Color.FromArgb(234, 243, 255), 90f))
                g.FillRectangle(background, ClientRectangle);

            DrawHeader(g);
            DrawHero(g);
            DrawStatus(g);
            DrawInstructions(g);
        }

        private void DrawHeader(Graphics g)
        {
            RectangleF mark = F(24, 16, 24, 24);
            using (GraphicsPath markPath = Theme.RoundRect(mark, Px(7)))
            using (LinearGradientBrush markBrush = new LinearGradientBrush(mark, Color.FromArgb(48, 116, 255), Color.FromArgb(88, 157, 255), 90f))
                g.FillPath(markBrush, markPath);
            using (SolidBrush wb = new SolidBrush(Color.White))
            using (Font markFont = new Font("Segoe UI Symbol", 9.5f, FontStyle.Bold))
            using (StringFormat c = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString("⇄", markFont, wb, mark, c);
            using (SolidBrush tb = new SolidBrush(Color.FromArgb(28, 47, 82)))
                g.DrawString("荣耀分享助手", _fTitle, tb, F(56, 18, 200, 24));
        }

        private void DrawHero(Graphics g)
        {
            RectangleF rect = R(20, 62, 410, 132);
            using (GraphicsPath path = Theme.RoundRect(rect, Px(23)))
            {
                using (LinearGradientBrush heroBrush = new LinearGradientBrush(rect,
                    Color.FromArgb(39, 104, 255), Color.FromArgb(86, 151, 255), 15f))
                    g.FillPath(heroBrush, path);
                GraphicsState state = g.Save();
                g.SetClip(path);
                using (SolidBrush glow = new SolidBrush(Color.FromArgb(24, 255, 255, 255)))
                {
                    g.FillEllipse(glow, F(322, -44, 180, 180));
                    g.FillEllipse(glow, F(284, 60, 150, 150));
                }
                g.Restore(state);
            }

            using (SolidBrush wb = new SolidBrush(Color.White))
                g.DrawString("荣耀分享", _fHero, wb, F(45, 82, 230, 56));
            using (SolidBrush sb = new SolidBrush(Color.FromArgb(232, 242, 255)))
                g.DrawString("后台直连 · 无需打开官方窗口", _fHeroSub, sb, F(47, 139, 300, 28));
            using (SolidBrush symbol = new SolidBrush(Color.FromArgb(235, 255, 255, 255)))
            using (StringFormat center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString("⇄", _fSymbol, symbol, F(288, 99, 118, 82), center);
        }

        private void DrawStatus(Graphics g)
        {
            RectangleF shadow = R(20, 211, 410, 86);
            RectangleF rect = R(20, 208, 410, 86);
            using (GraphicsPath sp = Theme.RoundRect(shadow, Px(18)))
            using (SolidBrush sb = new SolidBrush(Color.FromArgb(21, 69, 142, 228)))
                g.FillPath(sb, sp);
            using (GraphicsPath path = Theme.RoundRect(rect, Px(18)))
            using (SolidBrush wb = new SolidBrush(Color.White))
            using (Pen bp = new Pen(Color.FromArgb(229, 237, 250), Math.Max(1f, _s)))
            {
                g.FillPath(wb, path);
                g.DrawPath(bp, path);
            }

            Color dotColor;
            if (_statusKind == StatusKind.Success) dotColor = Color.FromArgb(20, 167, 116);
            else if (_statusKind == StatusKind.Error) dotColor = Color.FromArgb(232, 74, 96);
            else if (_statusKind == StatusKind.Idle) dotColor = Color.FromArgb(119, 142, 179);
            else dotColor = Color.FromArgb(47, 108, 255);
            float dot = 9f;
            using (SolidBrush halo = new SolidBrush(Color.FromArgb(30, dotColor)))
                g.FillEllipse(halo, F(38, 223, 17, 17));
            using (SolidBrush db = new SolidBrush(dotColor))
                g.FillEllipse(db, F(42, 227, dot, dot));

            using (SolidBrush tb = new SolidBrush(Color.FromArgb(24, 43, 77)))
                g.DrawString(_statusTitle, _fStatusTitle, tb, F(62, 221, 345, 25));
            using (SolidBrush sb = new SolidBrush(_statusKind == StatusKind.Error ? Color.FromArgb(190, 65, 84) : Color.FromArgb(96, 115, 146)))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter })
                g.DrawString(_statusDetail, _fStatusDetail, sb, new RectangleF(Px(62), Px(246), Px(350), Px(40)), sf);
        }

        private void DrawInstructions(Graphics g)
        {
            using (Pen line = new Pen(Color.FromArgb(219, 231, 248), Math.Max(1f, _s)))
                g.DrawLine(line, Px(22), Px(436), Px(428), Px(436));
            using (SolidBrush sb = new SolidBrush(Color.FromArgb(43, 68, 109)))
                g.DrawString("使用提示", _fSection, sb, F(24, 449, 220, 24));
            using (SolidBrush light = new SolidBrush(Color.FromArgb(47, 108, 255)))
            using (Font small = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold))
                g.DrawString("荣耀分享", small, light, F(346, 451, 90, 22));

            string[] lines = new string[]
            {
                "1   在手机上开启荣耀分享，并打开蓝牙和 WLAN",
                "2   手机上会看到这台电脑，选择即可发送文件",
                "3   电脑收到文件后，点「打开接收文件夹」查看"
            };
            float y = 481;
            using (SolidBrush tb = new SolidBrush(Color.FromArgb(77, 95, 125)))
            {
                for (int i = 0; i < lines.Length; i++)
                {
                    g.DrawString(lines[i], _fStep, tb, F(24, y, 410, 26));
                    y += 27;
                }
            }
            using (SolidBrush fb = new SolidBrush(Color.FromArgb(130, 146, 172)))
                g.DrawString("状态与开关直接走荣耀后台 IPC，不模拟鼠标点击。", _fFooter, fb, F(24, 575, 410, 20));
        }

        private RectangleF F(float x, float y, float w, float h) { return new RectangleF(x * _s, y * _s, w * _s, h * _s); }
        private RectangleF R(float x, float y, float w, float h) { return F(x, y, w, h); }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeBackend();
                _fTitle.Dispose(); _fHero.Dispose(); _fHeroSub.Dispose(); _fStatusTitle.Dispose(); _fStatusDetail.Dispose();
                _fSection.Dispose(); _fStep.Dispose(); _fFooter.Dispose(); _fSymbol.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal static class AppIcon
    {
        public static Icon Extract()
        {
            try { return Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { return SystemIcons.Application; }
        }
    }

    internal static class Program
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string className, string title);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int command);

        [STAThread]
        private static void Main(string[] args)
        {
            bool createdNew;
            using (Mutex mutex = new Mutex(true, @"Local\HonorShareAssistant.SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    IntPtr existing = FindWindow(null, "荣耀分享助手");
                    if (existing != IntPtr.Zero)
                    {
                        ShowWindow(existing, 9);
                        SetForegroundWindow(existing);
                    }
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm());
            }
        }
    }
}
