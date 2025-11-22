using System;
using WebSocketSharp;
using WebSocketSharp.Server;

namespace MultiphoneControl
{
    public class ControllerInputService : WebSocketBehavior
    {
        public MultiphoneControlPlugin Plugin { get; set; }
        public bool IsHostConnection { get; set; } = false;
        private string FriendlyDeviceId;
        private string CurrentSessionIdKey => this.ID;
        private string ClientIP;

        public void SendMessage(string message)
        {
            Send(message);
        }

        protected override void OnOpen()
        {
            FriendlyDeviceId = Plugin.GetNextDeviceId();
            ClientIP = Context.Headers["X-Forwarded-For"] ?? Context.UserEndPoint.Address.ToString();

            if (IsHostConnection)
            {
                DeviceState hostDevice = new DeviceState
                {
                    DeviceId = FriendlyDeviceId,
                    IP = ClientIP,
                    IsHost = true
                };

                // Add button states for all buttons (regular + host-only)
                foreach (ActionButton actionButton in Plugin.ActionButtons)
                {
                    hostDevice.ButtonStates.TryAdd(actionButton.ButtonName, false);
                }
                foreach (ActionButton hostButton in Plugin.HostOnlyButtons)
                {
                    hostDevice.ButtonStates.TryAdd(hostButton.ButtonName, false);
                }

                Plugin.ActiveDevices.TryAdd(CurrentSessionIdKey, hostDevice);
                Plugin.RegisterConnection(CurrentSessionIdKey, this, IsHostConnection);
                Plugin.LogInfo($"Host connected from IP {ClientIP}");
                Send("ID:Host");
                Send("SetHost:");
            }
            else
            {
                DeviceState newDevice = new DeviceState
                {
                    DeviceId = FriendlyDeviceId,
                    IP = ClientIP,
                    IsHost = false
                };

                foreach (ActionButton actionButton in Plugin.ActionButtons)
                {
                    newDevice.ButtonStates.TryAdd(actionButton.ButtonName, false);
                }

                Plugin.ActiveDevices.TryAdd(CurrentSessionIdKey, newDevice);
                Plugin.RegisterConnection(CurrentSessionIdKey, this, IsHostConnection);

                Plugin.LogInfo($"Device {FriendlyDeviceId} connected from IP {ClientIP}. Active devices: {Plugin.ActiveDevices.Count}");

                Send($"ID:{FriendlyDeviceId}");
            }
        }

        protected override void OnMessage(WebSocketSharp.MessageEventArgs e)
        {
            if (e.IsText)
            {
                ProcessClientMessage(e.Data);
            }
        }

        protected override void OnClose(CloseEventArgs e)
        {
            string logName = FriendlyDeviceId ?? CurrentSessionIdKey;

            if (IsHostConnection)
            {
                Plugin.LogInfo("Host disconnected");
            }
            else
            {
                if (Plugin.ActiveDevices.TryGetValue(CurrentSessionIdKey, out DeviceState device))
                {
                    logName = device.DeviceId;
                }

                if (Plugin.ActiveDevices.TryRemove(CurrentSessionIdKey, out _))
                {
                    Plugin.LogInfo($"Device {logName} disconnected. Remaining devices: {Plugin.ActiveDevices.Count}");
                }
                else
                {
                    Plugin.LogWarning($"Attempted to remove unknown device: {CurrentSessionIdKey}");
                }
            }

            Plugin.UnregisterConnection(CurrentSessionIdKey);
        }

        protected override void OnError(WebSocketSharp.ErrorEventArgs e)
        {
            Plugin.LogError($"WebSocket Error for {FriendlyDeviceId ?? CurrentSessionIdKey}: {e.Message}");
        }

        private void ProcessClientMessage(string message)
        {
            string[] messageContent = message.Split(':');
            if (messageContent.Length < 2)
            {
                Plugin.LogWarning($"Invalid message format: {message}");
                return;
            }

            string command = messageContent[0];
            string data = messageContent[1];

            switch (command)
            {
                case "ModeSelect":
                    if (IsHostConnection)
                    {
                        Plugin.HandleModeSelection(data);
                    }
                    break;

                case "GameModeSelect":
                    if (IsHostConnection)
                    {
                        Plugin.HandleGameModeSelection(data);
                    }
                    break;

                case "UnisonTimerUpdate":
                    if (IsHostConnection && messageContent.Length >= 2)
                    {
                        if (int.TryParse(data, out int seconds))
                        {
                            Plugin.HandleUnisonTimerUpdate(seconds);
                        }
                    }
                    break;

                case "ToggleButton":
                    if (IsHostConnection && messageContent.Length >= 3 && bool.TryParse(messageContent[2], out bool isEnabled))
                    {
                        Plugin.HandleButtonToggle(data, isEnabled);
                    }
                    break;

                case "ButtonDepleted":
                    Plugin.HandleButtonDepleted(CurrentSessionIdKey, data);
                    break;

                case "Press":
                case "Release":
                    HandleButtonInput(data, command);
                    break;

                default:
                    HandleButtonInput(command, data);
                    break;
            }
        }

        private void HandleButtonInput(string buttonId, string action)
        {
            // FIXED: Removed the !IsHostConnection check - host can now send inputs
            if (Plugin.ActiveDevices.TryGetValue(CurrentSessionIdKey, out DeviceState deviceState))
            {
                bool newState = action.Equals("Press", StringComparison.OrdinalIgnoreCase);
                deviceState.ButtonStates.AddOrUpdate(buttonId, newState, (key, existingValue) => newState);
                Plugin.LogInfo($"INPUT RECEIVED: Device {FriendlyDeviceId} -> {buttonId}:{action}. State set to {newState}");

                if (newState)
                {
                    Plugin.HandleButtonPressed(CurrentSessionIdKey, buttonId);
                }

                // Handle press count decrement for non-host devices (host doesn't need this in HostOnly mode)
                if (action.Equals("Release", StringComparison.OrdinalIgnoreCase) &&
                    Plugin.CurrentGameMode == MultiphoneControlPlugin.GameMode.PressCount &&
                    !IsHostConnection) // Host-only mode doesn't decrement
                {
                    if (deviceState.AssignedButtons.TryGetValue(buttonId, out int remainingPresses))
                    {
                        int newCount = remainingPresses - 1;
                        if (newCount <= 0)
                        {
                            deviceState.AssignedButtons.TryRemove(buttonId, out _);
                            Send($"RemoveButton:{buttonId}");
                            Plugin.HandleButtonDepleted(CurrentSessionIdKey, buttonId);
                        }
                        else
                        {
                            deviceState.AssignedButtons.TryUpdate(buttonId, newCount, remainingPresses);
                            Send($"UpdateButton:{buttonId}:{newCount}");
                        }
                    }
                }
            }
        }
    }
}