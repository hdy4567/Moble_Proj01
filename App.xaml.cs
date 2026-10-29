using System;
using System.Windows;
using Moble_Proj01.Services;

namespace Moble_Proj01
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // 전역 자가 치유(Self-Healing) 및 좀비 프로세스 방지 엔진 가동
            SelfHealingManager.Instance.Initialize(this);
        }
    }
}
