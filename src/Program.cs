using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using Backstage.Core;

namespace Backstage;

public static class Program
{
    const string Name = "Backstage.4f1c";

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--watchdog", var pid, var data]) return Watchdog(int.Parse(pid), data);

        using var mutex = new Mutex(false, Name);
        bool first;
        try { first = mutex.WaitOne(args.Contains("--takeover") ? 8000 : 0); }
        catch (AbandonedMutexException) { first = true; }
        if (!first) { Send(args is ["--play", var id] ? "play:" + id : "show"); return 0; }

        try
        {
            var app = new App(args) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
            return app.Run();
        }
        finally { mutex.ReleaseMutex(); }
    }

    /// <summary>
    /// A tiny second copy that runs only while game mode is on. If Backstage dies mid-game it starts it again,
    /// and the new copy puts everything back.
    /// </summary>
    static int Watchdog(int pid, string data)
    {
        try { using var p = Process.GetProcessById(pid); p.WaitForExit(); } catch (ArgumentException) { }
        if (File.Exists(Path.Combine(data, "session.json")))
            using (Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--tray") { UseShellExecute = false })) { }
        return 0;
    }

    static void Send(string message)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", Name, PipeDirection.Out);
            pipe.Connect(2000);
            using var w = new StreamWriter(pipe);
            w.WriteLine(message);
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException) { }
    }

    public static async Task Listen(Action<string> onMessage)
    {
        var access = new PipeSecurity();
        access.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        while (true)
        {
            try
            {
                await using var pipe = NamedPipeServerStreamAcl.Create(Name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, access);
                await pipe.WaitForConnectionAsync();
                using var r = new StreamReader(pipe);
                if (await r.ReadLineAsync() is { } line) onMessage(line);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(1000); }
        }
    }
}
