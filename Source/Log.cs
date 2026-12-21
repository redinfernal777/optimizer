using VRage.Utils;

namespace Optimizer
{
    // Lines go to the normal game log (SpaceEngineers_*.log in the game's user data folder).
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
