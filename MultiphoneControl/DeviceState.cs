using System.Collections.Concurrent;
using System.Collections.Generic;

namespace MultiphoneControl
{
    public class DeviceState
    {
        public string IP { get; set; }
        public string DeviceId { get; set; }
        public bool IsHost { get; set; }
        public ConcurrentDictionary<string, bool> ButtonStates { get; } = new ConcurrentDictionary<string, bool>();
        public ConcurrentDictionary<string, int> AssignedButtons { get; } = new ConcurrentDictionary<string, int>();
    }
}