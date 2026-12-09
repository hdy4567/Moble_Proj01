using System.Diagnostics;
using Moble_Proj01.Services;
using Xunit;

namespace Moble_Proj01.Tests;

/// <summary>One program: children put in the job die when the app's job handle closes (app exit / crash).</summary>
public class ProcessJobTests
{
    [Fact]
    public void ChildAndGrandchild_DieWhenJobCloses()
    {
        var job = new ProcessJob();
        // cmd (child) starts ping (grandchild): the grandchild inherits the job
        var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 > nul") { UseShellExecute = false, CreateNoWindow = true })!;
        Assert.True(job.Assign(p));
        Thread.Sleep(500);
        var pings = Process.GetProcessesByName("PING").Where(x => { try { return x.StartTime >= p.StartTime; } catch { return false; } }).ToList();
        job.Dispose();
        Assert.True(p.WaitForExit(5000));
        foreach (var g in pings) Assert.True(g.WaitForExit(5000));
    }

    [Fact]
    public void Terminate_KillsAssignedProcessImmediately()
    {
        using var job = new ProcessJob();
        var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 60 127.0.0.1 > nul") { UseShellExecute = false, CreateNoWindow = true })!;
        Assert.True(job.Assign(p));
        Assert.True(job.Terminate());
        Assert.True(p.WaitForExit(5000));
    }

    /// <summary>Real ArduCopter SITL binary (skipped when not installed, e.g. CI).</summary>
    [Fact]
    public void Terminate_KillsArduCopterSitl()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Moble_Proj01", "sitl");
        string exe = Path.Combine(dir, "ArduCopter.exe");
        if (!File.Exists(exe)) return;
        Directory.CreateDirectory(Path.Combine(dir, "run_test"));
        using var job = new ProcessJob();
        var p = Process.Start(new ProcessStartInfo(exe, $"--model quad --home 37.5665,126.9780,30,0 --defaults \"{Path.Combine(dir, "copter.parm")}\" -I7")
        { WorkingDirectory = Path.Combine(dir, "run_test"), UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            Assert.True(job.Assign(p), job.LastError);
            Thread.Sleep(2000);
            Assert.True(job.Terminate());
            Assert.True(p.WaitForExit(5000));
        }
        finally { if (!p.HasExited) p.Kill(); }
    }
}
