using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using GHubWidget.Helpers;
using GHubWidget.Models;
using GHubWidget.Services;
using Brushes = System.Windows.Media.Brushes;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Orientation = System.Windows.Controls.Orientation;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using Point = System.Windows.Point;
using FontFamily = System.Windows.Media.FontFamily;

namespace GHubWidget.Views
{
    public partial class TaskbarStripWindow : Window
    {
        private readonly LgHubService _service;
        private readonly AppSettings _settings;
        private readonly TaskbarFlyoutWindow _flyoutWindow;
        private readonly Action _onOpenMainWindow;
        private readonly Action _onOpenSettings;
        private readonly Action _onExit;

        private readonly DispatcherTimer _positionTimer;
        private NativeMethods.WinEventDelegate? _winEventDelegate;
        private IntPtr _winEventHook = IntPtr.Zero;
        private bool _isDisposed = false;
        private bool _isDarkTheme = true;

        public TaskbarStripWindow(
            LgHubService service,
            AppSettings settings,
            TaskbarFlyoutWindow flyoutWindow,
            Action onOpenMainWindow,
            Action onOpenSettings,
            Action onExit)
        {
            InitializeComponent();

            _service = service;
            _settings = settings;
            _flyoutWindow = flyoutWindow;
            _onOpenMainWindow = onOpenMainWindow;
            _onOpenSettings = onOpenSettings;
            _onExit = onExit;

            _positionTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(400)
            };
            _positionTimer.Tick += (s, e) => CheckPositionAndState();

            HookEvents();
            AppLogger.Log("TaskbarStripWindow initialized.");
            Loaded += (s, e) =>
            {
                AppLogger.Log("TaskbarStripWindow Loaded event firing.");
                ApplyWindowStyles();
                UpdateTheme();
                RebuildPills();
                UpdatePosition(true);
                BringToTop();
                _positionTimer.Start();
                AppLogger.Log($"TaskbarStripWindow Loaded complete: Visibility={Visibility}, Left={Left}, Top={Top}, ActualWidth={ActualWidth}");
            };
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ApplyWindowStyles();
        }

        private void ApplyWindowStyles()
        {
            var helper = new WindowInteropHelper(this);
            var hwnd = helper.Handle;
            if (hwnd == IntPtr.Zero) return;

            // Apply WS_EX_TOOLWINDOW (no Alt+Tab) | WS_EX_NOACTIVATE (no stealing focus)
            int exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
            exStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
            NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, exStyle);
        }

        private void HookEvents()
        {
            _service.Devices.CollectionChanged += OnDevicesCollectionChanged;
            foreach (var dev in _service.Devices)
            {
                dev.PropertyChanged += OnDevicePropertyChanged;
            }

            _service.ConnectionStatusChanged += (connected, msg) =>
            {
                Dispatcher.Invoke(RebuildPills);
            };

            // Whenever this window loses focus or the user clicks the taskbar, check state and re-assert topmost Z-order if not in fullscreen
            Deactivated += (s, e) =>
            {
                Dispatcher.BeginInvoke(new Action(CheckPositionAndState));
            };

            // Win32 hook: whenever ANY foreground window changes (e.g. user clicks the taskbar or opens a fullscreen game), react immediately
            try
            {
                _winEventDelegate = (hHook, eventType, hwnd, idObject, idChild, dwEventThread, dwmsEventTime) =>
                {
                    Dispatcher.BeginInvoke(new Action(CheckPositionAndState));
                };
                _winEventHook = NativeMethods.SetWinEventHook(
                    NativeMethods.EVENT_SYSTEM_FOREGROUND,
                    NativeMethods.EVENT_SYSTEM_FOREGROUND,
                    IntPtr.Zero,
                    _winEventDelegate,
                    0,
                    0,
                    NativeMethods.WINEVENT_OUTOFCONTEXT);
            }
            catch { }
        }

        private void OnDevicesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems != null)
            {
                foreach (DeviceInfo dev in e.NewItems)
                {
                    dev.PropertyChanged += OnDevicePropertyChanged;
                }
            }

            Dispatcher.Invoke(() =>
            {
                RebuildPills();
                UpdatePosition();
            });
        }

        private void OnDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DeviceInfo.IsActive) ||
                e.PropertyName == nameof(DeviceInfo.BatteryPercentage) ||
                e.PropertyName == nameof(DeviceInfo.IsCharging) ||
                e.PropertyName == nameof(DeviceInfo.Name))
            {
                Dispatcher.Invoke(() =>
                {
                    RebuildPills();
                    UpdatePosition();
                });
            }
        }

        private readonly Dictionary<string, (Border Pill, TextBlock Icon, TextBlock Battery)> _pillMap = new();

        public void UpdateTheme()
        {
            _isDarkTheme = _settings.ThemeMode switch
            {
                "Dark" => true,
                "Light" => false,
                _ => AppSettings.IsTaskbarDarkTheme()
            };
            _pillMap.Clear();
            RebuildPills();
        }

        public void RebuildPills()
        {
            if (_isDisposed) return;

            var displayDevices = new List<DeviceInfo>();
            foreach (var d in _service.Devices)
            {
                if (d.IsActive || !_settings.HideInactiveFromTaskbar)
                {
                    displayDevices.Add(d);
                }
            }

            // Sort: Mouse -> Keyboard -> Headset -> Others
            displayDevices.Sort((a, b) =>
            {
                static int Order(DeviceInfo dev)
                {
                    var s = ((dev.DeviceType ?? "") + " " + (dev.Name ?? "")).ToUpperInvariant();
                    if (s.Contains("MOUSE") || s.Contains("SUPERLIGHT") || s.Contains("G305") || s.Contains("G502")) return 1;
                    if (s.Contains("KEYBOARD") || s.Contains("TECLADO") || s.Contains("TKL") || s.Contains("G515") || s.Contains("G915")) return 2;
                    if (s.Contains("HEADSET") || s.Contains("HEADPHONE") || s.Contains("FONE") || s.Contains("AUDIO") || s.Contains("G325") || s.Contains("G733") || s.Contains("G535") || s.Contains("PRO X")) return 3;
                    return 4;
                }
                int cmp = Order(a).CompareTo(Order(b));
                return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            // Fast path: In-place update if device list is unchanged (prevents visual tree rebuild and flicker)
            bool listMatches = _pillMap.Count == displayDevices.Count;
            if (listMatches)
            {
                int idx = 0;
                foreach (var kvp in _pillMap)
                {
                    if (idx >= displayDevices.Count || kvp.Key != displayDevices[idx].Id)
                    {
                        listMatches = false;
                        break;
                    }
                    idx++;
                }
            }

            if (listMatches && displayDevices.Count > 0)
            {
                foreach (var dev in displayDevices)
                {
                    if (_pillMap.TryGetValue(dev.Id, out var tuple))
                    {
                        UpdatePillContent(tuple.Pill, tuple.Icon, tuple.Battery, dev);
                    }
                }
                return;
            }

            // Full rebuild only when devices are added or removed
            StripContainer.Children.Clear();
            _pillMap.Clear();

            if (displayDevices.Count == 0)
            {
                var fallbackPill = CreateFallbackPill();
                StripContainer.Children.Add(fallbackPill);
                return;
            }

            foreach (var dev in displayDevices)
            {
                var (pill, txtIcon, txtBattery) = CreateDevicePill(dev);
                _pillMap[dev.Id] = (pill, txtIcon, txtBattery);
                StripContainer.Children.Add(pill);
            }

            UpdatePosition(true);
        }

        private (Border Pill, TextBlock Icon, TextBlock Battery) CreateDevicePill(DeviceInfo dev)
        {
            var pill = new Border
            {
                Style = (Style)Resources["TaskbarPill"],
                Tag = dev
            };

            var stack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            var fluentIcons = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

            var txtIcon = new TextBlock
            {
                Text = GetDeviceGlyph(dev),
                FontFamily = fluentIcons,
                FontSize = 14,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            var txtChargingIcon = new TextBlock
            {
                Text = "\uE945", // Fluent LightningBolt
                FontFamily = fluentIcons,
                FontSize = 10.5,
                Margin = new Thickness(0, 0, 3, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };

            var txtBattery = new TextBlock
            {
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center,
                Tag = txtChargingIcon
            };

            UpdatePillContent(pill, txtIcon, txtBattery, dev);

            stack.Children.Add(txtIcon);
            stack.Children.Add(txtChargingIcon);
            stack.Children.Add(txtBattery);
            pill.Child = stack;

            var capturedDev = dev;
            pill.MouseEnter += (s, e) =>
            {
                if (_settings.HoverFlyoutEnabled)
                {
                    var pt = pill.PointToScreen(new Point(pill.ActualWidth / 2, 0));
                    _flyoutWindow.ShowAt(new System.Drawing.Point((int)pt.X, (int)pt.Y), capturedDev);
                }
            };

            pill.MouseLeftButtonUp += (s, e) =>
            {
                e.Handled = true;
                AppLogger.Log($"Pill LeftClick: Device={capturedDev?.Name}, FlyoutVisible={_flyoutWindow.IsVisible}");
                if (_flyoutWindow.IsVisible && !_flyoutWindow.IsPinned)
                {
                    _flyoutWindow.HideFlyout();
                }
                else
                {
                    var pt = pill.PointToScreen(new Point(pill.ActualWidth / 2, 0));
                    _flyoutWindow.ShowAt(new System.Drawing.Point((int)pt.X, (int)pt.Y), capturedDev);
                }
            };

            pill.MouseDown += (s, e) =>
            {
                if (e.ClickCount == 2 && e.ChangedButton == MouseButton.Left)
                {
                    e.Handled = true;
                    _onOpenMainWindow();
                }
            };

            pill.MouseRightButtonUp += (s, e) =>
            {
                e.Handled = true;
                ShowContextMenu(capturedDev);
            };

            return (pill, txtIcon, txtBattery);
        }

        private void UpdatePillContent(Border pill, TextBlock txtIcon, TextBlock txtBattery, DeviceInfo dev)
        {
            txtIcon.Text = GetDeviceGlyph(dev);
            var txtCharging = txtBattery.Tag as TextBlock;

            Brush iconBrush;
            string batteryText;
            Brush textBrush;

            if (!dev.IsActive)
            {
                iconBrush = new SolidColorBrush(_isDarkTheme ? Color.FromArgb(145, 255, 255, 255) : Color.FromArgb(120, 0, 0, 0));
                batteryText = "OFF";
                textBrush = new SolidColorBrush(_isDarkTheme ? Color.FromArgb(135, 255, 255, 255) : Color.FromArgb(115, 0, 0, 0));
                if (txtCharging != null) txtCharging.Visibility = Visibility.Collapsed;
            }
            else
            {
                iconBrush = new SolidColorBrush(_isDarkTheme ? Color.FromRgb(255, 255, 255) : Color.FromRgb(26, 26, 26));
                batteryText = $"{dev.BatteryPercentage}%";

                if (dev.IsCharging)
                {
                    textBrush = new SolidColorBrush(_isDarkTheme ? Color.FromRgb(96, 205, 255) : Color.FromRgb(0, 95, 184));
                    if (txtCharging != null)
                    {
                        txtCharging.Foreground = textBrush;
                        txtCharging.Visibility = Visibility.Visible;
                    }
                }
                else
                {
                    if (txtCharging != null) txtCharging.Visibility = Visibility.Collapsed;
                    if (dev.BatteryPercentage > 50)
                        textBrush = new SolidColorBrush(_isDarkTheme ? Color.FromRgb(108, 203, 95) : Color.FromRgb(15, 123, 15));
                    else if (dev.BatteryPercentage > 20)
                        textBrush = new SolidColorBrush(_isDarkTheme ? Color.FromRgb(252, 225, 0) : Color.FromRgb(158, 98, 0));
                    else
                        textBrush = new SolidColorBrush(_isDarkTheme ? Color.FromRgb(255, 153, 164) : Color.FromRgb(196, 43, 28));
                }
            }

            txtIcon.Foreground = iconBrush;
            txtBattery.Text = batteryText;
            txtBattery.Foreground = textBrush;

            string dpiPart = dev.HasDpiInfo && dev.ActiveDpi > 0 ? $" · {dev.ActiveDpi} DPI" : "";
            string tooltipText = dev.IsActive
                ? $"{dev.Name}: {dev.BatteryPercentage}%{(dev.IsCharging ? " (Carregando)" : "")}{dpiPart}"
                : $"{dev.Name}: Inativo";
            pill.ToolTip = tooltipText;
        }

        private Border CreateFallbackPill()
        {
            var pill = new Border
            {
                Style = (Style)Resources["TaskbarPill"]
            };

            var stack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            var icon = new TextBlock
            {
                Text = "\uE7FC",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 14,
                Margin = new Thickness(0, 0, 6, 0),
                Foreground = new SolidColorBrush(_isDarkTheme ? Color.FromRgb(255, 255, 255) : Color.FromRgb(26, 26, 26)),
                VerticalAlignment = VerticalAlignment.Center
            };

            var txt = new TextBlock
            {
                Text = "Logitech G",
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = new SolidColorBrush(_isDarkTheme ? Color.FromRgb(255, 255, 255) : Color.FromRgb(26, 26, 26)),
                VerticalAlignment = VerticalAlignment.Center
            };

            stack.Children.Add(icon);
            stack.Children.Add(txt);
            pill.Child = stack;
            pill.ToolTip = "Logitech G HUB: Aguardando dispositivos...";

            pill.MouseEnter += (s, e) =>
            {
                if (_settings.HoverFlyoutEnabled)
                {
                    var pt = pill.PointToScreen(new Point(pill.ActualWidth / 2, 0));
                    _flyoutWindow.ShowAt(new System.Drawing.Point((int)pt.X, (int)pt.Y));
                }
            };

            pill.MouseLeftButtonUp += (s, e) =>
            {
                e.Handled = true;
                if (_flyoutWindow.IsVisible && !_flyoutWindow.IsPinned)
                {
                    _flyoutWindow.HideFlyout();
                }
                else
                {
                    var pt = pill.PointToScreen(new Point(pill.ActualWidth / 2, 0));
                    _flyoutWindow.ShowAt(new System.Drawing.Point((int)pt.X, (int)pt.Y));
                }
            };

            pill.MouseDown += (s, e) =>
            {
                if (e.ClickCount == 2 && e.ChangedButton == MouseButton.Left)
                {
                    e.Handled = true;
                    _onOpenMainWindow();
                }
            };

            pill.MouseRightButtonUp += (s, e) =>
            {
                e.Handled = true;
                ShowContextMenu(null);
            };

            return pill;
        }

        private string GetDeviceGlyph(DeviceInfo dev)
        {
            var s = ((dev.DeviceType ?? "") + " " + (dev.Name ?? "")).ToUpperInvariant();
            if (s.Contains("MOUSE") || s.Contains("SUPERLIGHT") || s.Contains("G305") || s.Contains("G502")) return "\uE962"; // Mouse
            if (s.Contains("KEYBOARD") || s.Contains("TECLADO") || s.Contains("TKL") || s.Contains("G515")) return "\uE765"; // KeyboardClassic
            if (s.Contains("HEADSET") || s.Contains("HEADPHONE") || s.Contains("FONE") || s.Contains("AUDIO") || s.Contains("G325")) return "\uE7F6"; // Headphones
            return "\uE83F"; // Battery
        }

        private void ShowContextMenu(DeviceInfo? dev)
        {
            var menu = new ContextMenu();

            if (dev != null)
            {
                string dpiInfo = dev.HasDpiInfo && dev.ActiveDpi > 0 ? $" · {dev.ActiveDpi} DPI" : "";
                var headerItem = new MenuItem
                {
                    Header = $"{dev.Name} — {(dev.IsActive ? $"{dev.BatteryPercentage}%{dpiInfo}" : "Inativo")}",
                    IsEnabled = false,
                    FontWeight = FontWeights.SemiBold
                };
                menu.Items.Add(headerItem);
                menu.Items.Add(new Separator());
            }

            var itemDashboard = new MenuItem { Header = "Abrir janela principal" };
            itemDashboard.Click += (s, e) => _onOpenMainWindow();
            menu.Items.Add(itemDashboard);

            var itemSettings = new MenuItem { Header = "Configurações" };
            itemSettings.Click += (s, e) => _onOpenSettings();
            menu.Items.Add(itemSettings);

            var itemGHub = new MenuItem { Header = "Abrir Logitech G HUB" };
            itemGHub.Click += (s, e) =>
            {
                try
                {
                    var path = @"C:\Program Files\LGHUB\lghub.exe";
                    if (System.IO.File.Exists(path))
                    {
                        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                    }
                }
                catch { }
            };
            menu.Items.Add(itemGHub);

            menu.Items.Add(new Separator());

            var itemRefresh = new MenuItem { Header = "Atualizar agora" };
            itemRefresh.Click += async (s, e) => await _service.RefreshNowAsync();
            menu.Items.Add(itemRefresh);

            menu.Items.Add(new Separator());

            var itemExit = new MenuItem { Header = "Fechar" };
            itemExit.Click += (s, e) => _onExit();
            menu.Items.Add(itemExit);

            menu.IsOpen = true;
        }

        private double _lastLeft = double.NaN;
        private double _lastTop = double.NaN;
        private double _lastWidth = double.NaN;

        public void BringToTop()
        {
            if (_isDisposed) return;
            try
            {
                var helper = new WindowInteropHelper(this);
                if (helper.Handle != IntPtr.Zero)
                {
                    if (NativeMethods.IsForegroundWindowFullscreen(helper.Handle))
                    {
                        if (Visibility != Visibility.Hidden)
                        {
                            Visibility = Visibility.Hidden;
                        }
                        return;
                    }

                    NativeMethods.SetWindowPos(helper.Handle, (IntPtr)NativeMethods.HWND_TOPMOST,
                        0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                }
            }
            catch { }
        }

        private void CheckPositionAndState()
        {
            if (_isDisposed) return;

            var helper = new WindowInteropHelper(this);
            IntPtr hwnd = helper.Handle;

            bool isFullscreen = NativeMethods.IsForegroundWindowFullscreen(hwnd);
            bool shouldBeVisible = (_settings.DisplayMode != "FloatingWindow") && !isFullscreen;

            if (shouldBeVisible)
            {
                if (Visibility != Visibility.Visible)
                {
                    Visibility = Visibility.Visible;
                }
                UpdatePosition(false);
                BringToTop();
            }
            else
            {
                if (Visibility != Visibility.Hidden)
                {
                    Visibility = Visibility.Hidden;
                }
            }
        }

        public void UpdatePosition(bool force = false)
        {
            if (_isDisposed) return;

            try
            {
                var screen = System.Windows.Forms.Screen.PrimaryScreen ?? System.Windows.Forms.Screen.AllScreens[0];
                var bounds = screen.Bounds;
                var workArea = screen.WorkingArea;

                // Taskbar height on standard Windows bottom layout
                double taskbarTop = workArea.Bottom;
                double taskbarHeight = bounds.Bottom - workArea.Bottom;
                if (taskbarHeight < 30) taskbarHeight = 48;

                // Strip height is 34px, center vertically within taskbar
                double stripHeight = 34;
                double targetTop = taskbarTop + (taskbarHeight - stripHeight) / 2.0;

                // Determine notification area start
                IntPtr taskbarHwnd = NativeMethods.FindWindow("Shell_TrayWnd", null);
                double targetLeft;

                if (taskbarHwnd != IntPtr.Zero)
                {
                    if (NativeMethods.GetWindowRect(taskbarHwnd, out var tbRect) && tbRect.Height >= 30)
                    {
                        taskbarTop = tbRect.Top;
                        taskbarHeight = tbRect.Height;
                        targetTop = taskbarTop + (taskbarHeight - stripHeight) / 2.0;
                    }

                    IntPtr trayHwnd = NativeMethods.FindWindowEx(taskbarHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
                    if (trayHwnd != IntPtr.Zero && NativeMethods.GetWindowRect(trayHwnd, out var trayRect))
                    {
                        // Position strip immediately to the left of TrayNotifyWnd with 8px margin
                        targetLeft = trayRect.Left - ActualWidth - 8;
                    }
                    else
                    {
                        // Fallback: estimate notification area width ~260px
                        targetLeft = bounds.Right - 260 - ActualWidth - 8;
                    }
                }
                else
                {
                    targetLeft = bounds.Right - 260 - ActualWidth - 8;
                }

                if (targetLeft < 0) targetLeft = 0;

                // Anti-flicker: Only update window coordinates if position or width actually changed!
                if (!force &&
                    !double.IsNaN(_lastLeft) &&
                    Math.Abs(targetLeft - _lastLeft) < 1.0 &&
                    Math.Abs(targetTop - _lastTop) < 1.0 &&
                    Math.Abs(ActualWidth - _lastWidth) < 1.0)
                {
                    BringToTop();
                    return;
                }

                _lastLeft = targetLeft;
                _lastTop = targetTop;
                _lastWidth = ActualWidth;

                Left = targetLeft;
                Top = targetTop;
                AppLogger.Log($"TaskbarStripWindow UpdatePosition applied: Left={targetLeft}, Top={targetTop}, ActualWidth={ActualWidth}");

                BringToTop();
            }
            catch { }
        }

        public void Dispose()
        {
            _isDisposed = true;
            _positionTimer.Stop();

            if (_winEventHook != IntPtr.Zero)
            {
                try
                {
                    NativeMethods.UnhookWinEvent(_winEventHook);
                }
                catch { }
                _winEventHook = IntPtr.Zero;
            }

            Close();
        }
    }
}
