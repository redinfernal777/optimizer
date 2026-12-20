using VRage.Utils;

namespace Optimizer
{
    // Lines go to the normal game log: %AppData%\SpaceEngineers\SpaceEngineers_*.log
    static class Log
    {
        public static void Info(string message)
        {
            MyLog.Default.WriteLine(Plugin.Name + ": " + message);
        }

        public static void Error(string message)
        {
            MyLog.Default.WriteLine(Plugin.Name + " ERROR: " + message);
        }
    }
}
