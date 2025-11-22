using InControl;
using System.IO;

namespace MultiphoneControl
{
    public class MultiphoneBindingSource : BindingSource
    {
        private readonly MultiphoneControlPlugin plugin;
        private readonly string buttonName;

        public MultiphoneBindingSource(MultiphoneControlPlugin pluginInstance, string name)
        {
            plugin = pluginInstance;
            buttonName = name;
        }

        public override BindingSourceType BindingSourceType
        {
            get { 
                //return BindingSourceType.UnknownDeviceBindingSource; 
                return BindingSourceType.DeviceBindingSource;
            }
        }

        public override float GetValue(InputDevice device)
        {
            bool isAnyDevicePressed = false;

            // Iterate over all active devices
            foreach (var kvp in plugin.ActiveDevices)
            {
                DeviceState deviceState = kvp.Value;
                if (deviceState.ButtonStates.TryGetValue(buttonName, out bool isPressed) && isPressed)
                {
                    isAnyDevicePressed = true;
                    break;
                }
            }

            return isAnyDevicePressed ? 1.0f : 0.0f;
        }

        public override bool GetState(InputDevice device)
        {
            return GetValue(device) > 0.0f;
        }

        public override InputDeviceClass DeviceClass
        {
            get { return InputDeviceClass.Controller; }
        }

        public override InputDeviceStyle DeviceStyle
        {
            get { return InputDeviceStyle.Unknown; }
        }

        public override string Name
        {
            get { return buttonName; }
        }

        public override string DeviceName
        {
            get { return "Multiphone Controller"; }
        }

        public override bool Equals(BindingSource other)
        {
            if (other == null) return false;
            var source = other as MultiphoneBindingSource;
            return source != null && source.buttonName == buttonName;
        }

        public override void Load(BinaryReader reader, ushort dataFormatVersion) { }
        public override void Save(BinaryWriter writer) { }

        public override int GetHashCode() { return buttonName.GetHashCode(); }
    }
}