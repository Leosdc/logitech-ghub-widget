using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GHubWidget.Helpers;
using GHubWidget.Models;
using GHubWidget.Services;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Point = System.Drawing.Point;

namespace GHubWidget.Views
{
    public partial class TaskbarFlyoutWindow : Window
    {
        private readonly DispatcherTimer _mouseCheckTimer;
        private Point _lastTrayPoint;
        private int _outsideTicks = 0;
        private bool _isPinned = false;
        private bool _isDark = true;
        private string _backdropMode = "Acrylic";
        private readonly LgHubService _service;
        private readonly Action _onOpenMainWindow;
        private readonly Action _onOpenSettings;

        public bool IsPinned => _isPinned;

        public TaskbarFlyoutWindow(LgHubService service, Action onOpenMainWindow, Action onOpenSettings)
        {
            InitializeComponent();
            _service = service;
            _onOpenMainWindow = onOpenMainWindow;
            _onOpenSettings = onOpenSettings;

            DevicesItemsControl.ItemsSource = _service.Devices;

            _mouseCheckTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };
            _mouseCheckTimer.Tick += MouseCheckTimer_Tick;

            UpdateConnectionStatus(_service.IsConnected, _service.StatusMessage);

            _service.ConnectionStatusChanged += (connected, msg) =>
            {
                Dispatcher.Invoke(() => UpdateConnectionStatus(connected, msg));
            };
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var source = (HwndSource?)PresentationSource.FromVisual(this);
            if (source?.CompositionTarget != null)
            {
                source.CompositionTarget.BackgroundColor = Colors.Transparent;
            }
            ApplyNativeBackdrop();
        }

        public void UpdateConnectionStatus(bool connected, string msg)
        {
            if (connected)
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(108, 203, 95));
                StatusText.Text = "Conectado";
                BannerConnecting.Visibility = Visibility.Collapsed;
            }
            else
            {
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(252, 225, 0));
                StatusText.Text = "Aguardando";
                TxtConnectingMsg.Text = msg;
                if (_service.Devices.Count == 0)
                {
                    BannerConnecting.Visibility = Visibility.Visible;
                }
            }
        }

        public void ApplyTheme(bool isDark, string backdropMode = "Acrylic")
        {
            _isDark = isDark;
            _backdropMode = backdropMode;
            ApplyNativeBackdrop();
            UpdatePinVisual();
        }

        private void ApplyNativeBackdrop()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                NativeMethods.ApplyWindows11Backdrop(hwnd, _isDark, _backdropMode);
            }
        }

        public void ShowAt(Point cursorPoint, DeviceInfo? triggerDevice = null)
        {
            _lastTrayPoint = cursorPoint;
            _outsideTicks = 0;

            if (!IsVisible)
            {
                PositionWindow(cursorPoint);
                Show();
                ApplyNativeBackdrop();

                // Force layout pass after HWND/visual tree creation so ActualHeight reflects real content size.
                UpdateLayout();
                PositionWindow(cursorPoint);

                // Official Windows 11 Flyout Entrance Animation (subtle slide up + fade)
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                var fadeAnim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(140)) { EasingFunction = ease };
                var slideAnim = new DoubleAnimation(8.0, 0.0, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease };
                MainContainer.BeginAnimation(OpacityProperty, fadeAnim);
                FlyoutTranslate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
            }
            else
            {
                UpdateLayout();
                PositionWindow(cursorPoint);
                MainContainer.BeginAnimation(OpacityProperty, null);
                MainContainer.Opacity = 1.0;
                FlyoutTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                FlyoutTranslate.Y = 0;
            }

            if (!_mouseCheckTimer.IsEnabled)
            {
                _mouseCheckTimer.Start();
            }
        }

        private void PositionWindow(Point cursorPoint)
        {
            if (ActualHeight <= 0)
            {
                UpdateLayout();
                Measure(new System.Windows.Size(Width, double.PositiveInfinity));
            }

            double targetWidth = ActualWidth > 0 ? ActualWidth : Width;
            double targetHeight = ActualHeight > 0
                ? ActualHeight
                : (DesiredSize.Height > 0 ? DesiredSize.Height : 280);

            var screen = Screen.FromPoint(cursorPoint);
            var workArea = screen.WorkingArea;

            double left = cursorPoint.X - targetWidth / 2.0;
            left = Math.Max(workArea.Left + 12, Math.Min(left, workArea.Right - targetWidth - 12));

            double top;
            if (screen.Bounds.Bottom > workArea.Bottom)
            {
                top = Math.Max(workArea.Top + 8, workArea.Bottom - targetHeight - 12);
            }
            else if (screen.Bounds.Top < workArea.Top)
            {
                top = workArea.Top + 12;
            }
            else if (screen.Bounds.Right > workArea.Right)
            {
                top = Math.Max(workArea.Top + 12, Math.Min(cursorPoint.Y - targetHeight / 2.0, workArea.Bottom - targetHeight - 12));
                left = workArea.Right - targetWidth - 12;
            }
            else
            {
                top = Math.Max(workArea.Top + 12, Math.Min(cursorPoint.Y - targetHeight / 2.0, workArea.Bottom - targetHeight - 12));
                left = workArea.Left + 12;
            }

            Left = left;
            Top = top;
        }

        private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (IsVisible && (e.HeightChanged || e.WidthChanged))
            {
                PositionWindow(_lastTrayPoint);
            }
        }

        public void HideFlyout()
        {
            if (_isPinned) return;
            _mouseCheckTimer.Stop();
            Hide();
        }

        private void MouseCheckTimer_Tick(object? sender, EventArgs e)
        {
            if (_isPinned) return;

            if (!NativeMethods.GetCursorPos(out var cursorPos))
            {
                return;
            }

            bool isOverWindow = cursorPos.X >= (Left - 12) &&
                               cursorPos.X <= (Left + ActualWidth + 12) &&
                               cursorPos.Y >= (Top - 12) &&
                               cursorPos.Y <= (Top + ActualHeight + 12);

            double distToTray = Math.Sqrt(Math.Pow(cursorPos.X - _lastTrayPoint.X, 2) + Math.Pow(cursorPos.Y - _lastTrayPoint.Y, 2));
            bool isNearTray = distToTray <= 50;

            if (isOverWindow || isNearTray)
            {
                _outsideTicks = 0;
            }
            else
            {
                _outsideTicks++;
                if (_outsideTicks >= 3)
                {
                    HideFlyout();
                }
            }
        }

        private void UpdatePinVisual()
        {
            if (TxtPinIcon == null || BtnPin == null) return;
            TxtPinIcon.Text = _isPinned ? "\uE840" : "\uE718";
            TxtPinIcon.Foreground = _isPinned
                ? (Brush)Application.Current.Resources["Win11Accent"]
                : (Brush)Application.Current.Resources["Win11TextPrimary"];
            BtnPin.ToolTip = _isPinned ? "Desafixar pop-up" : "Fixar pop-up aberto";
        }

        private void BtnPin_Click(object sender, RoutedEventArgs e)
        {
            _isPinned = !_isPinned;
            UpdatePinVisual();
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            _isPinned = false;
            UpdatePinVisual();
            HideFlyout();
        }

        private void BtnLaunchGHub_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var officialPath = @"C:\Program Files\LGHUB\lghub.exe";
                if (File.Exists(officialPath))
                {
                    Process.Start(new ProcessStartInfo(officialPath) { UseShellExecute = true });
                }
                else
                {
                    System.Windows.MessageBox.Show("Logitech G HUB não encontrado em C:\\Program Files\\LGHUB\\lghub.exe.", "Aviso", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Erro ao abrir o G HUB: {ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            await _service.RefreshNowAsync();
        }

        private void BtnOpenMainWindow_Click(object sender, RoutedEventArgs e)
        {
            _onOpenMainWindow?.Invoke();
            HideFlyout();
        }

        private void BtnOpenSettings_Click(object sender, RoutedEventArgs e)
        {
            _onOpenSettings?.Invoke();
            HideFlyout();
        }

        private void Window_Deactivated(object sender, EventArgs e)
        {
            if (!_isPinned)
            {
                HideFlyout();
            }
        }

        private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                _isPinned = false;
                UpdatePinVisual();
                HideFlyout();
            }
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            e.Cancel = true;
            _mouseCheckTimer.Stop();
            Hide();
        }
    }
}
