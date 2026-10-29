using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using UserControl = System.Windows.Controls.UserControl;

namespace Moble_Proj01.Views
{
    public partial class MissionBriefingView : UserControl
    {
        public event EventHandler? OnNextRequested;

        public MissionBriefingView()
        {
            InitializeComponent();
        }

        private void BtnGithub_Click(object sender, RoutedEventArgs e)
        {
            OpenUrl("https://github.com/hdy4567/Moble_Proj01");
        }

        private void BtnNotion_Click(object sender, RoutedEventArgs e)
        {
            OpenUrl("https://gregarious-hare-5ed.notion.site/Moble_FP1-layer1_-3b83f0c4452280a5ab78d4b678a8a4b4?source=copy_link");
        }

        private void BtnFigma_Click(object sender, RoutedEventArgs e)
        {
            OpenUrl("https://www.figma.com/board/ZSxVAAqxZhkMninAvKdKdy/Moble_Proj01?node-id=0-1&t=x5fy5d9hlG7vWbOH-1");
        }

        private void BtnNext_Click(object sender, RoutedEventArgs e)
        {
            OnNextRequested?.Invoke(this, EventArgs.Empty);
        }

        private void OpenUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"링크를 열 수 없습니다: {ex.Message}", "오류", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
