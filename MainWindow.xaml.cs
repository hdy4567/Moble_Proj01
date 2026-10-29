using System.Windows;
using Moble_Proj01.Views;

namespace Moble_Proj01
{
    public partial class MainWindow : Window
    {
        private readonly MissionBriefingView _briefingView;
        private readonly PreFlightView _preFlightView;
        private readonly TacticalRadarView _radarView;

        public MainWindow()
        {
            InitializeComponent();

            _briefingView = new MissionBriefingView();
            _preFlightView = new PreFlightView();
            _radarView = new TacticalRadarView();

            // 순차적 화면 이동 이벤트 연결
            _briefingView.OnNextRequested += (s, e) => TabPreFlight.IsChecked = true;
            _preFlightView.OnStartRequested += (s, e) => TabCombat.IsChecked = true;
            _preFlightView.OnBackRequested += (s, e) => TabBriefing.IsChecked = true;

            // 기본 화면
            MainContentHost.Content = _briefingView;
        }

        private void TabBriefing_Checked(object sender, RoutedEventArgs e)
        {
            if (MainContentHost != null)
            {
                MainContentHost.Content = _briefingView;
            }
        }

        private void TabPreFlight_Checked(object sender, RoutedEventArgs e)
        {
            if (MainContentHost != null)
            {
                MainContentHost.Content = _preFlightView;
            }
        }

        private void TabCombat_Checked(object sender, RoutedEventArgs e)
        {
            if (MainContentHost != null)
            {
                MainContentHost.Content = _radarView;
                _radarView.Focus();
            }
        }
    }
}
