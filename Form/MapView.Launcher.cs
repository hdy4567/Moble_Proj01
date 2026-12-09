using Moble_Proj01.Services;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Moble_Proj01.Form
{
    /// <summary>
    /// ONE PROGRAM: the app is the only thing the user starts. With `--all` (or MOBLE_LAUNCH_ALL=1) it also starts
    /// ArduPilot SITL and Webots (full screen, no dialogs), unless they are already running. Every child — the chatbot
    /// server too — is put in a Windows Job Object, so closing the app (or killing it) closes all of them.
    /// </summary>
    public partial class MapView
    {
        private static ProcessJob? _job;
        private static readonly bool LaunchAll = Environment.GetCommandLineArgs().Any(a => a.Equals("--all", StringComparison.OrdinalIgnoreCase))
                                                  || Environment.GetEnvironmentVariable("MOBLE_LAUNCH_ALL") == "1";

        private static ProcessJob? Job
        {
            get
            {
                if (_job == null)
                {
                    // The app itself goes in the job FIRST, so every child it starts afterwards is in the job automatically.
                    // Measured 2026-12-09: assigning SITL/Webots after start failed with win32 error 5 (access denied),
                    // so they outlived the app.
                    try { _job = new ProcessJob(); if (!_job.Assign(Process.GetCurrentProcess())) ProcessJob.CreateError = "self: " + _job.LastError; }
                    catch (Exception ex) { _job = null; ProcessJob.CreateError = ex.Message; } // not fatal: children then behave as before (not auto-closed)
                }
                return _job;
            }
        }

        /// <summary>Called first thing in Main: create the job and put the app in it before any child process exists.</summary>
        public static void InitProcessJob() => _ = Job;

        /// <summary>Start a child and tie it to the app's lifetime. Returns the process or null.</summary>
        private Process? StartOwned(ProcessStartInfo psi, string what)
        {
            try
            {
                var p = Process.Start(psi);
                if (p == null) return null;
                bool owned = Job?.Assign(p) == true;
                LaunchLog($"[LAUNCH] {what} 시작 (pid {p.Id}, {(owned ? "앱 종료 시 같이 종료" : "앱과 연결 실패: " + (Job?.LastError ?? ProcessJob.CreateError))})");
                return p;
            }
            catch (Exception ex)
            {
                AppendChatLineSafe($"[LAUNCH] {what} 시작 실패: {ex.Message}");
                return null;
            }
        }

        /// <summary>Chat log + %TEMP%\Moble_Proj01_launch.log (so a closed app's launch/close history can be checked).</summary>
        private void LaunchLog(string line)
        {
            AppendChatLineSafe(line);
            try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "Moble_Proj01_launch.log"), $"{DateTime.Now:HH:mm:ss.fff} {line}\r\n"); } catch (IOException) { }
        }

        private static bool IsRunning(string processName) => Process.GetProcessesByName(processName).Length > 0;

        /// <summary>--all: SITL + Webots, each only if not already running.</summary>
        private void LaunchCompanions()
        {
            if (!LaunchAll) return;
            string? repo = FindRepoRootWithChatbot();
            DateTime since = DateTime.Now;

            if (IsRunning("ArduCopter"))
                AppendChatLineSafe("[LAUNCH] ArduPilot SITL 이미 실행 중: 그대로 사용");
            else
            {
                string dir = Environment.GetEnvironmentVariable("MOBLE_SITL_DIR")
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Moble_Proj01", "sitl");
                string exe = Path.Combine(dir, "ArduCopter.exe"), parm = Path.Combine(dir, "copter.parm");
                if (File.Exists(exe) && File.Exists(parm))
                {
                    string work = Path.Combine(dir, "run");
                    Directory.CreateDirectory(work);
                    string home = Environment.GetEnvironmentVariable("MOBLE_SITL_HOME") ?? "37.5665,126.9780,30,0";
                    StartOwned(new ProcessStartInfo(exe,
                        $"--model quad --home {home} --defaults \"{parm}\" --serial0 udpclient:127.0.0.1:14550 --serial1 udpclient:127.0.0.1:14551 -I0")
                    { WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true }, "ArduPilot SITL");
                }
                else if (repo != null)
                {
                    // first run: the script downloads the SITL binaries, then runs ArduCopter (child of the script)
                    StartOwned(new ProcessStartInfo("powershell",
                        $"-ExecutionPolicy Bypass -File \"{Path.Combine(repo, "scripts", "run_sitl_windows.ps1")}\"")
                    { UseShellExecute = false, CreateNoWindow = true }, "ArduPilot SITL (첫 실행: 다운로드)");
                }
            }

            if (IsRunning("webots-bin"))
                AppendChatLineSafe("[LAUNCH] Webots 이미 실행 중: 그대로 사용");
            else if (repo != null)
            {
                string webots = Environment.GetEnvironmentVariable("MOBLE_WEBOTS_EXE")
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Webots", "msys64", "mingw64", "bin", "webots.exe");
                string world = Path.Combine(repo, "webots", "worlds", "moble_mavic.wbt");
                if (!File.Exists(webots)) AppendChatLineSafe($"[LAUNCH] Webots 없음: {webots} (MOBLE_WEBOTS_EXE 로 지정)");
                else
                {
                    var psi = new ProcessStartInfo(webots, $"--mode=realtime --fullscreen --batch \"{world}\"") { UseShellExecute = false };
                    psi.Environment["MOBLE_WEBOTS_ARGS"] = Environment.GetEnvironmentVariable("MOBLE_WEBOTS_ARGS") ?? "--k 8 --source shm";
                    StartOwned(psi, "Webots");
                }
            }

            // launchers start their real process a moment later (webots.exe -> webots-bin.exe); children normally inherit
            // the job, this sweep catches one that started before the launcher was assigned
            _ = Task.Run(async () =>
            {
                foreach (int ms in new[] { 3000, 15000 })
                {
                    await Task.Delay(ms);
                    foreach (var name in new[] { "ArduCopter", "webots-bin" })
                        foreach (var p in Process.GetProcessesByName(name))
                        {
                            try { if (p.StartTime >= since) Job?.Assign(p); } catch (Exception) { }
                        }
                }
            });
        }
    }
}
