// Mailigence portable launcher (C# 5 / .NET Framework 4.8, compiled by csc.exe).
//
// What it does, in order:
//   1. creates %LOCALAPPDATA%\Mailigence\{pgdata,logs}
//   2. writes a local config (.env) with a freshly generated encryption key
//   3. initializes + starts the bundled PostgreSQL on 127.0.0.1:5433
//   4. creates the mailigence role/database when missing
//   5. starts the bundled Python backend on 127.0.0.1:8765
//   6. waits for /api/health, then opens the default browser
//   7. sits in the notification area; on exit it stops the backend and the DB
//
// The user never sees a console, a terminal or a database. That is the whole
// point: the target audience double-clicks one icon and expects a browser tab.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("Mailigence")]
[assembly: AssemblyProduct("Mailigence")]
[assembly: AssemblyDescription("Mailigence 本地启动器")]
[assembly: AssemblyCompany("Mailigence")]
[assembly: AssemblyVersion("0.2.0.0")]
[assembly: AssemblyFileVersion("0.2.0.0")]

namespace MailigenceLauncher
{
    internal static class Program
    {
        private const string PgSuperUser = "postgres";
        private const string PgSuperPassword = "postgres_dev_pw";
        private const string AppDbUser = "mailigence";
        private const string AppDbPassword = "mailigence_dev_pw";
        private const string AppDbName = "mailigence";
        private const int PgPort = 5433;
        private const int ApiPortFirst = 8765;
        private const int ApiPortLast = 8785;
        // Shared with `--quit`; the name is per-session, so two Windows users
        // running their own copy never signal each other.
        private const string QuitEventName = "MailigenceQuitRequest";

        private static string _root;
        private static string _dataDir;
        private static string _logFile;
        private static string _pgBin;
        private static string _pgData;
        private static string _python;
        private static string _envFile;
        private static int _apiPort;
        private static Process _backend;
        private static NotifyIcon _tray;
        private static Form _pump;
        private static Mutex _mutex;
        private static EventWaitHandle _quitEvent;
        private static bool _shuttingDown;
        private static readonly object _logLock = new object();

        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // `Mailigence.exe --quit` asks a running instance to shut down
            // cleanly. It is the escape hatch when the tray icon is hidden and
            // the user (or a stuck session) needs the database stopped properly.
            if (args.Length > 0 && args[0] == "--quit")
            {
                RequestQuit();
                return;
            }

            bool created;
            _mutex = new Mutex(true, "MailigencePortableLauncher", out created);
            if (!created)
            {
                // Already running from a previous double-click: just bring the
                // UI back instead of starting a second database on the same files.
                int running = ProbeRunningPort();
                if (running > 0) OpenUrl("http://127.0.0.1:" + running);
                return;
            }

            _root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            _dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Mailigence");
            Directory.CreateDirectory(_dataDir);
            Directory.CreateDirectory(Path.Combine(_dataDir, "logs"));
            _logFile = Path.Combine(_dataDir, "logs", "launcher.log");
            _envFile = Path.Combine(_dataDir, "mailigence.env");
            _pgBin = Path.Combine(_root, "pgsql", "bin");
            _pgData = Path.Combine(_dataDir, "pgdata");
            _python = Path.Combine(_root, "runtime", "python", "python.exe");

            Log("---- launcher start; root=" + _root);

            _pump = new Form();
            _pump.Text = "Mailigence";
            _pump.ShowInTaskbar = false;
            _pump.FormBorderStyle = FormBorderStyle.None;
            _pump.StartPosition = FormStartPosition.Manual;
            _pump.Location = new Point(-32000, -32000);
            _pump.Size = new Size(1, 1);
            // A plain WM_CLOSE (logoff, `taskkill` without /F, installer
            // uninstall hook) must take the graceful path too — killing the
            // launcher outright would leave PostgreSQL running with a dirty
            // shutdown.
            _pump.FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (!_shuttingDown)
                {
                    e.Cancel = true;
                    BeginShutdown();
                }
            };

            BuildTray();

            // Named event rather than window messages: a second process can
            // trigger a graceful shutdown even when the launcher's window is
            // hidden, which WM_CLOSE-based tooling does not reach reliably.
            bool quitEventNew;
            _quitEvent = new EventWaitHandle(
                false, EventResetMode.AutoReset, QuitEventName, out quitEventNew);
            Thread quitWaiter = new Thread(WaitForQuitRequest);
            quitWaiter.IsBackground = true;
            quitWaiter.Start();

            Thread worker = new Thread(Startup);
            worker.IsBackground = true;
            worker.Start();

            Application.Run(_pump);
        }

        private static void RequestQuit()
        {
            try
            {
                using (EventWaitHandle ev = EventWaitHandle.OpenExisting(QuitEventName))
                {
                    ev.Set();
                }
            }
            catch (Exception)
            {
                // Nothing running: quitting is already the desired state.
            }
        }

        private static void WaitForQuitRequest()
        {
            while (true)
            {
                try
                {
                    if (_quitEvent.WaitOne(1000))
                    {
                        Ui(delegate { BeginShutdown(); });
                        return;
                    }
                }
                catch (Exception)
                {
                    return;
                }
            }
        }

        // ---- tray ----------------------------------------------------------
        private static void BuildTray()
        {
            _tray = new NotifyIcon();
            _tray.Icon = SystemIcons.Application;
            _tray.Text = "Mailigence 正在启动…";
            _tray.Visible = true;

            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("打开 Mailigence", null, delegate { OpenUi(); });
            menu.Items.Add("打开数据文件夹", null, delegate { OpenFolder(_dataDir); });
            menu.Items.Add("查看启动日志", null, delegate { OpenFolder(_logFile); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { BeginShutdown(); });
            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += delegate { OpenUi(); };
            _tray.BalloonTipTitle = "Mailigence";
            _tray.BalloonTipText = "正在启动本地服务，第一次启动需要十几秒…";
            _tray.ShowBalloonTip(4000);
        }

        private static void Ui(MethodInvoker action)
        {
            try
            {
                if (_pump != null && _pump.IsHandleCreated) _pump.BeginInvoke(action);
                else action();
            }
            catch (Exception)
            {
                // The window is already gone (shutdown in progress); nothing to do.
            }
        }

        // ---- startup -------------------------------------------------------
        private static void Startup()
        {
            try
            {
                if (!File.Exists(_python))
                    throw new Exception(
                        "找不到 runtime\\python\\python.exe。\n\n" +
                        "请先完整解压压缩包，再双击解压出来的 Mailigence.exe（不要直接在压缩包里双击）。");
                if (!File.Exists(Path.Combine(_pgBin, "initdb.exe")))
                    throw new Exception("找不到 pgsql\\bin\\initdb.exe，程序文件不完整，请重新解压。");

                Dictionary<string, string> env = EnsureConfig();
                _apiPort = PickApiPort(env);

                EnsurePostgres();
                StartBackend(env);

                int waited = 0;
                while (waited < 120)
                {
                    if (HealthCheck(_apiPort)) break;
                    if (_backend != null && _backend.HasExited) break;
                    Thread.Sleep(1000);
                    waited++;
                }
                if (!HealthCheck(_apiPort))
                {
                    throw new Exception(
                        "本地服务启动失败。\n\n日志位置：\n" +
                        Path.Combine(_dataDir, "logs") + "\n\n" +
                        "常见原因：杀毒软件拦截了 python.exe，或 5433/8765 端口被占用。");
                }

                string url = "http://127.0.0.1:" + _apiPort;
                Log("ready at " + url);
                OpenUrl(url);
                Ui(delegate
                {
                    _tray.Text = "Mailigence 已启动";
                    _tray.BalloonTipTitle = "Mailigence 已启动";
                    _tray.BalloonTipText = "界面已在浏览器打开：" + url;
                    _tray.ShowBalloonTip(5000);
                });
            }
            catch (Exception ex)
            {
                Log("startup failed: " + ex);
                Ui(delegate
                {
                    _tray.Text = "Mailigence 启动失败";
                    MessageBox.Show(
                        ex.Message + "\n\n详细信息：" + _logFile,
                        "Mailigence 启动失败",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                });
            }
        }

        // ---- config --------------------------------------------------------
        // One human-editable file holds everything that must survive restarts:
        // the database URL and the Fernet key that encrypts stored credentials.
        // Ports and paths that depend on where the folder sits are injected at
        // launch instead of being frozen into the file.
        private static Dictionary<string, string> EnsureConfig()
        {
            Dictionary<string, string> env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(_envFile))
            {
                foreach (string raw in File.ReadAllLines(_envFile, Encoding.UTF8))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    env[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                }
            }

            bool dirty = false;
            if (!env.ContainsKey("CREDENTIAL_ENCRYPTION_KEY") ||
                env["CREDENTIAL_ENCRYPTION_KEY"].Length == 0)
            {
                env["CREDENTIAL_ENCRYPTION_KEY"] = GenerateFernetKey();
                dirty = true;
            }
            if (!env.ContainsKey("DATABASE_URL"))
            {
                env["DATABASE_URL"] =
                    "postgresql+psycopg://" + AppDbUser + ":" + AppDbPassword +
                    "@127.0.0.1:" + PgPort + "/" + AppDbName + "?sslmode=disable";
                dirty = true;
            }
            if (!env.ContainsKey("AI_ANALYSIS_MODE")) { env["AI_ANALYSIS_MODE"] = "auto"; dirty = true; }
            if (!env.ContainsKey("AI_SKIP_DETERMINISTIC")) { env["AI_SKIP_DETERMINISTIC"] = "1"; dirty = true; }
            if (!env.ContainsKey("AI_CONCURRENCY")) { env["AI_CONCURRENCY"] = "6"; dirty = true; }

            if (dirty || !File.Exists(_envFile))
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("# Mailigence 本地配置（首次启动自动生成，可以手动修改）");
                sb.AppendLine("# 这个文件里的 CREDENTIAL_ENCRYPTION_KEY 用来加密你保存的邮箱授权码。");
                sb.AppendLine("# 一旦删除或改动，已保存的邮箱密码将无法解密，需要重新添加邮箱。");
                sb.AppendLine();
                foreach (KeyValuePair<string, string> kv in env)
                    sb.AppendLine(kv.Key + "=" + kv.Value);
                File.WriteAllText(_envFile, sb.ToString(), new UTF8Encoding(false));
                Log("wrote config " + _envFile);
            }
            return env;
        }

        private static string GenerateFernetKey()
        {
            ProcessResult r = Run(
                _python,
                "-c \"from cryptography.fernet import Fernet; print(Fernet.generate_key().decode())\"",
                null, 30000);
            string key = r.Output.Trim();
            if (r.ExitCode != 0 || key.Length < 40)
                throw new Exception("无法生成加密密钥：" + r.Output + r.Error);
            return key;
        }

        private static int PickApiPort(Dictionary<string, string> env)
        {
            string configured;
            if (env.TryGetValue("APP_PORT", out configured))
            {
                int port;
                if (int.TryParse(configured, out port) && !PortBusy(port)) return port;
            }
            for (int p = ApiPortFirst; p <= ApiPortLast; p++)
                if (!PortBusy(p)) return p;
            throw new Exception("找不到可用端口（" + ApiPortFirst + "-" + ApiPortLast + " 都被占用）。");
        }

        // ---- PostgreSQL ----------------------------------------------------
        private static void EnsurePostgres()
        {
            if (!PgRunning())
            {
                if (!File.Exists(Path.Combine(_pgData, "PG_VERSION")))
                    InitDb();
                RemoveStalePidFile();
                if (PortBusy(PgPort))
                    throw new Exception(
                        "端口 " + PgPort + " 已被其他程序占用。请关闭占用该端口的程序后重试。");

                string args = "-D \"" + _pgData + "\" -l \"" +
                              Path.Combine(_dataDir, "logs", "postgres.log") +
                              "\" -o \"-p " + PgPort + "\" -w -t 90 start";
                ProcessResult r = Run(Path.Combine(_pgBin, "pg_ctl.exe"), args, null, 120000, false);
                Log("pg_ctl start: exit=" + r.ExitCode + " " + r.Output + r.Error);
                if (!PgRunning())
                    throw new Exception(
                        "数据库启动失败。\n\n日志：" +
                        Path.Combine(_dataDir, "logs", "postgres.log"));
            }
            EnsureDatabase();
        }

        private static void InitDb()
        {
            Log("initializing data directory " + _pgData);
            string pwFile = Path.Combine(Path.GetTempPath(), "mg_pgpw_" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(pwFile, PgSuperPassword, new UTF8Encoding(false));
            try
            {
                string args = "-D \"" + _pgData + "\" -U " + PgSuperUser +
                              " -A scram-sha-256 --pwfile=\"" + pwFile + "\" -E UTF8 --locale=C";
                ProcessResult r = Run(Path.Combine(_pgBin, "initdb.exe"), args, null, 300000);
                Log("initdb: exit=" + r.ExitCode + " " + r.Output + r.Error);
                if (!File.Exists(Path.Combine(_pgData, "PG_VERSION")))
                    throw new Exception("数据库初始化失败。\n\n" + r.Output + r.Error);
            }
            finally
            {
                try { File.Delete(pwFile); } catch (Exception) { }
            }
        }

        private static void EnsureDatabase()
        {
            Dictionary<string, string> env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            env["PGPASSWORD"] = PgSuperPassword;

            string psql = Path.Combine(_pgBin, "psql.exe");
            string conn = "-h 127.0.0.1 -p " + PgPort + " -U " + PgSuperUser + " -d postgres -tA";

            ProcessResult role = Run(psql, conn + " -c \"SELECT 1 FROM pg_roles WHERE rolname='" + AppDbUser + "'\"", env, 30000);
            if (!role.Output.Contains("1"))
            {
                ProcessResult c = Run(
                    psql,
                    conn + " -c \"CREATE ROLE " + AppDbUser + " LOGIN PASSWORD '" + AppDbPassword + "'\"",
                    env, 30000);
                Log("create role: exit=" + c.ExitCode + " " + c.Output + c.Error);
            }

            ProcessResult db = Run(psql, conn + " -c \"SELECT 1 FROM pg_database WHERE datname='" + AppDbName + "'\"", env, 30000);
            if (!db.Output.Contains("1"))
            {
                ProcessResult c = Run(
                    psql,
                    conn + " -c \"CREATE DATABASE " + AppDbName + " OWNER " + AppDbUser + "\"",
                    env, 120000);
                Log("create database: exit=" + c.ExitCode + " " + c.Output + c.Error);
            }
        }

        private static bool PgRunning()
        {
            ProcessResult r = Run(Path.Combine(_pgBin, "pg_ctl.exe"), "-D \"" + _pgData + "\" status", null, 20000);
            return r.ExitCode == 0;
        }

        // An unclean shutdown (logoff, power loss) leaves a postmaster.pid whose
        // PID no longer exists, and PostgreSQL then refuses to start. Removing a
        // file that provably belongs to a dead server is safe; removing one that
        // belongs to a live server would corrupt the cluster, hence the PID check.
        private static void RemoveStalePidFile()
        {
            string pidFile = Path.Combine(_pgData, "postmaster.pid");
            if (!File.Exists(pidFile)) return;
            try
            {
                string first = File.ReadAllLines(pidFile)[0].Trim();
                int pid = int.Parse(first);
                if (!IsProcessAlive(pid))
                {
                    Log("removing stale postmaster.pid (pid " + pid + " is gone)");
                    File.Delete(pidFile);
                    string opts = Path.Combine(_pgData, "postmaster.opts");
                    if (File.Exists(opts)) File.Delete(opts);
                }
            }
            catch (Exception ex)
            {
                Log("could not inspect postmaster.pid: " + ex.Message);
            }
        }

        private static bool IsProcessAlive(int pid)
        {
            try
            {
                Process p = Process.GetProcessById(pid);
                return !p.HasExited;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // ---- backend -------------------------------------------------------
        private static void StartBackend(Dictionary<string, string> env)
        {
            string backendDir = Path.Combine(_root, "app");
            if (!File.Exists(Path.Combine(backendDir, "run.py")))
                throw new Exception("找不到 app\\run.py，程序文件不完整，请重新解压。");

            ProcessStartInfo psi = new ProcessStartInfo(_python, "run.py");
            psi.WorkingDirectory = backendDir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            try
            {
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
            }
            catch (Exception) { }

            foreach (KeyValuePair<string, string> kv in env)
                psi.EnvironmentVariables[kv.Key] = kv.Value;
            // Injected at launch so moving the folder never breaks the app.
            psi.EnvironmentVariables["APP_ENV"] = "production";
            psi.EnvironmentVariables["APP_HOST"] = "127.0.0.1";
            psi.EnvironmentVariables["APP_PORT"] = _apiPort.ToString();
            psi.EnvironmentVariables["WEB_DIR"] = Path.Combine(_root, "web");
            psi.EnvironmentVariables["PYTHONUTF8"] = "1";
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

            _backend = new Process();
            _backend.StartInfo = psi;

            StreamWriter outLog = NewLogWriter("backend.log");
            StreamWriter errLog = NewLogWriter("backend.err.log");
            _backend.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data != null && outLog != null) { lock (_logLock) { outLog.WriteLine(e.Data); } }
            };
            _backend.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data != null && errLog != null) { lock (_logLock) { errLog.WriteLine(e.Data); } }
            };

            _backend.Start();
            _backend.BeginOutputReadLine();
            _backend.BeginErrorReadLine();
            Log("backend started, pid=" + _backend.Id + " port=" + _apiPort);
        }

        private static StreamWriter NewLogWriter(string name)
        {
            try
            {
                string path = Path.Combine(_dataDir, "logs", name);
                // Truncate: a stale traceback must never be mistaken for the
                // failure of the run that is starting now.
                StreamWriter w = new StreamWriter(path, false, new UTF8Encoding(false));
                w.AutoFlush = true;
                return w;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool HealthCheck(int port)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/api/health");
                req.Timeout = 1500;
                req.ReadWriteTimeout = 1500;
                req.Proxy = null;
                using (WebResponse res = req.GetResponse())
                using (StreamReader sr = new StreamReader(res.GetResponseStream()))
                {
                    return sr.ReadToEnd().Contains("\"status\":\"ok\"");
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static int ProbeRunningPort()
        {
            for (int p = ApiPortFirst; p <= ApiPortLast; p++)
                if (HealthCheck(p)) return p;
            return 0;
        }

        // ---- shutdown ------------------------------------------------------
        private static void BeginShutdown()
        {
            if (_shuttingDown) return;
            _shuttingDown = true;
            Log("shutdown requested");
            if (_tray != null) _tray.Text = "Mailigence 正在退出…";

            Thread t = new Thread(Shutdown);
            t.IsBackground = true;
            t.Start();
        }

        private static void Shutdown()
        {
            try
            {
                if (_backend != null && !_backend.HasExited)
                {
                    try
                    {
                        _backend.Kill();
                        _backend.WaitForExit(8000);
                    }
                    catch (Exception ex) { Log("kill backend failed: " + ex.Message); }
                }
                if (PgRunning())
                {
                    ProcessResult r = Run(
                        Path.Combine(_pgBin, "pg_ctl.exe"),
                        "-D \"" + _pgData + "\" -m fast -w -t 30 stop",
                        null, 60000);
                    Log("pg_ctl stop: exit=" + r.ExitCode + " " + r.Output + r.Error);
                }
            }
            finally
            {
                Log("---- launcher exit");
                Ui(delegate
                {
                    if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
                    if (_pump != null) _pump.Close();
                });
                // Give the UI thread a moment to dispose the tray icon, then end.
                Thread.Sleep(300);
                Environment.Exit(0);
            }
        }

        // ---- helpers -------------------------------------------------------
        private static bool PortBusy(int port)
        {
            TcpListener listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                return false;
            }
            catch (Exception)
            {
                return true;
            }
            finally
            {
                if (listener != null) { try { listener.Stop(); } catch (Exception) { } }
            }
        }

        private static void OpenUi()
        {
            int port = _apiPort > 0 ? _apiPort : ProbeRunningPort();
            if (port > 0) OpenUrl("http://127.0.0.1:" + port);
            else MessageBox.Show("服务还没有启动完成，请稍等几秒。", "Mailigence", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { Log("open browser failed: " + ex.Message); }
        }

        private static void OpenFolder(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Process.Start("explorer.exe", "\"" + path + "\"");
                else if (File.Exists(path))
                    Process.Start("notepad.exe", "\"" + path + "\"");
                else
                    Process.Start("explorer.exe", "\"" + _dataDir + "\"");
            }
            catch (Exception ex) { Log("open folder failed: " + ex.Message); }
        }

        private sealed class ProcessResult
        {
            public int ExitCode;
            public string Output = "";
            public string Error = "";
        }

        // Native helper. No shell, no console window, and stdout/stderr are read
        // through events so a chatty tool can never fill a pipe and deadlock the
        // launcher while it waits for the process to exit.
        //
        // captureOutput must be false for `pg_ctl start`: the postmaster it
        // spawns inherits the child's stdout/stderr handles and keeps those
        // pipes open for its whole lifetime, so the launcher would wait forever
        // for an EOF that only arrives when the database shuts down. With
        // capture off, pg_ctl writes nothing and the server log goes to -l.
        private static ProcessResult Run(string exe, string args, Dictionary<string, string> env, int timeoutMs, bool captureOutput = true)
        {
            ProcessResult result = new ProcessResult();
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            psi.RedirectStandardOutput = captureOutput;
            psi.RedirectStandardError = captureOutput;
            if (captureOutput)
            {
                // Setting these without redirection throws InvalidOperationException.
                try
                {
                    psi.StandardOutputEncoding = Encoding.UTF8;
                    psi.StandardErrorEncoding = Encoding.UTF8;
                }
                catch (Exception) { }
            }
            if (env != null)
                foreach (KeyValuePair<string, string> kv in env)
                    psi.EnvironmentVariables[kv.Key] = kv.Value;

            StringBuilder o = new StringBuilder();
            StringBuilder e = new StringBuilder();
            using (Process p = new Process())
            {
                p.StartInfo = psi;
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs ev)
                {
                    if (ev.Data != null) lock (o) { o.AppendLine(ev.Data); }
                };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs ev)
                {
                    if (ev.Data != null) lock (e) { e.AppendLine(ev.Data); }
                };
                p.Start();
                if (captureOutput)
                {
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                }
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch (Exception) { }
                    result.ExitCode = -1;
                    result.Output = o.ToString();
                    result.Error = "timed out: " + exe;
                    return result;
                }
                // Bounded grace period instead of the parameterless overload:
                // that one blocks until the pipes close, which a grandchild can
                // hold open indefinitely (see the pg_ctl note above).
                if (captureOutput) p.WaitForExit(3000);
                result.ExitCode = p.ExitCode;
            }
            lock (o) { result.Output = o.ToString(); }
            lock (e) { result.Error = e.ToString(); }
            return result;
        }

        private static void Log(string message)
        {
            try
            {
                lock (_logLock)
                {
                    File.AppendAllText(
                        _logFile,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + message + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch (Exception) { }
        }
    }
}
