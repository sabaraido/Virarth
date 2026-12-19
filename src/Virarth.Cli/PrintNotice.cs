using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace Virarth;

/// <summary>Print notice at the bottom right of the host's screen; never takes the focus, runs on its own UI thread.</summary>
public sealed class PrintNotice
{
    readonly string _vm;
    NoticeForm? _form;
    readonly ManualResetEventSlim _ready = new();

    public PrintNotice(string vmName)
    {
        _vm = vmName;
        var t = new Thread(() =>
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            _form = new NoticeForm();
            _form.HandleCreated += (_, _) => _ready.Set();
            _ = _form.Handle;
            Application.Run();
        }) { IsBackground = true, Name = "print notice" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        _ready.Wait(5000);
    }

    void Ui(Action<NoticeForm> a)
    {
        if (_form is { IsDisposed: false } f)
            try { f.BeginInvoke(() => a(f)); } catch (InvalidOperationException) { }
    }

    public void Receiving(long bytes) => Ui(f => f.Show("🖨 印刷しています…", $"{_vm} から {Size(bytes)}", null));

    public void Printed(string path) => Ui(f => f.Show("🖨 印刷しました", $"{Path.GetFileName(path)}（クリックで{(IsPdf(path) ? "開く" : "フォルダを開く")}）", path));

    static bool IsPdf(string path) => path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".png", StringComparison.OrdinalIgnoreCase);

    public void Close() => Ui(f => { f.Close(); Application.ExitThread(); });

    static string Size(long b) => b < 1024 ? $"{b} バイト" : b < 1024 * 1024 ? $"{b / 1024} KB" : $"{b / (1024.0 * 1024):0.0} MB";

    sealed class NoticeForm : Form
    {
        readonly Label _title = new() { AutoSize = false, Dock = DockStyle.Top, Height = 26, Font = new Font("Yu Gothic UI", 11f, FontStyle.Bold) };
        readonly Label _detail = new() { AutoSize = false, Dock = DockStyle.Fill, Font = new Font("Yu Gothic UI", 9.5f) };
        readonly System.Windows.Forms.Timer _hide = new() { Interval = 8000 };
        string? _path;

        public NoticeForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(32, 32, 36);
            ForeColor = Color.White;
            Padding = new Padding(14, 10, 14, 10);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(340, 76);
            Controls.Add(_detail);
            Controls.Add(_title);
            _detail.ForeColor = Color.FromArgb(210, 210, 215);
            foreach (Control c in new Control[] { this, _title, _detail })
            {
                c.Click += (_, _) => Open();
                c.Cursor = Cursors.Hand;
            }
            _hide.Tick += (_, _) => { _hide.Stop(); Hide(); };
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008;   // WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW, WS_EX_TOPMOST
                return p;
            }
        }

        public void Show(string title, string detail, string? path)
        {
            _title.Text = title;
            _detail.Text = detail;
            _path = path;
            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
            Location = new Point(area.Right - Width - 12, area.Bottom - Height - 12);
            if (!Visible) Show();
            _hide.Stop();
            if (path is not null) _hide.Start();
        }

        void Open()
        {
            if (_path is not null && File.Exists(_path))
                Process.Start(IsPdf(_path) ? new ProcessStartInfo(_path) { UseShellExecute = true }
                    : new ProcessStartInfo("explorer.exe", $"/select,\"{_path}\"") { UseShellExecute = true });
            _hide.Stop();
            Hide();
        }
    }
}
