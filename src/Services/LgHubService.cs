using WpfApp = System.Windows.Application;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using GHubWidget.Models;

namespace GHubWidget.Services
{
    public class LgHubService : IDisposable
    {
        private const string WebSocketUri = "ws://127.0.0.1:9010";
        private ClientWebSocket? _webSocket;
        private CancellationTokenSource? _cts;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly Dictionary<string, DeviceInfo> _deviceMap = new();
        private bool _disposed;

        public ObservableCollection<DeviceInfo> Devices { get; } = new();

        public bool IsConnected { get; private set; }
        public string StatusMessage { get; private set; } = "Iniciando conexão...";
        public int RefreshIntervalSeconds { get; set; } = 5;

        public event Action<bool, string>? ConnectionStatusChanged;
        public event Action<DeviceInfo>? LowBatteryAlertTriggered;

        public void Start()
        {
            _cts = new CancellationTokenSource();
            _ = Task.Run(() => ConnectionWorkerAsync(_cts.Token));
        }

        public async Task RefreshNowAsync()
        {
            if (IsConnected && _webSocket?.State == WebSocketState.Open && _cts != null)
            {
                await SendJsonAsync("{\"path\":\"/devices/list\",\"verb\":\"GET\"}", _cts.Token);

                List<string> deviceIds;
                lock (_deviceMap)
                {
                    deviceIds = new List<string>(_deviceMap.Keys);
                }

                foreach (var id in deviceIds)
                {
                    var req = $"{{\"path\":\"/battery/{id}/state\",\"verb\":\"GET\"}}";
                    await SendJsonAsync(req, _cts.Token);
                    await SendJsonAsync($"{{\"path\":\"/dpi/{id}/state\",\"verb\":\"GET\"}}", _cts.Token);
                    await SendJsonAsync($"{{\"path\":\"/devices/{id}/dpi\",\"verb\":\"GET\"}}", _cts.Token);
                }

                await SendJsonAsync("{\"path\":\"/cards\",\"verb\":\"GET\"}", _cts.Token);
                TryLoadDpiFromLocalLghubSettings();
            }
        }

        private async Task ConnectionWorkerAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                try
                {
                    UpdateStatus(false, "Conectando ao Logitech G HUB...");
                    _webSocket = new ClientWebSocket();
                    _webSocket.Options.AddSubProtocol("json");
                    _webSocket.Options.SetRequestHeader("Origin", "file://");

                    using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        connectCts.CancelAfter(4000);
                        await _webSocket.ConnectAsync(new Uri(WebSocketUri), connectCts.Token);
                    }

                    if (_webSocket.State == WebSocketState.Open)
                    {
                        UpdateStatus(true, "Conectado ao G HUB");

                        // Subscribe to real-time events from G HUB
                        await SendJsonAsync("{\"path\":\"/devices/state/changed\",\"verb\":\"SUBSCRIBE\"}", ct);
                        await SendJsonAsync("{\"path\":\"/battery/state/changed\",\"verb\":\"SUBSCRIBE\"}", ct);
                        await SendJsonAsync("{\"path\":\"/dpi/state/changed\",\"verb\":\"SUBSCRIBE\"}", ct);
                        await SendJsonAsync("{\"path\":\"/devices/dpi/changed\",\"verb\":\"SUBSCRIBE\"}", ct);
                        await SendJsonAsync("{\"path\":\"/cards/changed\",\"verb\":\"SUBSCRIBE\"}", ct);

                        // Initial device list & cards request
                        await SendJsonAsync("{\"path\":\"/devices/list\",\"verb\":\"GET\"}", ct);
                        await SendJsonAsync("{\"path\":\"/cards\",\"verb\":\"GET\"}", ct);

                        // Run listen loop & timer concurrently
                        var listenTask = ListenLoopAsync(_webSocket, ct);
                        var refreshTask = RefreshTimerLoopAsync(ct);

                        await Task.WhenAny(listenTask, refreshTask);
                    }
                }
                catch
                {
                    // Connection failed or lost
                }
                finally
                {
                    UpdateStatus(false, "Aguardando Logitech G HUB...");
                    CleanUpSocket();
                }

                if (!ct.IsCancellationRequested)
                {
                    await Task.Delay(3000, ct).ContinueWith(_ => { });
                }
            }
        }

        private async Task RefreshTimerLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && IsConnected && _webSocket?.State == WebSocketState.Open)
            {
                int delayMs = Math.Max(2, RefreshIntervalSeconds) * 1000;
                await Task.Delay(delayMs, ct);

                if (_webSocket.State == WebSocketState.Open)
                {
                    await SendJsonAsync("{\"path\":\"/devices/list\",\"verb\":\"GET\"}", ct);

                    // Also explicitly request battery for all known devices
                    List<string> deviceIds;
                    lock (_deviceMap)
                    {
                        deviceIds = new List<string>(_deviceMap.Keys);
                    }

                    foreach (var id in deviceIds)
                    {
                        var req = $"{{\"path\":\"/battery/{id}/state\",\"verb\":\"GET\"}}";
                        await SendJsonAsync(req, ct);
                    }

                    TryLoadDpiFromLocalLghubSettings();
                }
            }
        }

        private async Task ListenLoopAsync(ClientWebSocket ws, CancellationToken ct)
        {
            var buffer = new byte[65536];
            using var ms = new MemoryStream();

            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result;
                ms.SetLength(0);

                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    var json = Encoding.UTF8.GetString(ms.ToArray());
                    ProcessMessage(json);
                }
            }
        }

        private void ProcessMessage(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (!root.TryGetProperty("path", out var pathProp))
                    return;

                var path = pathProp.GetString() ?? string.Empty;

                if (path == "/devices/list")
                {
                    HandleDevicesList(root);
                }
                else if (path.StartsWith("/battery/") && path.EndsWith("/state"))
                {
                    HandleBatteryState(root, path);
                }
                else if (path == "/battery/state/changed")
                {
                    HandleBatteryState(root, path);
                }
                else if (path == "/devices/state/changed")
                {
                    _ = RefreshNowAsync();
                }
                else if (path.Contains("dpi", StringComparison.OrdinalIgnoreCase) ||
                         path.Contains("card", StringComparison.OrdinalIgnoreCase))
                {
                    HandleDpiMessage(root, path);
                }
            }
            catch { }
        }

        private void HandleDevicesList(JsonElement root)
        {
            if (!root.TryGetProperty("payload", out var payload) ||
                !payload.TryGetProperty("deviceInfos", out var deviceInfos) ||
                deviceInfos.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var currentIds = new HashSet<string>();

            foreach (var item in deviceInfos.EnumerateArray())
            {
                var id = item.GetProperty("id").GetString() ?? string.Empty;
                if (string.IsNullOrEmpty(id)) continue;
                currentIds.Add(id);

                var name = item.TryGetProperty("extendedDisplayName", out var nameProp) ? nameProp.GetString() : null;
                if (string.IsNullOrEmpty(name))
                {
                    name = item.TryGetProperty("displayName", out var dProp) ? dProp.GetString() : id;
                }

                var state = item.TryGetProperty("state", out var stateProp) ? stateProp.GetString() : "ACTIVE";
                var connType = item.TryGetProperty("connectionType", out var connProp) ? connProp.GetString() : "WIRELESS";
                var devType = "UNKNOWN";

                int activeInterfaceCount = 0;
                if (item.TryGetProperty("activeInterfaces", out var interfaces) && interfaces.ValueKind == JsonValueKind.Array)
                {
                    activeInterfaceCount = interfaces.GetArrayLength();
                    foreach (var iface in interfaces.EnumerateArray())
                    {
                        if (iface.TryGetProperty("deviceType", out var dt))
                        {
                            devType = dt.GetString() ?? devType;
                            break;
                        }
                    }
                }

                bool isActive = string.Equals(state, "ACTIVE", StringComparison.OrdinalIgnoreCase);
                if (activeInterfaceCount == 0 && string.Equals(connType, "WIRELESS", StringComparison.OrdinalIgnoreCase))
                {
                    isActive = false;
                }

                WpfApp.Current?.Dispatcher.Invoke(() =>
                {
                    lock (_deviceMap)
                    {
                        if (!_deviceMap.TryGetValue(id, out var dev))
                        {
                            dev = new DeviceInfo
                            {
                                Id = id,
                                Name = name ?? id,
                                DeviceType = devType,
                                ConnectionType = connType ?? "WIRELESS",
                                IsActive = isActive
                            };
                            _deviceMap[id] = dev;
                            Devices.Add(dev);
                        }
                        else
                        {
                            dev.Name = name ?? dev.Name;
                            dev.DeviceType = devType != "UNKNOWN" ? devType : dev.DeviceType;
                            dev.ConnectionType = connType ?? dev.ConnectionType;
                            dev.IsActive = isActive;
                        }
                    }
                });

                // Always fetch battery & DPI state for each device
                _ = SendJsonAsync($"{{\"path\":\"/battery/{id}/state\",\"verb\":\"GET\"}}", CancellationToken.None);
                if (devType.Contains("MOUSE", StringComparison.OrdinalIgnoreCase) ||
                    (name != null && (name.Contains("MOUSE", StringComparison.OrdinalIgnoreCase) ||
                                      name.Contains("SUPERLIGHT", StringComparison.OrdinalIgnoreCase) ||
                                      name.Contains("G305", StringComparison.OrdinalIgnoreCase) ||
                                      name.Contains("G502", StringComparison.OrdinalIgnoreCase))))
                {
                    _ = SendJsonAsync($"{{\"path\":\"/dpi/{id}/state\",\"verb\":\"GET\"}}", CancellationToken.None);
                    _ = SendJsonAsync($"{{\"path\":\"/devices/{id}/dpi\",\"verb\":\"GET\"}}", CancellationToken.None);
                }
            }

            TryLoadDpiFromLocalLghubSettings();

            // Mark devices that are no longer reported in deviceInfos as inactive
            WpfApp.Current?.Dispatcher.Invoke(() =>
            {
                lock (_deviceMap)
                {
                    foreach (var kvp in _deviceMap)
                    {
                        if (!currentIds.Contains(kvp.Key))
                        {
                            kvp.Value.IsActive = false;
                        }
                    }
                }
            });
        }

        private void HandleBatteryState(JsonElement root, string path)
        {
            string? deviceId = null;
            if (root.TryGetProperty("payload", out var payload) && payload.TryGetProperty("deviceId", out var dIdProp))
            {
                deviceId = dIdProp.GetString();
            }
            else
            {
                // Parse from path: /battery/{id}/state
                var parts = path.Split('/');
                if (parts.Length >= 3)
                {
                    deviceId = parts[2];
                }
            }

            if (string.IsNullOrEmpty(deviceId))
                return;

            // Check if result has an error code (e.g. NO_SUCH_PATH when device is off)
            bool hasError = false;
            if (root.TryGetProperty("result", out var resProp))
            {
                if (resProp.TryGetProperty("code", out var codeProp))
                {
                    var code = codeProp.GetString();
                    if (!string.IsNullOrEmpty(code) && !string.Equals(code, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                    {
                        hasError = true;
                    }
                }
            }

            if (hasError || !root.TryGetProperty("payload", out payload))
            {
                // Device battery cannot be read -> device is off or disconnected
                WpfApp.Current?.Dispatcher.Invoke(() =>
                {
                    lock (_deviceMap)
                    {
                        if (_deviceMap.TryGetValue(deviceId, out var dev))
                        {
                            dev.IsActive = false;
                        }
                    }
                });
                return;
            }

            int percentage = payload.TryGetProperty("percentage", out var pProp) ? pProp.GetInt32() : 0;
            bool charging = payload.TryGetProperty("charging", out var chProp) && chProp.GetBoolean();
            double mileage = payload.TryGetProperty("mileage", out var mProp) ? mProp.GetDouble() : 0;
            double maxLifespan = payload.TryGetProperty("maxLifeSpan", out var mlProp) ? mlProp.GetDouble() : 0;

            double consumption = 0;
            if (payload.TryGetProperty("consumption", out var cProp) && cProp.TryGetProperty("value", out var vProp))
            {
                consumption = vProp.GetDouble();
            }

            WpfApp.Current?.Dispatcher.Invoke(() =>
            {
                lock (_deviceMap)
                {
                    if (_deviceMap.TryGetValue(deviceId, out var dev))
                    {
                        dev.BatteryPercentage = percentage;
                        dev.IsCharging = charging;
                        dev.Mileage = mileage;
                        dev.MaxLifespan = maxLifespan;
                        dev.ConsumptionMw = consumption;
                        dev.IsActive = true;

                        if (percentage <= 20 && !charging)
                        {
                            LowBatteryAlertTriggered?.Invoke(dev);
                        }
                    }
                }
            });
        }

        private void HandleDpiMessage(JsonElement root, string path)
        {
            if (root.TryGetProperty("result", out var resProp) &&
                resProp.TryGetProperty("code", out var codeProp))
            {
                var code = codeProp.GetString();
                if (!string.IsNullOrEmpty(code) && !string.Equals(code, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                    return;
            }

            if (!root.TryGetProperty("payload", out var payload))
                return;

            string? deviceId = null;
            if (payload.TryGetProperty("deviceId", out var dIdProp))
            {
                deviceId = dIdProp.GetString();
            }
            else
            {
                var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && (parts[0] == "dpi" || parts[0] == "devices") && parts[1] != "state" && parts[1] != "dpi")
                {
                    deviceId = parts[1];
                }
            }

            int activeDpi = 0;
            var levels = new List<int>();
            ExtractDpiFromElement(payload, ref activeDpi, levels);

            if (activeDpi <= 0 && levels.Count == 0)
                return;

            ApplyDpiToMouse(deviceId, activeDpi, levels);
        }

        private static void ExtractDpiFromElement(JsonElement el, ref int activeDpi, List<int> levels)
        {
            if (el.ValueKind == JsonValueKind.Object)
            {
                if (el.TryGetProperty("dpiTable", out var dpiTable) && dpiTable.ValueKind == JsonValueKind.Object)
                {
                    ReadDpiObject(dpiTable, ref activeDpi, levels);
                    if (activeDpi > 0 || levels.Count > 0) return;
                }

                ReadDpiObject(el, ref activeDpi, levels);
                if (activeDpi > 0 && levels.Count > 0) return;

                foreach (var prop in el.EnumerateObject())
                {
                    if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        ExtractDpiFromElement(prop.Value, ref activeDpi, levels);
                        if (activeDpi > 0 && levels.Count > 0) return;
                    }
                }
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray())
                {
                    ExtractDpiFromElement(item, ref activeDpi, levels);
                    if (activeDpi > 0 && levels.Count > 0) return;
                }
            }
        }

        private static void ReadDpiObject(JsonElement obj, ref int activeDpi, List<int> levels)
        {
            foreach (var listKey in new[] { "levels", "dpiLevels", "dpis", "dpiSlots" })
            {
                if (levels.Count == 0 && obj.TryGetProperty(listKey, out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int v) && v >= 50 && v <= 50000)
                        {
                            levels.Add(v);
                        }
                        else if (item.ValueKind == JsonValueKind.Object)
                        {
                            // HERO 2 / modern Logitech mice store levels as { "x": 800, "y": 800 } or { "dpi": 800 }
                            foreach (var k in new[] { "x", "dpi", "value", "dpiX" })
                            {
                                if (item.TryGetProperty(k, out var sub) && sub.ValueKind == JsonValueKind.Number && sub.TryGetInt32(out int sv) && sv >= 50 && sv <= 50000)
                                {
                                    levels.Add(sv);
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            foreach (var key in new[] { "activeDpi", "currentDpi", "dpi", "defaultDpi" })
            {
                if (activeDpi <= 0 && obj.TryGetProperty(key, out var val))
                {
                    if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int n))
                    {
                        if (n >= 50 && n <= 50000)
                        {
                            activeDpi = n;
                        }
                        else if (n >= 0 && n < levels.Count)
                        {
                            activeDpi = levels[n];
                        }
                    }
                    else if (val.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var k in new[] { "x", "dpi", "value", "dpiX" })
                        {
                            if (val.TryGetProperty(k, out var sub) && sub.ValueKind == JsonValueKind.Number && sub.TryGetInt32(out int sv) && sv >= 50 && sv <= 50000)
                            {
                                activeDpi = sv;
                                break;
                            }
                        }
                    }
                }
            }

            if (activeDpi <= 0 && levels.Count > 0)
            {
                foreach (var idxKey in new[] { "activeIndex", "currentIndex", "index", "activeDpiIndex" })
                {
                    if (obj.TryGetProperty(idxKey, out var idxProp) && idxProp.ValueKind == JsonValueKind.Number && idxProp.TryGetInt32(out int idx) && idx >= 0 && idx < levels.Count)
                    {
                        activeDpi = levels[idx];
                        break;
                    }
                }
            }
        }

        private void ApplyDpiToMouse(string? deviceId, int activeDpi, List<int> levels)
        {
            WpfApp.Current?.Dispatcher.Invoke(() =>
            {
                lock (_deviceMap)
                {
                    if (!string.IsNullOrEmpty(deviceId) && _deviceMap.TryGetValue(deviceId, out var target) && target.IsMouse)
                    {
                        target.UpdateDpi(activeDpi, levels.Count > 0 ? levels : null);
                        return;
                    }

                    foreach (var dev in _deviceMap.Values)
                    {
                        if (dev.IsMouse)
                        {
                            dev.UpdateDpi(activeDpi, levels.Count > 0 ? levels : null);
                        }
                    }
                }
            });
        }

        /// <summary>
        /// Read-only fallback that inspects %LOCALAPPDATA%\LGHUB\settings.db-wal, settings.db, and settings.json
        /// for the active mouse dpiTable/dpiSlots without modifying any G HUB files.
        /// </summary>
        private void TryLoadDpiFromLocalLghubSettings()
        {
            try
            {
                var lghubDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LGHUB");

                var candidates = new[]
                {
                    Path.Combine(lghubDir, "settings.db-wal"),
                    Path.Combine(lghubDir, "settings.db"),
                    Path.Combine(lghubDir, "settings.json")
                };

                int bestActive = 0;
                List<int> bestLevels = new();

                foreach (var file in candidates)
                {
                    if (!File.Exists(file)) continue;

                    byte[] rawBytes;
                    using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        rawBytes = new byte[fs.Length];
                        int offset = 0;
                        while (offset < rawBytes.Length)
                        {
                            int read = fs.Read(rawBytes, offset, rawBytes.Length - offset);
                            if (read <= 0) break;
                            offset += read;
                        }
                    }

                    var content = Encoding.UTF8.GetString(rawBytes);

                    foreach (var anchor in new[] { "\"dpiTable\"", "\"mouseSettings\"", "\"dpiSlots\"" })
                    {
                        int searchFrom = content.Length;
                        int scanned = 0;
                        while (searchFrom > 0 && scanned < 40)
                        {
                            int idx = content.LastIndexOf(anchor, searchFrom - 1, StringComparison.Ordinal);
                            if (idx < 0) break;
                            searchFrom = idx;
                            scanned++;

                            int braceStart = content.IndexOf('{', idx + anchor.Length);
                            if (braceStart < 0 || braceStart - idx > 40) continue;

                            string? jsonObj = ExtractBalancedJsonObject(content, braceStart, 2048);
                            if (jsonObj == null) continue;

                            try
                            {
                                using var doc = JsonDocument.Parse(jsonObj);
                                int a = 0;
                                var lvls = new List<int>();
                                ExtractDpiFromElement(doc.RootElement, ref a, lvls);
                                if (lvls.Count > bestLevels.Count ||
                                    (lvls.Count == bestLevels.Count && lvls.Count > 0 && a > 0 && bestActive == 0) ||
                                    (bestLevels.Count == 0 && a > 0 && bestActive == 0))
                                {
                                    bestActive = a;
                                    bestLevels = lvls;
                                    if (bestLevels.Count >= 2 && bestActive > 0)
                                    {
                                        ApplyDpiToMouse(null, bestActive, bestLevels);
                                        return;
                                    }
                                }
                            }
                            catch { }
                        }
                    }

                    if (bestLevels.Count > 0 || bestActive > 0)
                    {
                        ApplyDpiToMouse(null, bestActive, bestLevels);
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                Helpers.AppLogger.Log($"TryLoadDpiFromLocalLghubSettings error: {ex.Message}");
            }
        }

        private static string? ExtractBalancedJsonObject(string source, int startBraceIndex, int maxLength)
        {
            int depth = 0;
            bool inString = false;
            bool escape = false;
            int limit = Math.Min(source.Length, startBraceIndex + maxLength);
            var sb = new StringBuilder(256);

            for (int i = startBraceIndex; i < limit; i++)
            {
                char c = source[i];
                // Skip non-printable binary control bytes from SQLite page headers
                if (c < 0x20 && c != '\r' && c != '\n' && c != '\t')
                {
                    continue;
                }

                sb.Append(c);

                if (escape)
                {
                    escape = false;
                    continue;
                }
                if (c == '\\' && inString)
                {
                    escape = true;
                    continue;
                }
                if (c == '"')
                {
                    inString = !inString;
                    continue;
                }

                if (!inString)
                {
                    if (c == '{') depth++;
                    else if (c == '}')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            return sb.ToString();
                        }
                    }
                }
            }

            return null;
        }

        private async Task SendJsonAsync(string json, CancellationToken ct)
        {
            if (_webSocket?.State != WebSocketState.Open)
                return;

            var bytes = Encoding.UTF8.GetBytes(json);
            await _sendLock.WaitAsync(ct);
            try
            {
                if (_webSocket?.State == WebSocketState.Open)
                {
                    await _webSocket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
                }
            }
            catch { }
            finally
            {
                _sendLock.Release();
            }
        }

        private void UpdateStatus(bool connected, string message)
        {
            IsConnected = connected;
            StatusMessage = message;
            WpfApp.Current?.Dispatcher.Invoke(() =>
            {
                ConnectionStatusChanged?.Invoke(connected, message);
            });
        }

        private void CleanUpSocket()
        {
            try
            {
                if (_webSocket != null)
                {
                    if (_webSocket.State == WebSocketState.Open)
                    {
                        _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).Wait(1000);
                    }
                    _webSocket.Dispose();
                }
            }
            catch { }
            _webSocket = null;
        }

        public void Dispose()
        {
            _disposed = true;
            _cts?.Cancel();
            CleanUpSocket();
            _sendLock.Dispose();
        }
    }
}
