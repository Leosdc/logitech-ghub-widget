using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using GHubWidget.Helpers;
using GHubWidget.Models;
using GHubWidget.Services;
using GHubWidget.Views;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using Color = System.Windows.Media.Color;

namespace GHubWidget
{
    public partial class MainWindow : Window
    {
        private readonly LgHubService _service = new();
        private AppSettings _settings = new();
        private TrayManager? _trayManager;
        private TaskbarFlyoutWindow? _flyoutWindow;
        private TaskbarStripWindow? _stripWindow;
        private bool _isExplicitExit = false;
        private bool _isInitialized = false;
        private bool _suppressUiEvents = false;

        public MainWindow()
        {
            InitializeComponent();
            InitializeWidget();
        }

        public void StartInitialMode()
        {
            if (_settings.DisplayMode == "FloatingWindow")
            {
                EnterWindowMode();
            }
            else
            {
                EnterTaskbarMode();
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var source = (HwndSource?)PresentationSource.FromVisual(this);
            if (source != null)
            {
                if (source.CompositionTarget != null)
                {
                    source.CompositionTarget.BackgroundColor = Colors.Transparent;
                }
                source.AddHook(WndProc);
            }

            ApplyTheme(_settings.ThemeMode);
        }

        public void EnterTaskbarMode()
        {
            AppLogger.Log("MainWindow EnterTaskbarMode called.");
            ShowInTaskbar = false;
            if (IsVisible)
            {
                Hide();
            }
            else
            {
                Visibility = Visibility.Hidden;
            }
            _trayManager?.UpdateTrayIcons();
            if (_stripWindow != null)
            {
                _stripWindow.Visibility = Visibility.Visible;
                _stripWindow.RebuildPills();
                _stripWindow.UpdatePosition();
            }
        }

        public void EnterWindowMode()
        {
            ShowInTaskbar = true;
            Visibility = Visibility.Visible;
            Show();

            var cursorScreen = System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position)
                               ?? System.Windows.Forms.Screen.PrimaryScreen
                               ?? System.Windows.Forms.Screen.AllScreens[0];

            double targetLeft = cursorScreen.WorkingArea.Right - Width - 20;
            double targetTop = cursorScreen.WorkingArea.Top + 48;

            if (!double.IsNaN(_settings.WindowLeft) && !double.IsNaN(_settings.WindowTop))
            {
                bool onValidScreen = false;
                foreach (var s in System.Windows.Forms.Screen.AllScreens)
                {
                    if (s.Bounds.Contains((int)_settings.WindowLeft, (int)_settings.WindowTop))
                    {
                        onValidScreen = true;
                        break;
                    }
                }

                if (onValidScreen)
                {
                    targetLeft = _settings.WindowLeft;
                    targetTop = _settings.WindowTop;
                }
            }

            Left = targetLeft;
            Top = targetTop;

            WindowState = WindowState.Normal;
            Activate();
            ApplyWindowLayering();
            ApplyTheme(_settings.ThemeMode);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == NativeMethods.WM_SETTINGCHANGE || msg == NativeMethods.WM_DWMCOLORIZATIONCOLORCHANGED)
            {
                Dispatcher.BeginInvoke(() => ApplyTheme(_settings.ThemeMode));
            }
            return IntPtr.Zero;
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (!_isInitialized)
            {
                InitializeWidget();
            }
            ApplyTheme(_settings.ThemeMode);
        }

        private void InitializeWidget()
        {
            if (_isInitialized) return;
            _isInitialized = true;
            _suppressUiEvents = true;

            try
            {
                _settings = AppSettings.Load();
                SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

                // Display Mode Pills
                if (_settings.DisplayMode == "FloatingWindow")
                    RadioModeWindow.IsChecked = true;
                else
                    RadioModeTaskbar.IsChecked = true;

                // Taskbar Options
                ChkHoverFlyout.IsChecked = _settings.HoverFlyoutEnabled;
                ChkIndividualIcons.IsChecked = _settings.IndividualDeviceIcons;
                ChkHideInactive.IsChecked = _settings.HideInactiveFromTaskbar;
                ChkShowTrayIcons.IsChecked = _settings.ShowTrayIconsWithTaskbarStrip;

                // Theme Pills
                if (_settings.ThemeMode == "Light") RadioThemeLight.IsChecked = true;
                else if (_settings.ThemeMode == "Dark") RadioThemeDark.IsChecked = true;
                else RadioThemeSystem.IsChecked = true;

                // Backdrop Pills
                if (_settings.BackdropMode == "Mica") RadioBackdropMica.IsChecked = true;
                else if (_settings.BackdropMode == "Solid") RadioBackdropSolid.IsChecked = true;
                else RadioBackdropAcrylic.IsChecked = true;

                // Interval Pills
                switch (_settings.RefreshIntervalSeconds)
                {
                    case 2: RadioInterval2.IsChecked = true; break;
                    case 15: RadioInterval15.IsChecked = true; break;
                    case 30: RadioInterval30.IsChecked = true; break;
                    default: RadioInterval5.IsChecked = true; break;
                }

                // Position & Sizing
                if (!double.IsNaN(_settings.WindowLeft) && !double.IsNaN(_settings.WindowTop))
                {
                    Left = Math.Max(10, Math.Min(_settings.WindowLeft, SystemParameters.VirtualScreenWidth - Width - 10));
                    Top = Math.Max(10, Math.Min(_settings.WindowTop, SystemParameters.VirtualScreenHeight - Height - 10));
                }
                else
                {
                    Left = SystemParameters.WorkArea.Right - Width - 20;
                    Top = 48;
                }

                SliderOpacity.Value = _settings.Opacity;
                TxtOpacityValue.Text = $"{(int)Math.Round(_settings.Opacity * 100)}%";

                ChkAlwaysOnTop.IsChecked = _settings.AlwaysOnTop;
                ChkPinToDesktop.IsChecked = _settings.PinToDesktop;
                ChkAutoStart.IsChecked = _settings.AutoStart;
                ChkLowBatteryAlert.IsChecked = _settings.LowBatteryAlert;

                ApplyWindowLayering();

                // Setup Flyout and Tray Manager
                SetupTrayManager();

                // Apply Windows 11 Theme & DWM Backdrop
                ApplyTheme(_settings.ThemeMode);

                // Setup Service
                DevicesList.ItemsSource = _service.Devices;
                _service.RefreshIntervalSeconds = _settings.RefreshIntervalSeconds;

                _service.ConnectionStatusChanged += (connected, msg) =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        if (connected)
                        {
                            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(108, 203, 95));
                            StatusText.Text = "Conectado";
                            ConnectingPanel.Visibility = Visibility.Collapsed;
                            DevicesScrollViewer.Visibility = Visibility.Visible;
                        }
                        else
                        {
                            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(252, 225, 0));
                            StatusText.Text = msg;
                            if (_service.Devices.Count == 0)
                            {
                                ConnectingPanel.Visibility = Visibility.Visible;
                                DevicesScrollViewer.Visibility = Visibility.Collapsed;
                            }
                        }

                        UpdateFooterInfo();
                    });
                };

                _service.Devices.CollectionChanged += (s, args) =>
                {
                    if (args.NewItems != null)
                    {
                        bool isDark = ResolveIsDark(_settings.ThemeMode);
                        foreach (DeviceInfo dev in args.NewItems)
                        {
                            dev.SetTheme(isDark);
                            dev.PropertyChanged += (devSender, propArgs) =>
                            {
                                if (propArgs.PropertyName == nameof(DeviceInfo.IsActive) ||
                                    propArgs.PropertyName == nameof(DeviceInfo.BatteryPercentage) ||
                                    propArgs.PropertyName == nameof(DeviceInfo.IsCharging))
                                {
                                    Dispatcher.Invoke(UpdateFooterInfo);
                                }
                            };
                        }
                    }

                    Dispatcher.Invoke(UpdateFooterInfo);
                };

                _service.LowBatteryAlertTriggered += (dev) =>
                {
                    if (_settings.LowBatteryAlert)
                    {
                        Dispatcher.Invoke(() => _trayManager?.ShowLowBatteryNotification(dev));
                    }
                };

                _service.Start();
            }
            finally
            {
                _suppressUiEvents = false;
            }
        }

        private static bool ResolveIsDark(string mode) => mode switch
        {
            "Dark" => true,
            "Light" => false,
            _ => AppSettings.IsSystemDarkTheme()
        };

        private void SetupTrayManager()
        {
            _flyoutWindow = new TaskbarFlyoutWindow(_service, OnOpenMainWindowFromTray, OnOpenSettingsFromTray);
            bool isDark = ResolveIsDark(_settings.ThemeMode);
            _flyoutWindow.ApplyTheme(isDark, _settings.BackdropMode);

            _trayManager = new TrayManager(
                _service,
                _settings,
                _flyoutWindow,
                OnOpenMainWindowFromTray,
                OnOpenSettingsFromTray,
                OnExplicitExitFromTray);

            _stripWindow = new TaskbarStripWindow(
                _service,
                _settings,
                _flyoutWindow,
                OnOpenMainWindowFromTray,
                OnOpenSettingsFromTray,
                OnExplicitExitFromTray);

            if (_settings.DisplayMode != "FloatingWindow")
            {
                _stripWindow.Show();
                _stripWindow.UpdatePosition();
            }
        }

        private void OnOpenMainWindowFromTray()
        {
            EnterWindowMode();
            if (TabDevices != null) TabDevices.IsChecked = true;
        }

        private void OnOpenSettingsFromTray()
        {
            EnterWindowMode();
            if (TabSettings != null) TabSettings.IsChecked = true;
        }

        private void OnExplicitExitFromTray()
        {
            _isExplicitExit = true;
            Close();
        }

        private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category == UserPreferenceCategory.General ||
                e.Category == UserPreferenceCategory.Color ||
                e.Category == UserPreferenceCategory.VisualStyle)
            {
                Dispatcher.BeginInvoke(() => ApplyTheme(_settings.ThemeMode));
            }
        }

        public void ApplyTheme(string mode)
        {
            bool isDark = ResolveIsDark(mode);

            var hwnd = new WindowInteropHelper(this).Handle;
            bool backdropApplied = hwnd != IntPtr.Zero &&
                                   NativeMethods.ApplyWindows11Backdrop(hwnd, isDark, _settings.BackdropMode);

            ThemeHelper.ApplyFluentTheme(
                Application.Current.Resources,
                isDark,
                useNativeBackdrop: backdropApplied,
                surfaceOpacity: _settings.Opacity);

            foreach (var dev in _service.Devices)
            {
                dev.SetTheme(isDark);
            }

            UpdatePinIconVisual();
            _flyoutWindow?.ApplyTheme(isDark, _settings.BackdropMode);
            _stripWindow?.UpdateTheme();
            _trayManager?.UpdateTheme(isDark);
            _trayManager?.UpdateTrayIcons();
        }

        private void UpdatePinIconVisual()
        {
            if (TxtPinIcon == null || BtnPin == null) return;

            if (_settings.AlwaysOnTop)
            {
                TxtPinIcon.Text = "\uE840"; // Pinned
                TxtPinIcon.Foreground = (System.Windows.Media.Brush)Application.Current.Resources["Win11Accent"];
                BtnPin.ToolTip = "Sempre no topo (clique para fixar na área de trabalho)";
            }
            else if (_settings.PinToDesktop)
            {
                TxtPinIcon.Text = "\uE718"; // Pin
                TxtPinIcon.Foreground = (System.Windows.Media.Brush)Application.Current.Resources["Win11TextPrimary"];
                BtnPin.ToolTip = "Fixado na área de trabalho (clique para sempre no topo)";
            }
            else
            {
                TxtPinIcon.Text = "\uE718";
                TxtPinIcon.Foreground = (System.Windows.Media.Brush)Application.Current.Resources["Win11TextSecondary"];
                BtnPin.ToolTip = "Janela padrão";
            }
        }

        private void DisplayModeRadio_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents || RadioModeTaskbar == null || RadioModeWindow == null) return;

            if (RadioModeTaskbar.IsChecked == true)
            {
                _settings.DisplayMode = "TaskbarWidget";
                EnterTaskbarMode();
            }
            else
            {
                _settings.DisplayMode = "FloatingWindow";
                if (_stripWindow != null) _stripWindow.Visibility = Visibility.Hidden;
                EnterWindowMode();
            }

            _settings.Save();
            _trayManager?.UpdateTrayIcons();
        }

        private void ChkHoverFlyout_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents || ChkHoverFlyout == null) return;
            _settings.HoverFlyoutEnabled = ChkHoverFlyout.IsChecked == true;
            _settings.Save();
        }

        private void ChkIndividualIcons_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents || ChkIndividualIcons == null) return;
            _settings.IndividualDeviceIcons = ChkIndividualIcons.IsChecked == true;
            _settings.Save();
            _trayManager?.UpdateTrayIcons();
        }

        private void ChkHideInactive_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents || ChkHideInactive == null) return;
            _settings.HideInactiveFromTaskbar = ChkHideInactive.IsChecked == true;
            _settings.Save();
            _trayManager?.UpdateTrayIcons();
        }

        private void ChkShowTrayIcons_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents || ChkShowTrayIcons == null) return;
            _settings.ShowTrayIconsWithTaskbarStrip = ChkShowTrayIcons.IsChecked == true;
            _settings.Save();
            _trayManager?.UpdateTrayIcons();
        }

        private void ThemeRadio_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents || RadioThemeSystem == null || RadioThemeLight == null || RadioThemeDark == null) return;
            string mode = "System";
            if (RadioThemeLight.IsChecked == true) mode = "Light";
            else if (RadioThemeDark.IsChecked == true) mode = "Dark";

            _settings.ThemeMode = mode;
            _settings.Save();
            ApplyTheme(mode);
        }

        private void BackdropRadio_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents || RadioBackdropAcrylic == null || RadioBackdropMica == null || RadioBackdropSolid == null) return;
            string backdrop = "Acrylic";
            if (RadioBackdropMica.IsChecked == true) backdrop = "Mica";
            else if (RadioBackdropSolid.IsChecked == true) backdrop = "Solid";

            _settings.BackdropMode = backdrop;
            _settings.Save();
            ApplyTheme(_settings.ThemeMode);
        }

        private void IntervalRadio_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents || RadioInterval2 == null || RadioInterval5 == null || RadioInterval15 == null || RadioInterval30 == null) return;
            int seconds = 5;
            if (RadioInterval2.IsChecked == true) seconds = 2;
            else if (RadioInterval15.IsChecked == true) seconds = 15;
            else if (RadioInterval30.IsChecked == true) seconds = 30;

            _settings.RefreshIntervalSeconds = seconds;
            _service.RefreshIntervalSeconds = seconds;
            _settings.Save();
        }

        private void Tab_Changed(object sender, RoutedEventArgs e)
        {
            if (ViewDevices == null || ViewSettings == null) return;
            bool showDevices = TabDevices?.IsChecked == true;
            ViewDevices.Visibility = showDevices ? Visibility.Visible : Visibility.Collapsed;
            ViewSettings.Visibility = showDevices ? Visibility.Collapsed : Visibility.Visible;

            FrameworkElement activeView = showDevices ? ViewDevices : ViewSettings;
            var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            activeView.BeginAnimation(OpacityProperty, fade);
        }

        private void ApplyWindowLayering()
        {
            if (_settings.PinToDesktop)
            {
                NativeMethods.SetPinToDesktop(this, true);
            }
            else if (_settings.AlwaysOnTop)
            {
                NativeMethods.SetAlwaysOnTop(this, true);
            }
            else
            {
                NativeMethods.SetAlwaysOnTop(this, false);
            }
            UpdatePinIconVisual();
        }

        private void UpdateFooterInfo()
        {
            int total = _service.Devices.Count;
            int active = 0;
            foreach (var d in _service.Devices)
            {
                if (d.IsActive) active++;
            }

            if (total == 0)
                TxtFooterInfo.Text = "Nenhum dispositivo detectado";
            else if (active == 0)
                TxtFooterInfo.Text = $"{total} dispositivo(s) inativo(s)";
            else if (active == total)
                TxtFooterInfo.Text = $"{active} dispositivo(s) conectado(s)";
            else
                TxtFooterInfo.Text = $"{active} de {total} dispositivo(s) ativo(s)";
        }

        private void Header_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                NativeMethods.DragWindow(this);
                _settings.WindowLeft = Left;
                _settings.WindowTop = Top;
                _settings.Save();
            }
        }

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            await _service.RefreshNowAsync();
        }

        private void BtnPin_Click(object sender, RoutedEventArgs e)
        {
            if (_settings.AlwaysOnTop)
            {
                _settings.AlwaysOnTop = false;
                _settings.PinToDesktop = true;
            }
            else
            {
                _settings.AlwaysOnTop = true;
                _settings.PinToDesktop = false;
            }

            _suppressUiEvents = true;
            ChkAlwaysOnTop.IsChecked = _settings.AlwaysOnTop;
            ChkPinToDesktop.IsChecked = _settings.PinToDesktop;
            _suppressUiEvents = false;

            _settings.Save();
            ApplyWindowLayering();
        }

        private void BtnMinimize_Click(object sender, RoutedEventArgs e)
        {
            EnterTaskbarMode();
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            EnterTaskbarMode();
        }

        private void SliderOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressUiEvents || TxtOpacityValue == null) return;
            TxtOpacityValue.Text = $"{(int)Math.Round(e.NewValue * 100)}%";
            _settings.Opacity = e.NewValue;
            _settings.Save();
            ApplyTheme(_settings.ThemeMode);
        }

        private void ChkAlwaysOnTop_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents) return;
            _settings.AlwaysOnTop = ChkAlwaysOnTop.IsChecked == true;
            if (_settings.AlwaysOnTop && _settings.PinToDesktop)
            {
                _suppressUiEvents = true;
                _settings.PinToDesktop = false;
                ChkPinToDesktop.IsChecked = false;
                _suppressUiEvents = false;
            }
            _settings.Save();
            ApplyWindowLayering();
        }

        private void ChkPinToDesktop_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents) return;
            _settings.PinToDesktop = ChkPinToDesktop.IsChecked == true;
            if (_settings.PinToDesktop && _settings.AlwaysOnTop)
            {
                _suppressUiEvents = true;
                _settings.AlwaysOnTop = false;
                ChkAlwaysOnTop.IsChecked = false;
                _suppressUiEvents = false;
            }
            _settings.Save();
            ApplyWindowLayering();
        }

        private void ChkAutoStart_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents) return;
            var exePath = Process.GetCurrentProcess().MainModule?.FileName;
            if (!string.IsNullOrEmpty(exePath))
            {
                _settings.SetAutoStart(ChkAutoStart.IsChecked == true, exePath);
            }
        }

        private void ChkLowBatteryAlert_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressUiEvents) return;
            _settings.LowBatteryAlert = ChkLowBatteryAlert.IsChecked == true;
            _settings.Save();
        }

        private void BtnLaunchGHub_Click(object sender, RoutedEventArgs e)
        {
            LaunchGHub();
        }

        private void LaunchGHub()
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
                    MessageBox.Show("Não foi possível encontrar o executável do Logitech G HUB em C:\\Program Files\\LGHUB\\lghub.exe.", "Aviso", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Erro ao abrir o G HUB: {ex.Message}", "Erro", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!_isExplicitExit)
            {
                e.Cancel = true;
                EnterTaskbarMode();
                return;
            }

            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;

            _settings.WindowLeft = Left;
            _settings.WindowTop = Top;
            _settings.Save();

            _stripWindow?.Dispose();
            _trayManager?.Dispose();
            _flyoutWindow?.Close();
            _service.Dispose();

            Application.Current.Shutdown();
        }
    }
}
