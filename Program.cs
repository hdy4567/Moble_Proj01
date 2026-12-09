using System;
using System.Windows.Forms;

namespace Moble_Proj01.Form
{
    internal static class Program
    {
        public static System.Windows.Forms.Form[] Forms;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            // 앱은 PC 당 1개만: 두 번째 실행은 기존 창을 앞으로 가져오고 끝남 (MOBLE_ALLOW_MULTI=1 이면 허용)
            using var single = new System.Threading.Mutex(true, @"Local\Moble_Proj01_App", out bool first);
            if (!first && Environment.GetEnvironmentVariable("MOBLE_ALLOW_MULTI") != "1")
            {
                var me = System.Diagnostics.Process.GetCurrentProcess();
                foreach (var p in System.Diagnostics.Process.GetProcessesByName(me.ProcessName))
                    if (p.Id != me.Id && p.MainWindowHandle != IntPtr.Zero) { SetForegroundWindow(p.MainWindowHandle); break; }
                return;
            }

            MapView.InitProcessJob(); // app in a kill-on-close job: SITL/Webots/chatbot started later die with the app

            ApplicationConfiguration.Initialize();

            Forms = new System.Windows.Forms.Form[]
            {
                new README(0),
                new Preview(1),
                new MapView(2)
            };

            // 창 닫히는 이벤트 수신해서, 메모리 누수 방지 및 좀비 프로세스 방지 
            foreach (var form in Forms)
            {
                form.FormClosed += (s, e) =>
                {
                    Application.Exit();
                    System.Diagnostics.Process.GetCurrentProcess().Kill();
                };
            }

            Application.Run(Forms[2]);
        }
    }
}