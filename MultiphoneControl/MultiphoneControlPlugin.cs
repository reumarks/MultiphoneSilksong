using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using BepInEx;
using HarmonyLib;
using UnityEngine;
using WebSocketSharp.Server;

namespace MultiphoneControl
{
    [BepInPlugin("com.reumarks.multiphonecontrol", "Multiphone Control", "1.0.0")]
    public class MultiphoneControlPlugin : BaseUnityPlugin
    {
        private Harmony harmony;

        // Server Variables
        private HttpServer wsServer;
        private const int PORT = 8080;

        // Device Tracking
        public readonly ConcurrentDictionary<string, DeviceState> ActiveDevices = new ConcurrentDictionary<string, DeviceState>();
        public readonly ConcurrentDictionary<string, ControllerInputService> ActiveConnections = new ConcurrentDictionary<string, ControllerInputService>();
        private int nextDeviceId = 1;
        private string hostSessionId = null;
        private readonly object hostLock = new object();

        // Button Management
        public readonly HashSet<string> DisabledButtons = new HashSet<string>();

        // Button Distribution Mode
        public enum DistributionMode
        {
            None,
            HostOnly,
            Distributed
        }
        public DistributionMode CurrentMode { get; private set; } = DistributionMode.None;

        // Game Mode
        public enum GameMode
        {
            Constant,
            PressCount,
            IndividualTimed,
            UnisonTimer
        }
        public GameMode CurrentGameMode { get; private set; } = GameMode.Constant;

        // Settings
        public int UnisonTimerSeconds { get; private set; } = 30;
        private float unisonTimerCountdown = 0f;
        private readonly System.Random random = new System.Random();

        // Button timers for IndividualTimed mode
        private readonly ConcurrentDictionary<string, float> buttonTimers = new ConcurrentDictionary<string, float>();
        private readonly ConcurrentDictionary<string, bool> buttonTimerStarted = new ConcurrentDictionary<string, bool>();

        // Button List
        public ActionButton[] ActionButtons =
        {
            new ActionButton("Jump", "Jump", 10, 30),
            new ActionButton("Attack", "Attack", 10, 10),
            new ActionButton("Dash", "Dash", 3, 20),
            new ActionButton("Cast", "Bind", 1, 5),
            new ActionButton("SuperDash", "Harpoon", 5, 40),
            new ActionButton("QuickCast", "Skill/Tool", 5, 15),
            new ActionButton("Up", "Up", 10, 10),
            new ActionButton("Down", "Down", 10, 20),
            new ActionButton("Left", "Left", 15, 40),
            new ActionButton("Right", "Right", 15, 40),
        };

        // Host-only buttons (never distributed)
        public ActionButton[] HostOnlyButtons =
        {
            new ActionButton("Submit", "Submit", 0, 0),
            new ActionButton("Cancel", "Cancel", 0, 0),
            new ActionButton("OpenInventory", "OpenInventory", 0, 0),
            new ActionButton("DreamNail", "Needolin", 0, 0),
        };

        // Resource Variables
        public string FullClientHtml;
        private const string ASSET_FOLDER = "assets";
        private const string HTML_FILENAME = "index.html";

        public string GetNextDeviceId()
        {
            return $"Client_{Interlocked.Increment(ref nextDeviceId)}";
        }

        public bool RegisterConnection(string sessionId, ControllerInputService service, bool isHostConnection)
        {
            if (isHostConnection)
            {
                lock (hostLock)
                {
                    // If a host is already registered with the same sessionId, keep it
                    if (hostSessionId == sessionId)
                    {
                        ActiveConnections.TryAdd(sessionId, service);
                        LogInfo($"Host reconnected from session {sessionId}");
                        return true;
                    }
                    // Otherwise register as new host
                    else if (hostSessionId == null)
                    {
                        hostSessionId = sessionId;
                        ActiveConnections.TryAdd(sessionId, service);
                        LogInfo($"Host registered from session {sessionId}");
                        return true;
                    }
                    else
                    {
                        LogWarning($"Host session already exists. Rejecting new host connection.");
                        return false;
                    }
                }
            }
            else
            {
                ActiveConnections.TryAdd(sessionId, service);
                LogInfo($"Controller registered from session {sessionId}");
                return false;
            }
        }

        public void UnregisterConnection(string sessionId)
        {
            ActiveConnections.TryRemove(sessionId, out _);

            // If host disconnects, reset everything
            lock (hostLock)
            {
                if (sessionId == hostSessionId)
                {
                    LogInfo("Host disconnected. Resetting distribution mode.");
                    // Don't null hostSessionId - let the host reconnect with their session
                    CurrentMode = DistributionMode.None;

                    // Clear all button assignments and timers
                    foreach (var device in ActiveDevices.Values)
                    {
                        device.AssignedButtons.Clear();
                    }
                    buttonTimers.Clear();
                    buttonTimerStarted.Clear();
                    unisonTimerCountdown = 0f;
                    return;
                }
            }

            // If non-host disconnects, redistribute their buttons
            if (ActiveDevices.TryGetValue(sessionId, out DeviceState disconnectedDevice))
            {
                RedistributeButtonsFromDevice(disconnectedDevice);
            }
        }

        public void HandleModeSelection(string mode)
        {
            if (mode == "HostOnly")
            {
                CurrentMode = DistributionMode.HostOnly;
                CurrentGameMode = GameMode.Constant;
                DistributeButtonsToHost();
            }
            else if (mode == "Distributed")
            {
                CurrentMode = DistributionMode.Distributed;
                DistributeButtonsEvenly();
            }
            LogInfo($"Distribution mode set to: {CurrentMode}");
        }

        public void HandleGameModeSelection(string gameMode)
        {
            switch (gameMode)
            {
                case "Constant":
                    CurrentGameMode = GameMode.Constant;
                    break;
                case "PressCount":
                    CurrentGameMode = GameMode.PressCount;
                    break;
                case "IndividualTimed":
                    CurrentGameMode = GameMode.IndividualTimed;
                    InitializeIndividualTimers();
                    break;
                case "UnisonTimer":
                    CurrentGameMode = GameMode.UnisonTimer;
                    unisonTimerCountdown = UnisonTimerSeconds;
                    break;
            }
            LogInfo($"Game mode set to: {CurrentGameMode}");

            // Redistribute with new mode
            if (CurrentMode == DistributionMode.HostOnly)
            {
                DistributeButtonsToHost();
            }
            else if (CurrentMode == DistributionMode.Distributed)
            {
                DistributeButtonsEvenly();
            }
        }

        public void HandleUnisonTimerUpdate(int seconds)
        {
            UnisonTimerSeconds = seconds;
            if (CurrentGameMode == GameMode.UnisonTimer)
            {
                unisonTimerCountdown = UnisonTimerSeconds;
            }
            LogInfo($"Unison timer set to: {UnisonTimerSeconds} seconds");
        }

        public void HandleButtonToggle(string buttonName, bool isEnabled)
        {
            if (isEnabled)
            {
                DisabledButtons.Remove(buttonName);
            }
            else
            {
                DisabledButtons.Add(buttonName);

                // Remove this button from all devices immediately
                foreach (var deviceEntry in ActiveDevices)
                {
                    if (deviceEntry.Value.AssignedButtons.ContainsKey(buttonName))
                    {
                        deviceEntry.Value.AssignedButtons.TryRemove(buttonName, out _);
                        if (ActiveConnections.TryGetValue(deviceEntry.Key, out ControllerInputService service))
                        {
                            service.SendMessage($"RemoveButton:{buttonName}");
                        }
                    }
                }
            }
            LogInfo($"Button {buttonName} is now {(isEnabled ? "enabled" : "disabled")}");
        }

        private void ResetIndividualButtonTimer(string buttonName)
        {
            var button = ActionButtons.FirstOrDefault(b => b.ButtonName == buttonName);
            if (button != null)
            {
                buttonTimers.AddOrUpdate(buttonName, (float)button.TotalTime, (key, oldValue) => (float)button.TotalTime);
                buttonTimerStarted.AddOrUpdate(buttonName, false, (key, oldValue) => false);
            }
        }

        private void InitializeIndividualTimers()
        {
            buttonTimers.Clear();
            buttonTimerStarted.Clear();
            foreach (var button in ActionButtons)
            {
                ResetIndividualButtonTimer(button.ButtonName);
            }
            LogInfo("Initialized individual button timers");
        }

        private void DistributeButtonsToHost()
        {
            ClearAllButtons();

            lock (hostLock)
            {
                if (hostSessionId != null && ActiveDevices.TryGetValue(hostSessionId, out DeviceState hostDevice))
                {
                    if (ActiveConnections.TryGetValue(hostSessionId, out ControllerInputService hostService))
                    {
                        int assignedCount = 0;
                        foreach (var button in ActionButtons)
                        {
                            if (DisabledButtons.Contains(button.ButtonName))
                            {
                                continue;
                            }

                            int displayValue = GetButtonDisplayValue(button);
                            hostDevice.AssignedButtons.TryAdd(button.ButtonName, displayValue);
                            hostService.SendMessage($"AddButton:{button.ButtonName}:{displayValue}:{CurrentGameMode}");
                            assignedCount++;
                        }

                        // Also add host-only buttons
                        foreach (var button in HostOnlyButtons)
                        {
                            hostDevice.AssignedButtons.TryAdd(button.ButtonName, 0);
                            hostService.SendMessage($"AddButton:{button.ButtonName}:0:Constant");
                            assignedCount++;
                        }

                        LogInfo($"Assigned {assignedCount} buttons to host device (excluding {DisabledButtons.Count} disabled buttons)");
                    }
                }
                else
                {
                    LogWarning($"Host device not found or no active connection. hostSessionId: {hostSessionId}");
                }
            }
        }

        private void DistributeButtonsEvenly()
        {
            ClearAllButtons();

            var devices = ActiveDevices.ToList();
            if (devices.Count == 0) return;

            var availableButtons = ActionButtons
                .Where(b => !DisabledButtons.Contains(b.ButtonName))
                .OrderBy(b => random.Next())
                .ToArray();

            if (availableButtons.Length == 0)
            {
                LogInfo("No buttons available to distribute (all disabled)");
                return;
            }

            int buttonsPerDevice = availableButtons.Length / devices.Count;
            int remainder = availableButtons.Length % devices.Count;
            int buttonIndex = 0;

            foreach (var deviceEntry in devices)
            {
                int buttonsForThisDevice = buttonsPerDevice + (remainder > 0 ? 1 : 0);
                if (remainder > 0) remainder--;

                for (int i = 0; i < buttonsForThisDevice && buttonIndex < availableButtons.Length; i++)
                {
                    var button = availableButtons[buttonIndex++];
                    int displayValue = GetButtonDisplayValue(button);
                    deviceEntry.Value.AssignedButtons.TryAdd(button.ButtonName, displayValue);

                    if (ActiveConnections.TryGetValue(deviceEntry.Key, out ControllerInputService service))
                    {
                        service.SendMessage($"AddButton:{button.ButtonName}:{displayValue}:{CurrentGameMode}");
                    }

                    if (CurrentGameMode == GameMode.IndividualTimed)
                    {
                        ResetIndividualButtonTimer(button.ButtonName);
                    }
                }
            }
        }

        private int GetButtonDisplayValue(ActionButton button)
        {
            switch (CurrentGameMode)
            {
                case GameMode.PressCount:
                    return button.TotalPresses;
                case GameMode.IndividualTimed:
                    return button.TotalTime;
                case GameMode.UnisonTimer:
                    return UnisonTimerSeconds;
                case GameMode.Constant:
                default:
                    return 0;
            }
        }

        private void ClearAllButtons()
        {
            foreach (var deviceEntry in ActiveDevices)
            {
                deviceEntry.Value.AssignedButtons.Clear();
                if (ActiveConnections.TryGetValue(deviceEntry.Key, out ControllerInputService service))
                {
                    service.SendMessage("ClearButtons:");
                }
            }
            buttonTimers.Clear();
            buttonTimerStarted.Clear();
            unisonTimerCountdown = 0f;
        }

        public void HandleButtonDepleted(string sessionId, string buttonName)
        {
            if (!ActiveDevices.TryGetValue(sessionId, out DeviceState sourceDevice))
            {
                return;
            }

            if (ActiveConnections.TryGetValue(sessionId, out ControllerInputService sourceService))
            {
                sourceService.SendMessage($"RemoveButton:{buttonName}");
            }

            sourceDevice.AssignedButtons.TryRemove(buttonName, out _);

            var button = ActionButtons.FirstOrDefault(b => b.ButtonName == buttonName);
            if (button == null) return;

            if (DisabledButtons.Contains(buttonName))
            {
                return;
            }

            var targetDeviceEntry = ActiveDevices
                .Where(d => d.Key != sessionId)
                .OrderBy(d => d.Value.AssignedButtons.Count)
                .ThenBy(d => random.Next())
                .FirstOrDefault();

            if (targetDeviceEntry.Equals(default(KeyValuePair<string, DeviceState>)))
            {
                if (CurrentMode == DistributionMode.Distributed && ActiveDevices.Count == 1)
                {
                    int displayValue = GetButtonDisplayValue(button);
                    sourceDevice.AssignedButtons.TryAdd(buttonName, displayValue);
                    if (ActiveConnections.TryGetValue(sessionId, out ControllerInputService sourceServiceAgain))
                    {
                        sourceServiceAgain.SendMessage($"AddButton:{buttonName}:{displayValue}:{CurrentGameMode}");
                    }
                }
                return;
            }

            int newDisplayValue = GetButtonDisplayValue(button);
            targetDeviceEntry.Value.AssignedButtons.TryAdd(buttonName, newDisplayValue);
            if (ActiveConnections.TryGetValue(targetDeviceEntry.Key, out ControllerInputService targetService))
            {
                targetService.SendMessage($"AddButton:{buttonName}:{newDisplayValue}:{CurrentGameMode}");
            }

            if (CurrentGameMode == GameMode.IndividualTimed)
            {
                ResetIndividualButtonTimer(buttonName);
            }
        }

        public void HandleButtonPressed(string sessionId, string buttonName)
        {
            if (CurrentGameMode == GameMode.IndividualTimed)
            {
                if (buttonTimerStarted.TryGetValue(buttonName, out bool started) && !started)
                {
                    var button = ActionButtons.FirstOrDefault(b => b.ButtonName == buttonName);
                    if (button != null)
                    {
                        buttonTimerStarted.AddOrUpdate(buttonName, true, (key, oldValue) => true);
                    }
                }
            }
        }

        private void RedistributeButtonsFromDevice(DeviceState disconnectedDevice)
        {
            if (disconnectedDevice.AssignedButtons.IsEmpty) return;

            var buttonsToRedistribute = disconnectedDevice.AssignedButtons.ToList();

            foreach (var buttonEntry in buttonsToRedistribute)
            {
                var button = ActionButtons.FirstOrDefault(b => b.ButtonName == buttonEntry.Key);
                if (button == null) continue;

                if (DisabledButtons.Contains(button.ButtonName))
                {
                    continue;
                }

                var targetDeviceEntry = ActiveDevices
                    .Where(d => d.Value.DeviceId != disconnectedDevice.DeviceId)
                    .OrderBy(d => d.Value.AssignedButtons.Count)
                    .ThenBy(d => random.Next())
                    .FirstOrDefault();

                if (!targetDeviceEntry.Equals(default(KeyValuePair<string, DeviceState>)))
                {
                    int displayValue = GetButtonDisplayValue(button);
                    targetDeviceEntry.Value.AssignedButtons.TryAdd(buttonEntry.Key, displayValue);
                    if (ActiveConnections.TryGetValue(targetDeviceEntry.Key, out ControllerInputService service))
                    {
                        service.SendMessage($"AddButton:{buttonEntry.Key}:{displayValue}:{CurrentGameMode}");
                    }

                    if (CurrentGameMode == GameMode.IndividualTimed)
                    {
                        ResetIndividualButtonTimer(buttonEntry.Key);
                    }
                }
            }
        }

        private void RedistributeAllButtonsRandomly()
        {
            var allButtons = new List<string>();
            foreach (var device in ActiveDevices.Values)
            {
                allButtons.AddRange(device.AssignedButtons.Keys.Where(b => !DisabledButtons.Contains(b)));
                device.AssignedButtons.Clear();
            }

            foreach (var connectionEntry in ActiveConnections)
            {
                connectionEntry.Value.SendMessage("ClearButtons:");
            }

            var devices = ActiveDevices.ToList();
            if (devices.Count == 0) return;

            var shuffledButtons = allButtons.OrderBy(b => random.Next()).ToArray();
            int buttonsPerDevice = shuffledButtons.Length / devices.Count;
            int remainder = shuffledButtons.Length % devices.Count;
            int buttonIndex = 0;

            foreach (var deviceEntry in devices)
            {
                int buttonsForThisDevice = buttonsPerDevice + (remainder > 0 ? 1 : 0);
                if (remainder > 0) remainder--;

                for (int i = 0; i < buttonsForThisDevice && buttonIndex < shuffledButtons.Length; i++)
                {
                    var buttonName = shuffledButtons[buttonIndex++];
                    var button = ActionButtons.FirstOrDefault(b => b.ButtonName == buttonName);
                    if (button != null)
                    {
                        deviceEntry.Value.AssignedButtons.TryAdd(buttonName, UnisonTimerSeconds);
                        if (ActiveConnections.TryGetValue(deviceEntry.Key, out ControllerInputService service))
                        {
                            service.SendMessage($"AddButton:{buttonName}:{UnisonTimerSeconds}:{CurrentGameMode}");
                        }
                    }
                }
            }

            unisonTimerCountdown = UnisonTimerSeconds;
        }

        public void LogInfo(string message)
        {
            Logger.LogInfo(message);
        }

        public void LogError(string message)
        {
            Logger.LogError(message);
        }

        public void LogWarning(string message)
        {
            Logger.LogWarning(message);
        }

        protected void Awake()
        {
            try
            {
                LogInfo("MultiphoneControl: Initializing Harmony patches...");
                harmony = new Harmony("com.reumarks.multiphonecontrol");
                harmony.PatchAll();

                HeroControllerPatches.Initialize(this);

                LoadWebResources();
                StartServer();
            }
            catch (Exception ex)
            {
                LogError("MultiphoneControl: Initialization failed: " + ex);
            }
        }

        protected void OnDestroy()
        {
            StopServer();
            harmony?.UnpatchSelf();
        }

        private void StartServer()
        {
            wsServer = new HttpServer(PORT);

            wsServer.AddWebSocketService<ControllerInputService>("/controller", () =>
            {
                return new ControllerInputService { Plugin = this, IsHostConnection = false };
            });

            wsServer.AddWebSocketService<ControllerInputService>("/host", () =>
            {
                return new ControllerInputService { Plugin = this, IsHostConnection = true };
            });

            wsServer.OnGet += (sender, e) =>
            {
                var req = e.Request;
                var res = e.Response;

                if (req.RawUrl == "/" || req.RawUrl == "/index.html" || req.RawUrl == "/host" || req.RawUrl == "/host.html")
                {
                    res.StatusCode = 200;
                    res.ContentType = "text/html; charset=utf-8";
                    res.ContentEncoding = Encoding.UTF8;

                    byte[] buffer = Encoding.UTF8.GetBytes(FullClientHtml);
                    res.ContentLength64 = buffer.Length;

                    res.OutputStream.Write(buffer, 0, buffer.Length);
                    res.OutputStream.Close();
                }
                else
                {
                    res.StatusCode = 404;
                    res.OutputStream.Close();
                }
            };

            wsServer.Start();

            string localIP;
            using (Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0))
            {
                socket.Connect("8.8.8.8", 65530);
                IPEndPoint endPoint = socket.LocalEndPoint as IPEndPoint;
                localIP = endPoint.Address.ToString();
            }

            LogInfo($"Server running on http://{localIP}:{PORT}/");
        }

        private void StopServer()
        {
            if (wsServer != null && wsServer.IsListening)
            {
                wsServer.Stop();
                wsServer = null;
            }
        }

        private void LoadWebResources()
        {
            string assemblyPath = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string assetFolderPath = Path.Combine(assemblyPath, ASSET_FOLDER);
            string htmlPath = Path.Combine(assetFolderPath, HTML_FILENAME);

            if (!File.Exists(htmlPath)) throw new FileNotFoundException($"HTML file not found! Expected at: {htmlPath}");

            FullClientHtml = File.ReadAllText(htmlPath);
            LogInfo("Loaded web resources successfully.");
        }

        protected void Update()
        {
            if (ActiveDevices.IsEmpty || CurrentMode == DistributionMode.None) return;

            float deltaTime = Time.deltaTime;

            if (CurrentGameMode == GameMode.IndividualTimed && CurrentMode == DistributionMode.Distributed)
            {
                var timersToUpdate = buttonTimers.ToList();
                foreach (var timerEntry in timersToUpdate)
                {
                    string buttonName = timerEntry.Key;
                    float currentTime = timerEntry.Value;

                    if (!buttonTimerStarted.TryGetValue(buttonName, out bool started) || !started)
                    {
                        continue;
                    }

                    if (currentTime > 0)
                    {
                        float newTime = currentTime - deltaTime;
                        if (!buttonTimers.TryUpdate(buttonName, newTime, currentTime))
                        {
                            continue;
                        }

                        int secondsRemaining = Mathf.CeilToInt(newTime);
                        int previousSeconds = Mathf.CeilToInt(currentTime);

                        if (secondsRemaining != previousSeconds)
                        {
                            foreach (var deviceEntry in ActiveDevices)
                            {
                                if (deviceEntry.Value.AssignedButtons.ContainsKey(buttonName))
                                {
                                    int oldValue = deviceEntry.Value.AssignedButtons[buttonName];
                                    deviceEntry.Value.AssignedButtons.TryUpdate(buttonName, secondsRemaining, oldValue);
                                    if (ActiveConnections.TryGetValue(deviceEntry.Key, out ControllerInputService service))
                                    {
                                        service.SendMessage($"UpdateButton:{buttonName}:{secondsRemaining}");
                                    }
                                }
                            }
                        }

                        if (newTime <= 0)
                        {
                            var deviceWithButton = ActiveDevices.FirstOrDefault(d => d.Value.AssignedButtons.ContainsKey(buttonName));
                            if (!deviceWithButton.Equals(default(KeyValuePair<string, DeviceState>)))
                            {
                                HandleButtonDepleted(deviceWithButton.Key, buttonName);
                            }
                        }
                    }
                }
            }

            if (CurrentGameMode == GameMode.UnisonTimer && CurrentMode == DistributionMode.Distributed)
            {
                if (unisonTimerCountdown <= 0)
                {
                    RedistributeAllButtonsRandomly();
                    return;
                }

                float previousTime = unisonTimerCountdown;
                unisonTimerCountdown -= deltaTime;

                int secondsRemaining = Mathf.CeilToInt(unisonTimerCountdown);
                int previousSeconds = Mathf.CeilToInt(previousTime);

                if (secondsRemaining != previousSeconds || secondsRemaining == UnisonTimerSeconds)
                {
                    foreach (var deviceEntry in ActiveDevices)
                    {
                        foreach (var buttonName in deviceEntry.Value.AssignedButtons.Keys.ToList())
                        {
                            int oldValue = deviceEntry.Value.AssignedButtons[buttonName];
                            deviceEntry.Value.AssignedButtons.TryUpdate(buttonName, secondsRemaining, oldValue);
                        }
                        if (ActiveConnections.TryGetValue(deviceEntry.Key, out ControllerInputService service))
                        {
                            service.SendMessage($"UpdateAllButtons:{secondsRemaining}");
                        }
                    }
                }
            }
        }
    }
}