using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SpotifyQuickLike;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new QuickLikeContext());
    }
}

internal sealed class QuickLikeContext : ApplicationContext
{
    private readonly LikeServer _server = new();
    private readonly QuickLikeForm _window = new();
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _toggleItem;
    private readonly Icon _trayIcon;
    private readonly string? _startupError;
    private bool _exiting;

    public QuickLikeContext()
    {
        try
        {
            _server.StatusChanged += () => { if (!_exiting && _window.IsHandleCreated) _window.BeginInvoke(RefreshStatus); };
            _server.Start();
        }
        catch (Exception ex) { _startupError = $"无法监听 127.0.0.1:{LikeServer.Port}。{ex.GetBaseException().Message}"; }

        using var iconStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("QuickLike.ico")!;
        _trayIcon = new Icon(iconStream);

        _toggleItem = new ToolStripMenuItem("隐藏悬浮按钮", null, (_, _) => ToggleWindow());
        var menu = new ContextMenuStrip();
        menu.Items.Add(_toggleItem);
        menu.Items.Add("测试发送 Like", null, async (_, _) => await SendLikeAsync(fromTray: true));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出程序", null, (_, _) => _window.Close());

        _tray = new NotifyIcon { Icon = _trayIcon, ContextMenuStrip = menu, Text = "Spotify 快速喜欢", Visible = true };
        _tray.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) ToggleWindow(); };

        _window.LikeRequested += async () => await SendLikeAsync();
        _window.FormClosed += OnClosed;
        _window.Show();
        RefreshStatus();
    }

    private void ToggleWindow()
    {
        if (_exiting) return;
        if (_window.Visible) { _window.Hide(); _toggleItem.Text = "显示悬浮按钮"; }
        else { _window.Show(); _window.EnsureOnScreen(); _toggleItem.Text = "隐藏悬浮按钮"; }
    }

    private void RefreshStatus()
    {
        if (_exiting) return;
        var (count, track) = _server.GetStatus();
        _window.SetConnectionStatus(count, _startupError, track);
        _tray.Text = _startupError is not null ? "Spotify 快速喜欢 · 监听失败" :
            count > 0 ? $"Spotify 快速喜欢 · 已连接 {count}" : "Spotify 快速喜欢 · 等待网页连接";
    }

    private async Task SendLikeAsync(bool fromTray = false)
    {
        if (_exiting) return;
        var sent = 0;
        try { if (_startupError is null) sent = await _server.BroadcastLikeAsync(); }
        catch (OperationCanceledException) when (_exiting) { return; }
        if (_exiting) return;

        _window.ShowSendFeedback(sent);
        if (fromTray && !_window.Visible)
        {
            var msg = _startupError ?? (sent > 0 ? $"已发送给 {sent} 个客户端。" : "没有可接收指令的网页客户端。");
            _tray.ShowBalloonTip(1500, "Spotify 快速喜欢", msg, sent > 0 ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }
    }

    private async void OnClosed(object? sender, FormClosedEventArgs e)
    {
        _exiting = true;
        _tray.Visible = false;
        _tray.ContextMenuStrip?.Dispose();
        _tray.Dispose();
        _trayIcon.Dispose();
        await _server.DisposeAsync();
        ExitThread();
    }
}

internal sealed class QuickLikeForm : Form
{
    private static readonly Color OfflineBody = Color.FromArgb(0x1A, 0x20, 0x24), OfflineBorder = Color.FromArgb(0x46, 0x53, 0x5B);
    private static readonly Color OfflineHeart = Color.FromArgb(0x30, 0x3A, 0x40), OfflineInk = Color.FromArgb(0xD2, 0xDD, 0xE2);
    private static readonly Color OnlineBody = Color.FromArgb(0x10, 0x2B, 0x25), OnlineBorder = Color.FromArgb(0x38, 0x74, 0x5E);
    private static readonly Color OnlineHeart = Color.FromArgb(0x21, 0x54, 0x42), OnlineInk = Color.FromArgb(0xB8, 0xF5, 0xDC);
    private static readonly Color WarningInk = Color.FromArgb(0xFF, 0xCF, 0x91);
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpotifyQuickLike", "position.json");

    private readonly System.Windows.Forms.Timer _feedbackTimer = new();
    private readonly System.Windows.Forms.Timer _pulseTimer = new() { Interval = 16 };
    private readonly System.Windows.Forms.Timer _scrollTimer = new() { Interval = 33 };
    private readonly ToolTip _tooltip = new();

    private Point? _pointerStart;
    private Point _windowStart;
    private bool _dragging, _hovered, _liked;
    private int _clientCount;
    private string? _startupError;
    private PlaybackTrack? _track;
    private string _statusText = "等待连接";
    private Color _statusInk = OfflineInk, _pulseColor = OnlineInk;
    private long _pulseStartMs, _scrollStartMs;

    public event Action? LikeRequested;
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x00080000 | 0x00000080 | 0x08000000; return cp; }
    }

    public QuickLikeForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        Text = "Spotify 快速喜欢";
        AccessibleName = "发送 Spotify 喜欢指令";
        AccessibleDescription = "点按发送，拖动可移动位置。也可按住 Alt 并按方向键移动。";
        AccessibleRole = AccessibleRole.PushButton;
        Cursor = Cursors.Hand;
        UpdateScaledSize();

        _feedbackTimer.Tick += (_, _) => { _feedbackTimer.Stop(); RenderStatus(); };
        _pulseTimer.Tick += (_, _) => { if (Environment.TickCount64 - _pulseStartMs >= 120) _pulseTimer.Stop(); PaintLayered(); };
        _scrollTimer.Tick += (_, _) => { if (!Visible) { _scrollTimer.Stop(); return; } PaintLayered(); };
        DpiChanged += (_, _) => { UpdateScaledSize(); EnsureOnScreen(); PaintLayered(); };
        FormClosed += (_, _) => { _feedbackTimer.Stop(); _pulseTimer.Stop(); _scrollTimer.Stop(); _tooltip.Dispose(); };
    }

    protected override void OnLoad(EventArgs e) { base.OnLoad(e); RestorePosition(); PaintLayered(); }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hovered = true; PaintLayered(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hovered = false; PaintLayered(); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _pointerStart = Cursor.Position;
        _windowStart = Location;
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_pointerStart is not { } start || e.Button != MouseButtons.Left) return;
        var cur = Cursor.Position;
        var dx = cur.X - start.X;
        var dy = cur.Y - start.Y;
        var drag = SystemInformation.DragSize;
        if (!_dragging && Math.Abs(dx) < drag.Width && Math.Abs(dy) < drag.Height) return;
        _dragging = true;
        Location = new Point(_windowStart.X + dx, _windowStart.Y + dy);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || _pointerStart is null) return;
        _pointerStart = null;
        Capture = false;
        if (_dragging) { _dragging = false; EnsureOnScreen(); SavePosition(); }
        else LikeRequested?.Invoke();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode is Keys.Space or Keys.Enter) { e.Handled = true; LikeRequested?.Invoke(); return; }
        if (!e.Alt) return;
        var delta = e.KeyCode switch
        {
            Keys.Left => new Size(-16, 0), Keys.Right => new Size(16, 0),
            Keys.Up => new Size(0, -16), Keys.Down => new Size(0, 16), _ => Size.Empty
        };
        if (delta.IsEmpty) return;
        e.Handled = true;
        Location += delta;
        EnsureOnScreen();
        SavePosition();
    }

    internal void SetConnectionStatus(int clientCount, string? startupError, PlaybackTrack? track)
    {
        var changed = _track is not null && track is not null && _track.Id != track.Id;
        if (clientCount == 0 || (_track is not null && track?.Id != _track.Id)) _liked = false;
        _clientCount = clientCount;
        _startupError = startupError;
        _track = track;
        var online = clientCount > 0;
        var hint = online ? $"已连接 {clientCount} 个客户端。点按发送，拖动可移动位置。" : "等待 Spotify 网页脚本连接。拖动可移动位置。";
        _tooltip.SetToolTip(this, startupError ?? (track is null ? hint : $"当前曲目\n{track.Title}\n\n{hint}"));

        if (changed) ShowFeedback("已换歌", OnlineInk, 1700);
        else if (!_feedbackTimer.Enabled || !online) RenderStatus();
        else PaintLayered();
    }

    internal void ShowSendFeedback(int sent)
    {
        if (_startupError is not null) return;
        if (sent > 0) _liked = true;
        ShowFeedback(sent > 0 ? "已发送" : "发送未达", sent > 0 ? OnlineInk : WarningInk, 900);
    }

    private void SetStatusText(string text, Color ink)
    {
        if (_statusText != text) _scrollStartMs = Environment.TickCount64;
        _statusText = text;
        _statusInk = ink;
    }

    private void ShowFeedback(string text, Color ink, int durationMs)
    {
        SetStatusText(text, ink);
        _pulseColor = ink;
        _pulseStartMs = Environment.TickCount64;
        if (Visible && ClientAreaAnimation()) _pulseTimer.Start();
        PaintLayered();
        _feedbackTimer.Stop();
        _feedbackTimer.Interval = durationMs;
        _feedbackTimer.Start();
    }

    private void RenderStatus()
    {
        var (text, ink) = _startupError is not null ? ("监听失败", WarningInk)
            : _clientCount > 0 ? (_track?.Title ?? "已连接", OnlineInk) : ("等待连接", OfflineInk);
        SetStatusText(text, ink);
        PaintLayered();
    }

    internal void EnsureOnScreen() => Location = Clamp(Location, Size, Screen.FromControl(this).WorkingArea);
    private void UpdateScaledSize() { var s = DeviceDpi / 96f; Size = new Size((int)Math.Round(124 * s), (int)Math.Round(52 * s)); }

    private void RestorePosition()
    {
        try
        {
            var pos = JsonSerializer.Deserialize<SavedPos>(File.ReadAllText(SettingsPath));
            if (pos is not null)
            {
                var pt = new Point(pos.X, pos.Y);
                var scr = Screen.AllScreens.FirstOrDefault(x => x.WorkingArea.Contains(pt));
                if (scr is not null) { Location = Clamp(pt, Size, scr.WorkingArea); return; }
            }
        }
        catch { }
        var wa = Screen.PrimaryScreen!.WorkingArea;
        var m = (int)Math.Round(16 * (DeviceDpi / 96f));
        Location = Clamp(new Point(wa.Right - Width - m, wa.Bottom - Height - m), Size, wa);
    }

    private void SavePosition()
    {
        var tmp = $"{SettingsPath}.{Environment.ProcessId}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(tmp, JsonSerializer.Serialize(new SavedPos(Left, Top)));
            File.Move(tmp, SettingsPath, overwrite: true);
        }
        catch { }
    }

    private static Point Clamp(Point p, Size sz, Rectangle wa) => new(
        Math.Clamp(p.X, wa.Left, Math.Max(wa.Left, wa.Right - sz.Width)),
        Math.Clamp(p.Y, wa.Top, Math.Max(wa.Top, wa.Bottom - sz.Height)));

    private void PaintLayered()
    {
        if (!IsHandleCreated || Width <= 0 || Height <= 0) return;
        var s = DeviceDpi / 96f;
        var online = _clientCount > 0;
        var pulseT = _pulseTimer.Enabled ? Math.Clamp((Environment.TickCount64 - _pulseStartMs) / 120f, 0f, 1f) : 1f;
        var pulseA = pulseT < 1f ? (float)Math.Sin(pulseT * Math.PI) : 0f;
        var scale = 1f - 0.06f * pulseA;

        using var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.TranslateTransform(Width / 2f, Height / 2f);
            g.ScaleTransform(scale, scale);
            g.TranslateTransform(-Width / 2f, -Height / 2f);

            var rect = new RectangleF(1f * s, 1f * s, Width - 2f * s, Height - 2f * s);
            using var pill = RoundedRect(rect, rect.Height / 2f);
            using (var bg = new SolidBrush(online ? OnlineBody : OfflineBody)) g.FillPath(bg, pill);
            if (_hovered) using (var hv = new SolidBrush(Color.FromArgb(16, 255, 255, 255))) g.FillPath(hv, pill);
            if (pulseA > 0f) using (var pb = new SolidBrush(Color.FromArgb((int)(72 * pulseA), _pulseColor))) g.FillPath(pb, pill);
            using (var border = new Pen(online ? OnlineBorder : OfflineBorder, 1f * s)) g.DrawPath(border, pill);

            var hb = new RectangleF(10f * s, 10f * s, 32f * s, 32f * s);
            using (var hbg = new SolidBrush(online ? OnlineHeart : OfflineHeart)) g.FillEllipse(hbg, hb);
            using (var hp = new GraphicsPath())
            {
                var ox = 17f * s; var oy = 17f * s; var k = 18f * s / 24f;
                if (_liked)
                {
                    hp.AddLines([
                        new PointF(5.5f * k + ox, 12.5f * k + oy),
                        new PointF(10.2f * k + ox, 17.2f * k + oy),
                        new PointF(19.0f * k + ox, 7.5f * k + oy)
                    ]);
                    using var cpen = new Pen(online ? OnlineInk : OfflineInk, 2.0f * s) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
                    g.DrawPath(cpen, hp);
                }
                else
                {
                    hp.AddLine(12 * k + ox, 20.1f * k + oy, 4.15f * k + ox, 12.45f * k + oy);
                    hp.AddBezier(4.15f * k + ox, 12.45f * k + oy, -0.3f * k + ox, 7.9f * k + oy, 6.2f * k + ox, 1.4f * k + oy, 10.72f * k + ox, 5.94f * k + oy);
                    hp.AddLine(10.72f * k + ox, 5.94f * k + oy, 12 * k + ox, 7.2f * k + oy);
                    hp.AddLine(12 * k + ox, 7.2f * k + oy, 13.28f * k + ox, 5.94f * k + oy);
                    hp.AddBezier(13.28f * k + ox, 5.94f * k + oy, 17.8f * k + ox, 1.4f * k + oy, 24.3f * k + ox, 7.9f * k + oy, 19.85f * k + ox, 12.45f * k + oy);
                    hp.CloseFigure();
                    using var hpen = new Pen(online ? OnlineInk : OfflineInk, 1.4f * s) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
                    g.DrawPath(hpen, hp);
                }
            }

            using var statusFont = new Font("Microsoft YaHei UI", 9.25f, FontStyle.Regular, GraphicsUnit.Point);
            using var statusBrush = new SolidBrush(_statusInk);
            using var sf = new StringFormat(StringFormat.GenericTypographic)
            {
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces
            };

            var textArea = new RectangleF(48f * s, 0f, Width - 58f * s, Height);
            var textSize = g.MeasureString(_statusText, statusFont, int.MaxValue, sf);
            g.SetClip(textArea);
            if (textSize.Width <= textArea.Width)
            {
                _scrollTimer.Stop();
                g.DrawString(_statusText, statusFont, statusBrush, textArea, sf);
            }
            else
            {
                if (Visible && !_scrollTimer.Enabled) _scrollTimer.Start();
                var gap = 24f * s;
                var loopSpan = textSize.Width + gap;
                var elapsedMs = Math.Max(0, Environment.TickCount64 - _scrollStartMs - 1000);
                var offset = (elapsedMs / 1000f * (28f * s)) % loopSpan;
                var drawX = textArea.X - offset;
                g.DrawString(_statusText, statusFont, statusBrush, new RectangleF(drawX, 0f, textSize.Width + 4f * s, Height), sf);
                if (drawX + loopSpan < textArea.Right)
                    g.DrawString(_statusText, statusFont, statusBrush, new RectangleF(drawX + loopSpan, 0f, textSize.Width + 4f * s, Height), sf);
            }
            g.ResetClip();
        }

        var hScreen = GetDC(0);
        var hMem = CreateCompatibleDC(hScreen);
        var hBmp = bmp.GetHbitmap(Color.FromArgb(0));
        var hOld = SelectObject(hMem, hBmp);
        try
        {
            var sz = new NativeSize(Width, Height);
            var src = new NativePoint(0, 0);
            var dst = new NativePoint(Left, Top);
            var blend = new BlendFunction { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(Handle, hScreen, ref dst, ref sz, hMem, ref src, 0, ref blend, 2);
        }
        finally
        {
            SelectObject(hMem, hOld);
            DeleteObject(hBmp);
            DeleteDC(hMem);
            ReleaseDC(0, hScreen);
        }
    }

    private static GraphicsPath RoundedRect(RectangleF r, float rad)
    {
        var d = rad * 2f;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private sealed record SavedPos(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] private readonly struct NativePoint(int x, int y) { public readonly int X = x, Y = y; }
    [StructLayout(LayoutKind.Sequential)] private readonly struct NativeSize(int cx, int cy) { public readonly int CX = cx, CY = cy; }
    [StructLayout(LayoutKind.Sequential)] private struct BlendFunction { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    private static bool ClientAreaAnimation() => SystemParametersInfo(0x1042, 0, out bool enabled, 0) && enabled;

    [DllImport("user32.dll")] private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, out bool pvParam, uint fWinIni);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hWnd, nint hDC);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hDC);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hDC);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hDC, nint hObj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint hObj);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(nint hwnd, nint hdcDst, ref NativePoint pptDst, ref NativeSize psize, nint hdcSrc, ref NativePoint pptSrc, int crKey, ref BlendFunction pblend, int dwFlags);
}
