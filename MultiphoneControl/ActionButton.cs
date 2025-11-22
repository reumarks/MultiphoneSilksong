using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MultiphoneControl
{
    public class ActionButton
    {
        public string ActionName { get; set; }
        public string ButtonName { get; set; }
        public int TotalPresses { get; set; }
        public int CurrentPresses { get; set; }
        public int TotalTime { get; set; }
        public int CurrentTime { get; set; }

        public ActionButton(string actionName, string buttonName, int totalPresses, int totalTime)
        {
            ActionName = actionName;
            ButtonName = buttonName;
            TotalPresses = totalPresses;
            TotalTime = totalTime;
        }
    }

}