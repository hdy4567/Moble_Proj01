using System;
using System.Windows;
using System.Windows.Controls;
using UserControl = System.Windows.Controls.UserControl;

namespace Moble_Proj01.Views
{
    public partial class PreFlightView : UserControl
    {
        public event EventHandler? OnStartRequested;
        public event EventHandler? OnBackRequested;

        public PreFlightView()
        {
            InitializeComponent();
        }

        private void BtnStartRadar_Click(object sender, RoutedEventArgs e)
        {
            OnStartRequested?.Invoke(this, EventArgs.Empty);
        }

        private void BtnBack_Click(object sender, RoutedEventArgs e)
        {
            OnBackRequested?.Invoke(this, EventArgs.Empty);
        }
    }
}
