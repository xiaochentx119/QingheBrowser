using System;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using Qinghe.Core;
using Qinghe.Shell;

namespace Qinghe;

internal static class Program
{
    private const string MutexName = @"Local\QingheBrowser.SingleInstance.v3";
    private const string PipeName = "QingheBrowser.Ipc.v3";
    private const char ArgSeparator = '\u001f';

    private static MainForm _form;

    [STAThread]
    private static void Main(string[] args)
    {
        try
        {
            AppPaths.EnsureCreated();
            Log.Info("启动 " + AppInfo.Name + " " + AppInfo.Version + " args=" + string.Join(" ", args));
        }
        catch { }

        bool inPrivate = args.Any(a =>
            a.Equals("--inprivate", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--private", StringComparison.OrdinalIgnoreCase));

        // Every non-switch argument is a location to open; several of them become
        // several tabs (this is also what "open with" hands us).
        var startUrls = args
            .Where(a => !string.IsNullOrWhiteSpace(a) && !a.StartsWith("-", StringComparison.Ordinal))
            .ToList();
        // Newline separated so several CLI locations become several tabs.
        string startUrl = startUrls.Count > 0 ? string.Join("\n", startUrls) : null;

        // 按需降级：--sw-compose 本次以软件合成启动。
        // v5: this is a process-local flag only. v4 wrote EnableGpuCompositing=false into
        // settings.json even though the comment claimed "仅本次运行", so one diagnostic
        // launch permanently degraded every later run.
        if (args.Any(a => a.Equals("--sw-compose", StringComparison.OrdinalIgnoreCase)))
        {
            AppRuntime.ForceSoftwareCompositing = true;
            Log.Info("已切换为软件合成（仅本次运行，不写入设置）");
        }

        var mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            // Another Qinghe is already running: hand it our URL and leave.
            if (SendToExistingInstance(args)) return;
            // If the hand-off failed, fall through and start our own window.
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ReportCrash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ReportCrash(e.ExceptionObject as Exception);

        try
        {
            _form = new MainForm(inPrivate, startUrl);
            StartPipeServer();
            Application.Run(_form);
        }
        catch (Exception ex)
        {
            ReportCrash(ex);
        }
        finally
        {
            try { GC.KeepAlive(mutex); } catch { }
            Log.Info("退出");
        }
    }

    private static void ReportCrash(Exception ex)
    {
        if (ex == null) return;
        Log.Crash(ex);
        try
        {
            MessageBox.Show(
                "轻和浏览器遇到一个问题：\r\n\r\n" + ex.Message +
                "\r\n\r\n详细信息已记录到：\r\n" + AppPaths.LogFile,
                AppInfo.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        catch { }
    }

    private static bool SendToExistingInstance(string[] args)
    {
        for (int attempt = 0; attempt < 12; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.Asynchronous);
                client.Connect(400);
                using var writer = new StreamWriter(client) { AutoFlush = true };
                writer.WriteLine(string.Join(ArgSeparator, args));
                return true;
            }
            catch
            {
                Thread.Sleep(150);
            }
        }
        return false;
    }

    private static void StartPipeServer()
    {
        var thread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.None);
                    server.WaitForConnection();
                    using var reader = new StreamReader(server);
                    var line = reader.ReadLine();
                    if (!string.IsNullOrEmpty(line))
                    {
                        var parts = line.Split(ArgSeparator, StringSplitOptions.RemoveEmptyEntries);
                        var url = parts.FirstOrDefault(p => !p.StartsWith("-", StringComparison.Ordinal));
                        if (!string.IsNullOrWhiteSpace(url))
                            DispatchToForm(url);
                        DispatchActivate();
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("IPC 服务异常: " + ex.Message);
                    Thread.Sleep(400);
                }
            }
        })
        {
            IsBackground = true,
            Name = "QingheIpc",
        };
        thread.Start();
    }

    private static void DispatchToForm(string url)
    {
        var form = _form;
        if (form == null || form.IsDisposed) return;
        try
        {
            if (form.InvokeRequired) form.BeginInvoke((Action)(() => form.OpenFromExternalRequest(url)));
            else form.OpenFromExternalRequest(url);
        }
        catch (Exception ex) { Log.Warn("IPC 派发失败: " + ex.Message); }
    }

    private static void DispatchActivate()
    {
        var form = _form;
        if (form == null || form.IsDisposed) return;
        try
        {
            if (form.InvokeRequired)
                form.BeginInvoke((Action)form.BringToForeground);
            else
                form.BringToForeground();
        }
        catch { }
    }
}
