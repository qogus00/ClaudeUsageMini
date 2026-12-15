// Claude 사용량 미니 상태창 (ClaudeUsageMini)
// - .NET Framework 4.x (Windows 기본 내장) WinForms, 컨트롤 없이 GDI 직접 그리기 → 메모리/CPU 최소
// - claude.ai 웹의 사용량 API(/api/organizations/{org}/usage)를 sessionKey 쿠키로 조회
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("Claude 사용량 미니")]
[assembly: System.Reflection.AssemblyVersion("1.0.2.0")]

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static void Main(string[] args)
    {
        bool created;
        using (var mtx = new Mutex(true, "ClaudeUsageMini_SingleInstance", out created))
        {
            if (!created)
            {
                // 업데이트 직후 재실행이면 이전 프로세스가 끝날 때까지 대기
                if (args.Length == 0 || args[0] != "--updated") return;
                try { if (!mtx.WaitOne(15000)) return; } catch (AbandonedMutexException) { }
            }
            Updater.CleanupOld();
            ThreadPool.QueueUserWorkItem(_ => UsageForm.FixStartupPublic());
            try { SetProcessDPIAware(); } catch { }
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; // TLS 1.2
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new UsageForm());
        }
    }
}

class Row
{
    public string Key, Label;
    public double Pct;
    public DateTime? Reset;
    public bool Sub;
}

class Config
{
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClaudeUsageMini");
    public static readonly string FilePath = Path.Combine(Dir, "config.ini");
    public static readonly string RawPath = Path.Combine(Dir, "last_response.json");
    public Dictionary<string, string> V = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public void Load()
    {
        V.Clear();
        if (!File.Exists(FilePath)) return;
        foreach (var line in File.ReadAllLines(FilePath, Encoding.UTF8))
        {
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith("#") || t.StartsWith(";")) continue;
            int i = t.IndexOf('=');
            if (i > 0) V[t.Substring(0, i).Trim()] = t.Substring(i + 1).Trim();
        }
    }
    public void Save()
    {
        Directory.CreateDirectory(Dir);
        var sb = new StringBuilder();
        sb.AppendLine("# Claude 사용량 미니 설정");
        sb.AppendLine("# 항목 이름 바꾸기: label.<키>=이름   /  숨기기: label.<키>=-");
        sb.AppendLine("# 키 목록은 우클릭 > '응답 원본 열기'에서 확인");
        foreach (var kv in V.OrderBy(k => k.Key)) sb.AppendLine(kv.Key + "=" + kv.Value);
        File.WriteAllText(FilePath, sb.ToString(), new UTF8Encoding(false));
    }
    public string Get(string k, string d = null) { string v; return V.TryGetValue(k, out v) ? v : d; }
    public int GetInt(string k, int d) { int r; return int.TryParse(Get(k), out r) ? r : d; }
    public bool GetBool(string k, bool d) { var v = Get(k); return v == null ? d : v == "1"; }
    public void Set(string k, object v) { V[k] = v is bool ? ((bool)v ? "1" : "0") : Convert.ToString(v, CultureInfo.InvariantCulture); }

    // sessionKey 는 Windows DPAPI(현재 사용자)로 암호화해서 저장
    public string SessionKey
    {
        get
        {
            var e = Get("sessionKeyEnc");
            if (string.IsNullOrEmpty(e)) return null;
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(e), null, DataProtectionScope.CurrentUser)); }
            catch { return null; }
        }
        set { Set("sessionKeyEnc", Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value ?? ""), null, DataProtectionScope.CurrentUser))); }
    }
}

class UsageForm : Form
{
    readonly Config cfg = new Config();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly ToolTip tip = new ToolTip();
    List<Row> rows = new List<Row>();
    string status = "불러오는 중…";
    bool error;
    DateTime lastOk;
    List<KeyValuePair<string, string>> orgs = new List<KeyValuePair<string, string>>();
    bool busy;
    float S = 1f;   // DPI 배율
    Point dragStart;
    bool dragging;

    static readonly Color Bg = Color.FromArgb(30, 30, 30);
    static readonly Color Track = Color.FromArgb(44, 52, 64);
    static readonly Color Blue = Color.FromArgb(43, 125, 233);
    static readonly Color Orange = Color.FromArgb(232, 150, 40);
    static readonly Color Red = Color.FromArgb(225, 70, 60);
    static readonly Color Fg = Color.FromArgb(225, 225, 225);
    static readonly Color Dim = Color.FromArgb(140, 140, 140);
    Font fMain, fSmall, fVer;

    const int IconW = 26, LogoSize = 18;
    const int W = 275, PadX = 7, PadY = 5, RowH = 17;
    const int LabelW = 52, BarW = 70, PctW = 32, RecW = 30;

    public UsageForm()
    {
        cfg.Load();
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Bg;
        DoubleBuffered = true;
        TopMost = cfg.GetBool("topmost", true);
        Text = "Claude 사용량";
        using (var g = CreateGraphics()) S = g.DpiX / 96f;
        fMain = new Font("Malgun Gothic", 8f);
        fSmall = new Font("Malgun Gothic", 7.5f);
        fVer = new Font("Segoe UI", 6f);
        ContextMenuStrip = BuildMenu();
        tip.InitialDelay = 400;
        UpdateSize();
        PlaceWindow(false);

        SystemEvents.DisplaySettingsChanged += (s, e) => BeginInvoke((Action)(() => PlaceWindow(false)));
        timer.Interval = Math.Max(1, cfg.GetInt("intervalMin", 5)) * 60000;
        timer.Tick += (s, e) => Refresh_();
        timer.Start();
    }

    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x80; /* WS_EX_TOOLWINDOW: Alt+Tab 제외 */ return cp; }
    }

    readonly System.Windows.Forms.Timer updTimer = new System.Windows.Forms.Timer();
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        updTimer.Interval = 3600 * 1000;   // 1시간마다 업데이트 확인
        updTimer.Tick += (s, ev) => Updater.CheckAsync(this, false);
        updTimer.Start();
        var first = new System.Windows.Forms.Timer { Interval = 8000 };
        first.Tick += (s, ev) => { first.Stop(); first.Dispose(); Updater.CheckAsync(this, false); };
        first.Start();
        if (string.IsNullOrEmpty(cfg.SessionKey)) AskSessionKey(); else Refresh_();
    }

    int Px(float v) { return (int)Math.Round(v * S); }

    void UpdateSize()
    {
        int n = Math.Max(1, rows.Count);
        int h = PadY * 2 + n * RowH + (error || rows.Count == 0 ? RowH : 0);
        Size = new Size(Px(W), Px(h));
    }

    // ── 위치: 저장된 위치가 유효하면 그 자리, 아니면 가장 오른쪽 모니터 우하단 ──
    Screen RightMost() { return Screen.AllScreens.OrderByDescending(s => s.Bounds.Right).First(); }

    void PlaceWindow(bool reset)
    {
        int x = cfg.GetInt("x", int.MinValue), y = cfg.GetInt("y", int.MinValue);
        Rectangle r = new Rectangle(x, y, Width, Height);
        bool valid = !reset && x != int.MinValue && Screen.AllScreens.Any(s => s.WorkingArea.Contains(new Point(r.Left + 10, r.Top + 10)));
        if (!valid)
        {
            var wa = RightMost().WorkingArea;
            x = wa.Right - Width - Px(8);
            y = wa.Bottom - Height - Px(8);
            if (reset) { cfg.V.Remove("x"); cfg.V.Remove("y"); cfg.Save(); }
        }
        Location = new Point(x, y);
    }

    void KeepBottomAnchored(int oldH)
    {
        // 행 개수가 바뀌어 높이가 변해도 아래쪽 기준으로 위치 유지
        if (oldH != Height) Top += oldH - Height;
    }

    // ── 메뉴 ──
    ToolStripMenuItem miTop, miLock, miStartup, miOrg;
    ContextMenuStrip BuildMenu()
    {
        var m = new ContextMenuStrip();
        m.Items.Add("지금 새로고침", null, (s, e) => Refresh_());
        m.Items.Add("사용량 페이지 열기", null, (s, e) => OpenUrl("https://claude.ai/settings/usage"));
        m.Items.Add(new ToolStripSeparator());
        miTop = new ToolStripMenuItem("항상 위", null, (s, e) => { TopMost = !TopMost; cfg.Set("topmost", TopMost); cfg.Save(); });
        miLock = new ToolStripMenuItem("위치 잠금", null, (s, e) => { cfg.Set("locked", !cfg.GetBool("locked", true)); cfg.Save(); });
        m.Items.Add(miTop);
        m.Items.Add(miLock);
        m.Items.Add("가장 오른쪽 모니터로 위치 초기화", null, (s, e) => PlaceWindow(true));
        var miInt = new ToolStripMenuItem("갱신 주기");
        foreach (int min in new[] { 1, 3, 5, 10, 30 })
        {
            int mm = min;
            var it = new ToolStripMenuItem(min + "분", null, (s, e) => { cfg.Set("intervalMin", mm); cfg.Save(); timer.Interval = mm * 60000; });
            it.Tag = mm;
            miInt.DropDownItems.Add(it);
        }
        miInt.DropDownOpening += (s, e) => { foreach (ToolStripMenuItem it in miInt.DropDownItems) it.Checked = (int)it.Tag == cfg.GetInt("intervalMin", 5); };
        m.Items.Add(miInt);
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("세션키 설정…", null, (s, e) => AskSessionKey());
        miOrg = new ToolStripMenuItem("조직 선택");
        m.Items.Add(miOrg);
        m.Items.Add("응답 원본 열기 (항목 키 확인)", null, (s, e) => { if (File.Exists(Config.RawPath)) OpenUrl(Config.RawPath); });
        m.Items.Add("오류 내용 열기", null, (s, e) => { if (File.Exists(ErrPath)) OpenUrl(ErrPath); });
        m.Items.Add("설정 파일 열기", null, (s, e) => { cfg.Save(); OpenUrl(Config.FilePath); });
        miStartup = new ToolStripMenuItem("Windows 시작 시 실행", null, (s, e) => ToggleStartup());
        m.Items.Add(miStartup);
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("업데이트 확인 (현재 v" + Updater.CurVer + ")", null, (s, e) => Updater.CheckAsync(this, true));
        m.Items.Add("깃허브 페이지 열기", null, (s, e) => OpenUrl("https://github.com/" + Updater.Repo));
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("종료", null, (s, e) => Close());
        m.Opening += (s, e) =>
        {
            miTop.Checked = TopMost;
            miLock.Checked = cfg.GetBool("locked", true);
            miStartup.Checked = IsStartup();
            miOrg.DropDownItems.Clear();
            string cur = cfg.Get("orgId");
            foreach (var o in orgs)
            {
                var id = o.Key;
                var it = new ToolStripMenuItem(o.Value, null, (s2, e2) => { cfg.Set("orgId", id); cfg.Save(); Refresh_(); });
                it.Checked = id == cur;
                miOrg.DropDownItems.Add(it);
            }
            miOrg.Enabled = orgs.Count > 0;
        };
        return m;
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "ClaudeUsageMini";
    static readonly string LocalDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ClaudeUsageMini");
    static readonly string LocalExe = Path.Combine(LocalDir, "ClaudeUsageMini.exe");

    static string RunValue()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k == null ? null : k.GetValue(RunName) as string;
    }
    static string RunPath() { var v = RunValue(); return v == null ? null : v.Trim().Trim('"'); }
    bool IsStartup() { return RunValue() != null; }

    // NAS·네트워크 드라이브 경로는 로그온 직후 아직 연결되지 않았거나 보안 경고에 막혀 시작 실행이 실패함
    static bool IsNetworkPath(string path)
    {
        try
        {
            if (path.StartsWith(@"\\")) return true;
            var root = Path.GetPathRoot(path);
            return !string.IsNullOrEmpty(root) && new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch { return false; }
    }

    // 시작 시 실행할 exe: 로컬이면 현재 exe, 네트워크면 내 PC(LocalAppData)에 복사한 exe
    static string StartupTarget(bool copyIfNeeded)
    {
        string exe = Application.ExecutablePath;
        if (!IsNetworkPath(exe)) return exe;
        if (copyIfNeeded)
        {
            Directory.CreateDirectory(LocalDir);
            bool same = File.Exists(LocalExe) && new FileInfo(LocalExe).Length == new FileInfo(exe).Length
                        && File.GetLastWriteTimeUtc(LocalExe) >= File.GetLastWriteTimeUtc(exe);
            if (!same && !string.Equals(LocalExe, exe, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Copy(exe, LocalExe, true); }
                catch (IOException) { /* 로컬 사본이 실행 중이면 그대로 사용 */ }
            }
        }
        return LocalExe;
    }

    static void SetRun(string target)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) k.SetValue(RunName, "\"" + target + "\"");
    }

    void ToggleStartup()
    {
        if (IsStartup())
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) k.DeleteValue(RunName, false);
            return;
        }
        try
        {
            string target = StartupTarget(true);
            SetRun(target);
            if (!string.Equals(target, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                MessageBox.Show(this, "지금 프로그램이 네트워크 폴더(NAS)에서 실행 중입니다.\n네트워크 경로는 Windows 시작 직후 연결이 늦어 실행되지 않으므로,\n내 PC에 복사본을 만들어 시작 프로그램으로 등록했습니다.\n\n" + target, "Claude 사용량 미니");
        }
        catch (Exception ex) { MessageBox.Show(this, "시작 프로그램 등록 실패: " + ex.Message, "Claude 사용량 미니"); }
    }

    // 실행할 때마다 시작 등록 상태 점검: 등록된 파일이 없거나 네트워크 경로면 바로잡음
    static void FixStartup()
    {
        try
        {
            string reg = RunPath();
            if (reg == null) return;
            bool bad = !File.Exists(reg) || IsNetworkPath(reg);
            if (bad) SetRun(StartupTarget(true));
            else if (string.Equals(reg, LocalExe, StringComparison.OrdinalIgnoreCase) && IsNetworkPath(Application.ExecutablePath))
                StartupTarget(true);   // NAS 쪽이 더 새 버전이면 로컬 사본 갱신
        }
        catch { }
    }

    public static void FixStartupPublic() { FixStartup(); }

    static void OpenUrl(string u) { try { Process.Start(u); } catch { } }

    void AskSessionKey()
    {
        using (var f = new Form())
        {
            f.Text = "Claude 세션키 설정";
            f.FormBorderStyle = FormBorderStyle.FixedDialog;
            f.MaximizeBox = f.MinimizeBox = false;
            f.StartPosition = FormStartPosition.CenterScreen;
            f.TopMost = true;
            f.Font = new Font("Malgun Gothic", 9f);
            f.ClientSize = new Size(Px(460), Px(170));
            var lb = new Label
            {
                Text = "브라우저에서 claude.ai 로그인 → F12 → Application(애플리케이션) → Cookies → https://claude.ai\n→ 'sessionKey' 값(sk-ant-sid…)을 복사해 붙여넣으세요.\n값은 이 PC 사용자 계정으로 암호화되어 저장됩니다.",
                Location = new Point(Px(10), Px(10)),
                Size = new Size(Px(440), Px(60))
            };
            var tb = new TextBox { Location = new Point(Px(10), Px(78)), Width = Px(440), UseSystemPasswordChar = true };
            var ok = new Button { Text = "저장", DialogResult = DialogResult.OK, Location = new Point(Px(290), Px(120)), Size = new Size(Px(75), Px(30)) };
            var cancel = new Button { Text = "취소", DialogResult = DialogResult.Cancel, Location = new Point(Px(375), Px(120)), Size = new Size(Px(75), Px(30)) };
            f.Controls.AddRange(new Control[] { lb, tb, ok, cancel });
            f.AcceptButton = ok; f.CancelButton = cancel;
            if (f.ShowDialog() == DialogResult.OK && tb.Text.Trim().Length > 0)
            {
                var v = tb.Text.Trim();
                cfg.SessionKey = v;
                cfg.V.Remove("orgId");
                cfg.Save();
                Refresh_();
            }
            else if (string.IsNullOrEmpty(cfg.SessionKey)) { SetError("세션키 미설정 · 우클릭"); }
        }
    }

    // ── 데이터 조회 (백그라운드 스레드) ──
    void Refresh_()
    {
        if (busy) return;
        var key = cfg.SessionKey;
        if (string.IsNullOrEmpty(key)) { SetError("세션키 미설정 · 우클릭"); return; }
        busy = true;
        string orgId = cfg.Get("orgId");
        ThreadPool.QueueUserWorkItem(_ =>
        {
            List<Row> res = null; string err = null; List<KeyValuePair<string, string>> orgList = null; string chosen = orgId;
            try
            {
                var js = new JavaScriptSerializer();
                if (string.IsNullOrEmpty(chosen) || orgs.Count == 0)
                {
                    var rawOrg = Get("https://claude.ai/api/organizations", key);
                    var arr = js.DeserializeObject(rawOrg) as IList;
                    if (arr == null) LogErr("[organizations] 배열 아님\r\n" + rawOrg);
                    orgList = new List<KeyValuePair<string, string>>();
                    string pick = null;
                    if (arr != null)
                        foreach (var oo in arr)
                        {
                            var o = oo as Dictionary<string, object>;
                            if (o == null || !o.ContainsKey("uuid")) continue;
                            var id = Convert.ToString(o["uuid"]);
                            var name = o.ContainsKey("name") ? Convert.ToString(o["name"]) : id;
                            orgList.Add(new KeyValuePair<string, string>(id, name));
                            var caps = o.ContainsKey("capabilities") ? o["capabilities"] as IList : null;
                            if (pick == null && caps != null && caps.Contains("raven")) pick = id; // Team/Enterprise 조직 우선
                        }
                    if (orgList.Count == 0) throw new Exception("조직 없음");
                    if (string.IsNullOrEmpty(chosen) || !orgList.Any(o => o.Key == chosen)) chosen = pick ?? orgList[0].Key;
                }
                var raw = Get("https://claude.ai/api/organizations/" + chosen + "/usage", key);
                try { File.WriteAllText(Config.RawPath, raw, new UTF8Encoding(false)); } catch { }
                res = Parse(js.Deserialize<Dictionary<string, object>>(raw));
            }
            catch (WebException we)
            {
                var hr = we.Response as HttpWebResponse;
                int code = hr != null ? (int)hr.StatusCode : 0;
                err = code == 401 || code == 403 ? "인증 실패(" + code + ") · 세션키 재설정" : code > 0 ? "HTTP " + code : "네트워크 오류";
            }
            catch (HttpFail hf) { err = hf.Message; }
            catch (Exception ex) { err = "오류: " + ex.Message; }

            try
            {
                BeginInvoke((Action)(() =>
                {
                    busy = false;
                    if (orgList != null) orgs = orgList;
                    if (chosen != orgId) { cfg.Set("orgId", chosen); cfg.Save(); }
                    if (err != null) { SetError(err); return; }
                    int oldH = Height;
                    rows = res; error = false; lastOk = DateTime.Now;
                    status = null;
                    UpdateSize(); KeepBottomAnchored(oldH);
                    SetNormalTip("마지막 갱신 " + lastOk.ToString("HH:mm:ss") + "\n더블클릭: 사용량 페이지 · 우클릭: 메뉴");
                    Invalidate();
                }));
            }
            catch { busy = false; }
        });
    }

    void SetError(string msg)
    {
        int oldH = Height;
        error = true; status = msg;
        UpdateSize(); KeepBottomAnchored(oldH);
        SetNormalTip(msg + (lastOk != default(DateTime) ? "\n(표시값: " + lastOk.ToString("HH:mm") + " 기준)" : ""));
        Invalidate();
    }

    public static readonly string ErrPath = Path.Combine(Path.GetDirectoryName(Config.FilePath), "last_error.txt");
    static bool useCurl;   // .NET 요청이 차단되면 Windows 내장 curl.exe 로 전환

    static string Get(string url, string sessionKey)
    {
        if (!useCurl)
        {
            try { return GetNet(url, sessionKey); }
            catch (WebException we)
            {
                var hr = we.Response as HttpWebResponse;
                string body = "";
                if (hr != null) try { using (var sr = new StreamReader(hr.GetResponseStream())) body = sr.ReadToEnd(); } catch { }
                LogErr("[.NET] " + url + " → " + (hr != null ? (int)hr.StatusCode : 0) + "\r\n" + body);
                if (hr == null || ((int)hr.StatusCode != 403 && (int)hr.StatusCode != 401)) throw;
                // 403/401 → curl 로 한 번 더 시도
            }
        }
        string res = GetCurl(url, sessionKey);
        useCurl = true;
        return res;
    }

    static void LogErr(string s)
    {
        try { File.WriteAllText(ErrPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\r\n" + (s.Length > 4000 ? s.Substring(0, 4000) : s), new UTF8Encoding(false)); } catch { }
    }

    public class HttpFail : Exception { public int Code; public HttpFail(int c, string m) : base(m) { Code = c; } }

    static string GetCurl(string url, string sessionKey)
    {
        string curl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "curl.exe");
        if (!File.Exists(curl)) throw new HttpFail(403, "curl 없음");
        var psi = new ProcessStartInfo(curl,
            "-s --compressed --max-time 15 -w \"\\n%{http_code}\" " +
            "-H \"Accept: application/json\" " +
            "-H \"Accept-Language: ko-KR,ko;q=0.9\" " +
            "-H \"anthropic-client-platform: web_claude_ai\" " +
            "-H \"Referer: https://claude.ai/settings/usage\" " +
            "-A \"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36\" " +
            "-b \"" + CookieStr(sessionKey).Replace("\"", "") + "\" \"" + url + "\"")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
        };
        using (var p = Process.Start(psi))
        {
            string outp = p.StandardOutput.ReadToEnd();
            p.WaitForExit(20000);
            int nl = outp.LastIndexOf('\n');
            int code; int.TryParse(nl >= 0 ? outp.Substring(nl + 1).Trim() : "", out code);
            string body = nl >= 0 ? outp.Substring(0, nl) : outp;
            if (code == 200) return body;
            LogErr("[curl] " + url + " → " + code + "\r\n" + body);
            bool cf = body.Contains("Just a moment") || body.Contains("cf-") || body.Contains("cloudflare");
            throw new HttpFail(code, cf ? "Cloudflare 차단(" + code + ")" : code == 401 || code == 403 ? "인증 실패(" + code + ") · 세션키 재설정" : "HTTP " + code);
        }
    }

    // "이름=값" 형태로 넣으면 그대로, 값만 넣으면 sessionKey=값
    static string CookieStr(string k) { return k.Contains("=") ? k : "sessionKey=" + k; }

    static string GetNet(string url, string sessionKey)
    {
        var rq = (HttpWebRequest)WebRequest.Create(url);
        rq.Method = "GET";
        rq.Timeout = 15000;
        rq.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        rq.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
        rq.Accept = "application/json";
        rq.Referer = "https://claude.ai/settings/usage";
        rq.Headers["Accept-Language"] = "ko-KR,ko;q=0.9,en;q=0.8";
        rq.Headers["anthropic-client-platform"] = "web_claude_ai";
        rq.Headers["Cookie"] = CookieStr(sessionKey);
        using (var rs = (HttpWebResponse)rq.GetResponse())
        using (var sr = new StreamReader(rs.GetResponseStream(), Encoding.UTF8))
            return sr.ReadToEnd();
    }

    List<Row> Parse(Dictionary<string, object> d)
    {
        var list = new List<Row>();
        foreach (var kv in d)
        {
            var o = kv.Value as Dictionary<string, object>;
            if (o == null || !o.ContainsKey("utilization") || o["utilization"] == null) continue;
            string label = cfg.Get("label." + kv.Key) ?? DefaultLabel(kv.Key);
            if (label == "-") continue;
            var r = new Row { Key = kv.Key, Label = label, Pct = Convert.ToDouble(o["utilization"], CultureInfo.InvariantCulture) };
            if (o.ContainsKey("resets_at") && o["resets_at"] != null)
            {
                DateTime t;
                if (DateTime.TryParse(Convert.ToString(o["resets_at"]), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t))
                    r.Reset = DateTime.SpecifyKind(t, DateTimeKind.Utc).ToLocalTime();
            }
            r.Sub = kv.Key != "five_hour" && kv.Key != "seven_day";
            list.Add(r);
        }
        Func<Row, int> ord = r => r.Key == "five_hour" ? 0 : r.Key == "seven_day" ? 1 : 2;
        return list.OrderBy(ord).ThenBy(r => r.Key).ToList();
    }

    static string DefaultLabel(string k)
    {
        string l = k.ToLowerInvariant();
        if (l == "five_hour") return "세션";
        if (l == "seven_day") return "주간";
        if (l.Contains("cowork")) return "Cowork";
        if (l.Contains("chat")) return "채팅";
        if (l.Contains("opus")) return "Opus";
        if (l.Contains("sonnet")) return "Sonnet";
        if (l.Contains("oauth") || l.Contains("code")) return "Code";
        var s = k.StartsWith("seven_day_") ? k.Substring(10) : k;
        return s.Length > 7 ? s.Substring(0, 7) : s;
    }

    // ── 그리기 ──
    static readonly Color Sky = Color.FromArgb(110, 195, 255);      // 권장선
    static readonly Color OverRed = Color.FromArgb(240, 140, 140);  // 권장 초과분
    Bitmap logoCache; int logoPx;

    // 주간 권장 사용률: 월~금 5일 균등 분할, 오늘 포함 경과 근무일 / 5
    static double RecommendedPct(DateTime? reset)
    {
        DateTime now = DateTime.Now;
        DateTime start = reset.HasValue ? reset.Value.AddDays(-7) : now.Date.AddDays(-(int)now.DayOfWeek);
        int n = 0;
        for (var d = start.Date; d <= now.Date; d = d.AddDays(1))
        {
            if (d < start.Date) continue;
            if (d.DayOfWeek != DayOfWeek.Saturday && d.DayOfWeek != DayOfWeek.Sunday) n++;
        }
        return Math.Min(5, n) * 20.0;
    }

    Bitmap GetLogo(int px)
    {
        if (logoCache != null && logoPx == px) return logoCache;
        Image src = null;
        try
        {
            string ext = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "logo.png");
            if (File.Exists(ext)) src = Image.FromFile(ext);
            else
            {
                var st = typeof(UsageForm).Assembly.GetManifestResourceStream("logo.png");
                if (st != null) src = Image.FromStream(st);
            }
        }
        catch { }
        if (src == null) return null;
        var bmp = new Bitmap(px, px);
        using (var g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(src, 0, 0, px, px);
        }
        src.Dispose();
        if (logoCache != null) logoCache.Dispose();
        logoCache = bmp; logoPx = px;
        return bmp;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        using (var border = new Pen(Color.FromArgb(60, 60, 60))) g.DrawRectangle(border, 0, 0, Width - 1, Height - 1);

        // 왼쪽 로고 영역
        int lp = Px(LogoSize);
        var logo = GetLogo(lp);
        bool showVer = Height >= Px(44);
        int vh = Px(10);
        int ly = showVer ? (Height - lp - vh) / 2 : (Height - lp) / 2;
        bool dimIcon = updateVer != null && !blinkOn;   // 업데이트 필요 시 점멸(꺼진 단계)
        if (logo != null)
        {
            if (dimIcon)
            {
                using (var ia = new System.Drawing.Imaging.ImageAttributes())
                {
                    var cm = new System.Drawing.Imaging.ColorMatrix(); cm.Matrix33 = 0.18f;
                    ia.SetColorMatrix(cm);
                    g.DrawImage(logo, new Rectangle(Px(PadX - 1), ly, lp, lp), 0, 0, lp, lp, GraphicsUnit.Pixel, ia);
                }
            }
            else g.DrawImage(logo, Px(PadX - 1), ly);
        }
        Color verColor = updateVer == null ? Dim : (blinkOn ? Orange : Color.FromArgb(60, 60, 60));
        if (showVer)
            TextRenderer.DrawText(g, Updater.CurVer, fVer, new Rectangle(0, ly + lp + Px(1), Px(IconW + 2), vh), verColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.Top | TextFormatFlags.NoPadding);
        using (var sep = new Pen(Color.FromArgb(50, 50, 50))) g.DrawLine(sep, Px(IconW + 2), Px(PadY + 2), Px(IconW + 2), Height - Px(PadY + 2));

        int y = PadY;
        var ci = new CultureInfo("ko-KR");
        foreach (var r in rows)
        {
            int x = IconW + PadX;
            Color txt = error ? Dim : Fg;
            string lab = r.Sub ? "└" + r.Label : r.Label;
            TextRenderer.DrawText(g, lab, r.Sub ? fSmall : fMain, new Rectangle(Px(x), Px(y), Px(LabelW), Px(RowH)), r.Sub ? Dim : txt, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            x += LabelW;
            int bh = 6, by = y + (RowH - bh) / 2;
            int bx = Px(x), bw = Px(BarW), bys = Px(by), bhs = Px(bh);
            using (var b = new SolidBrush(Track)) FillRound(g, b, bx, bys, bw, bhs);
            double p = Math.Max(0, Math.Min(100, r.Pct));
            bool weekly = r.Key.StartsWith("seven_day");
            double rec = weekly ? RecommendedPct(r.Reset) : -1;
            Color c = weekly ? Blue : (p >= 95 ? Red : p >= 80 ? Orange : Blue);
            if (error) c = Color.FromArgb(90, 90, 90);
            int fw = (int)Math.Round(bw * p / 100.0);
            if (fw > 0)
            {
                int fwd = Math.Max(fw, bhs);
                using (var path = RoundPath(bx, bys, fwd, bhs))
                {
                    var old = g.Clip;
                    g.SetClip(path, CombineMode.Intersect);
                    using (var b = new SolidBrush(c)) g.FillRectangle(b, bx, bys, fwd, bhs);
                    if (rec >= 0 && p > rec && !error)
                    {
                        int rx = bx + (int)Math.Round(bw * rec / 100.0);
                        using (var b = new SolidBrush(OverRed)) g.FillRectangle(b, rx, bys, bx + fwd - rx, bhs);
                    }
                    g.Clip = old;
                }
            }
            if (rec >= 0)
            {
                int mx = bx + (int)Math.Round(bw * rec / 100.0);
                int lw = Math.Max(1, Px(1.5f)), ow = lw + Math.Max(2, Px(1f));
                using (var b = new SolidBrush(Bg)) g.FillRectangle(b, mx - ow / 2, Px(by - 3), ow, Px(bh + 6));
                using (var b = new SolidBrush(Sky)) g.FillRectangle(b, mx - lw / 2, Px(by - 3), lw, Px(bh + 6));
            }
            x += BarW + 3;
            TextRenderer.DrawText(g, Math.Round(r.Pct) + "%", fMain, new Rectangle(Px(x), Px(y), Px(PctW), Px(RowH)), txt, TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.NoPadding);
            x += PctW;
            if (rec >= 0)
                TextRenderer.DrawText(g, "/" + rec + "%", fSmall, new Rectangle(Px(x + 2), Px(y), Px(RecW), Px(RowH)), error ? Dim : Sky, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
            x += RecW + 4;
            if (r.Reset.HasValue)
            {
                var t = r.Reset.Value;
                string rs = t.Date == DateTime.Today ? t.ToString("HH:mm") : t.ToString("ddd HH:mm", ci);
                TextRenderer.DrawText(g, rs, fSmall, new Rectangle(Px(x), Px(y), Px(W - x - PadX), Px(RowH)), Dim, TextFormatFlags.VerticalCenter | TextFormatFlags.Right | TextFormatFlags.NoPadding);
            }
            y += RowH;
        }
        if (error || rows.Count == 0)
        {
            TextRenderer.DrawText(g, status ?? "", fSmall, new Rectangle(Px(IconW + PadX), Px(y), Px(W - IconW - PadX * 2), Px(RowH)), error ? Red : Dim, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        }
    }

    static GraphicsPath RoundPath(int x, int y, int w, int h)
    {
        var path = new GraphicsPath();
        int d = h; if (w < d) w = d;
        path.AddArc(x, y, d, d, 90, 180);
        path.AddArc(x + w - d, y, d, d, 270, 180);
        path.CloseFigure();
        return path;
    }

    static void FillRound(Graphics g, Brush b, int x, int y, int w, int h)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = new GraphicsPath())
        {
            int d = h;
            if (w < d) w = d;
            path.AddArc(x, y, d, d, 90, 180);
            path.AddArc(x + w - d, y, d, d, 270, 180);
            path.CloseFigure();
            g.FillPath(b, path);
        }
        g.SmoothingMode = SmoothingMode.None;
    }

    // ── 마우스: 잠금 해제 시 드래그 이동, 더블클릭 시 사용량 페이지 ──
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && !cfg.GetBool("locked", true)) { dragging = true; dragStart = e.Location; }
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragging)
        {
            if (Math.Abs(e.X - dragStart.X) + Math.Abs(e.Y - dragStart.Y) > 2) moved = true;
            Location = new Point(Left + e.X - dragStart.X, Top + e.Y - dragStart.Y);
        }
        bool inIcon = e.X < Px(IconW + 2);
        if (inIcon != tipInIcon) { tipInIcon = inIcon; ApplyTip(); }
    }
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (tipInIcon) { tipInIcon = false; ApplyTip(); }
    }
    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        // 점멸 중인 로고를 클릭하면 바로 업데이트 확인
        if (e.Button == MouseButtons.Left && !moved && updateVer != null && e.X < Px(IconW + 2)) Updater.CheckAsync(this, true);
        moved = false;
    }

    // ── 업데이트 알림 표시(로고·버전 점멸 + 툴팁) ──
    string updateVer; bool blinkOn = true, tipInIcon, moved;
    string normalTip = "";
    System.Windows.Forms.Timer blinkTimer;

    void SetNormalTip(string t) { normalTip = t; ApplyTip(); }
    void ApplyTip()
    {
        string t = tipInIcon && updateVer != null
            ? "업데이트 필요\n새 버전 v" + updateVer + " 사용 가능 (현재 v" + Updater.CurVer + ")\n로고를 클릭하면 업데이트합니다."
            : tipInIcon ? "Claude 사용량 미니 v" + Updater.CurVer + " (최신 버전)" : normalTip;
        tip.SetToolTip(this, t);
    }
    Rectangle IconRect() { return new Rectangle(0, 0, Px(IconW + 3), Height); }

    public void SetUpdateAvailable(string ver)
    {
        if (ver == updateVer) return;
        updateVer = ver;
        if (ver != null)
        {
            if (blinkTimer == null)
            {
                blinkTimer = new System.Windows.Forms.Timer { Interval = 600 };
                blinkTimer.Tick += (s, e) => { blinkOn = !blinkOn; Invalidate(IconRect()); };
            }
            blinkTimer.Start();
        }
        else if (blinkTimer != null) { blinkTimer.Stop(); blinkOn = true; }
        ApplyTip();
        Invalidate(IconRect());
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (dragging) { dragging = false; cfg.Set("x", Left); cfg.Set("y", Top); cfg.Save(); }
    }
    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button == MouseButtons.Left) OpenUrl("https://claude.ai/settings/usage");
    }
}


// ── 자동 업데이트: 깃허브 저장소의 version.txt 와 exe 를 확인 ──
static class Updater
{
    public const string Repo = "qogus00/ClaudeUsageMini";
    const string Raw = "https://raw.githubusercontent.com/" + Repo + "/main/";
    public static readonly string CurVer = Ver3(typeof(Updater).Assembly.GetName().Version);
    static bool busy; static string notified;

    static string Ver3(Version v) { return v.Major + "." + v.Minor + "." + Math.Max(0, v.Build); }

    static string ExePath { get { return Application.ExecutablePath; } }

    public static void CleanupOld()
    {
        try { var o = ExePath + ".old"; if (File.Exists(o)) File.Delete(o); } catch { }
    }

    static byte[] Download(string url)
    {
        var rq = (HttpWebRequest)WebRequest.Create(url + (url.Contains("?") ? "&" : "?") + "t=" + DateTime.UtcNow.Ticks);
        rq.UserAgent = "ClaudeUsageMini/" + CurVer;
        rq.Timeout = 30000;
        rq.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        rq.Headers["Cache-Control"] = "no-cache";
        using (var rs = rq.GetResponse())
        using (var st = rs.GetResponseStream())
        using (var ms = new MemoryStream())
        {
            st.CopyTo(ms);
            return ms.ToArray();
        }
    }

    // version.txt: 1행 = 버전(예 1.0.1), 2행부터 = 변경 내용(선택)
    public static void CheckAsync(Form owner, bool manual)
    {
        if (busy) return;
        busy = true;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string ver = null, notes = "", err = null;
            try
            {
                var txt = Encoding.UTF8.GetString(Download(Raw + "version.txt")).Replace("\r", "").Trim('\uFEFF', ' ', '\n');
                var lines = txt.Split('\n');
                ver = lines[0].Trim().TrimStart('v', 'V');
                if (lines.Length > 1) notes = string.Join("\n", lines.Skip(1).ToArray()).Trim();
            }
            catch (Exception ex) { err = ex.Message; }
            owner.BeginInvoke((Action)(() =>
            {
                busy = false;
                if (err != null) { if (manual) MessageBox.Show(owner, "업데이트 확인 실패: " + err, "Claude 사용량 미니"); return; }
                Version nv, cv;
                if (!Version.TryParse(ver, out nv) || !Version.TryParse(CurVer, out cv)) return;
                var uf = owner as UsageForm;
                if (uf != null) uf.SetUpdateAvailable(nv > cv ? ver : null);
                if (nv <= cv) { if (manual) MessageBox.Show(owner, "최신 버전입니다. (v" + CurVer + ")", "Claude 사용량 미니"); return; }
                if (!manual && notified == ver) return;   // 같은 버전은 자동 알림 1회만
                notified = ver;
                var msg = "새 버전 v" + ver + " 이(가) 있습니다. (현재 v" + CurVer + ")\n" +
                          (notes.Length > 0 ? "\n" + notes + "\n" : "") +
                          "\n확인을 누르면 업데이트 후 자동으로 다시 실행됩니다.";
                if (MessageBox.Show(owner, msg, "Claude 사용량 미니 업데이트", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) == DialogResult.OK)
                    Apply(owner);
            }));
        });
    }

    static void Apply(Form owner)
    {
        owner.Cursor = Cursors.WaitCursor;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string err = null;
            try
            {
                var data = Download(Raw + "ClaudeUsageMini.exe");
                if (data.Length < 10000 || data[0] != (byte)'M' || data[1] != (byte)'Z') throw new Exception("내려받은 파일이 올바른 실행 파일이 아닙니다.");
                string exe = ExePath, tmp = exe + ".new", old = exe + ".old";
                File.WriteAllBytes(tmp, data);
                if (File.Exists(old)) File.Delete(old);
                File.Move(exe, old);           // 실행 중인 exe 는 이름 변경이 가능
                try { File.Move(tmp, exe); }
                catch { File.Move(old, exe); throw; }
            }
            catch (Exception ex) { err = ex.Message; }
            owner.BeginInvoke((Action)(() =>
            {
                owner.Cursor = Cursors.Default;
                if (err != null) { MessageBox.Show(owner, "업데이트 실패: " + err, "Claude 사용량 미니"); return; }
                try { Process.Start(new ProcessStartInfo(ExePath, "--updated") { UseShellExecute = false }); } catch { }
                Application.Exit();
            }));
        });
    }
}
