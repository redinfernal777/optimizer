using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Optimizer
{
    public class OptimizerConfig
    {
        // Master switch. false = plugin does nothing at all.
        public bool Enabled = true;

        // Physics solver iterations per microstep. Game default and minimum: 8.
        // 6 = noticeably cheaper, joints barely softer. 4 = much cheaper,
        // mechs may sag or wobble a little. 0 = keep the game's value.
        public int SolverIterations = 6;

        // Solver microsteps per physics frame. Game default: 2.
        // 1 halves solver work again but makes joints clearly softer.
        // 0 = keep the game's value.
        public int SolverMicrosteps = 2;

        // Multiplies how many frames pass between network updates for
        // anything farther than 20 m from a player. 1.0 = game default.
        public double FarSendIntervalMultiplier = 1.5;

        // Parts of the same mech (grids joined by rotors/hinges/pistons)
        // stop colliding with each other.
        public bool NoMechSelfCollision = true;

        // A rotor/hinge/piston-connected group needs at least this many
        // grids to count as a mech for NoMechSelfCollision.
        public int MinMechGrids = 3;

        // Gyro override targets smaller than this (rad/s) don't keep a grid awake. 0 = off.
        public double GyroSleepDeadband = 0;

        // Skip the per-frame position copy for grids that haven't moved.
        public bool SkipIdleGridMotion = false;

        // Also apply NoMechSelfCollision to builds that have wheels.
        public bool SelfCollisionOnWheeledBuilds = true;

        // --- Network (host only) ---

        // Grids hanging off a rotor/hinge/piston send their position this
        // many times less often. 1.0 = game default (off).
        public double SubgridSendIntervalMultiplier = 2.0;

        // false = wheels keep the normal rate (cars stay smooth).
        public bool IncludeWheels = false;

        // Rotor/hinge velocity changes smaller than this (rad/s; for pistons
        // m/s) are not sent right away. 0.01 rad/s is about 0.1 RPM.
        public double JointVelocityDeadband = 0.01;

        // At most one joint velocity update per joint per this many ms.
        // 0 = no limit.
        public int JointVelocityMinIntervalMs = 150;

        // Small held-back changes are still sent after this many ms, so
        // everyone ends up with the exact value.
        public int JointVelocitySettleMs = 1000;

        // Print network numbers to the log every N seconds (0 = off).
        // Type /optimizer in chat for the same numbers any time.
        public int StatsLogSeconds = 0;

        // The game's own user data folder (MyFileSystem.UserDataPath), which
        // is where the game keeps its saves, logs and settings. On a normal
        // install that is %AppData%\SpaceEngineers; the game decides, not us.
        // Null while the game hasn't set it up yet.
        public static string DataFolder
        {
            get
            {
                string dir = VRage.FileSystem.MyFileSystem.UserDataPath;
                return string.IsNullOrEmpty(dir) ? null : dir;
            }
        }

        public static string FilePath
        {
            get
            {
                string dir = DataFolder;
                return dir == null ? null : Path.Combine(dir, "Optimizer.ini");
            }
        }

        public string Describe()
        {
            return "solver iterations " + (SolverIterations > 0 ? SolverIterations.ToString() : "game") +
                   ", microsteps " + (SolverMicrosteps > 0 ? SolverMicrosteps.ToString() : "game") +
                   ", far send x" + FarSendIntervalMultiplier.ToString("0.##", CultureInfo.InvariantCulture) +
                   ", mech self-collision " + (NoMechSelfCollision ? "OFF" : "on") +
                   ", skip idle grid motion " + (SkipIdleGridMotion ? "on" : "off") +
                   ", gyro sleep deadband " + GyroSleepDeadband.ToString("0.###", CultureInfo.InvariantCulture) +
                   ", subgrid send x" + SubgridSendIntervalMultiplier.ToString("0.##", CultureInfo.InvariantCulture) +
                   ", joint velocity " + (JointVelocityMinIntervalMs > 0 ? "max every " + JointVelocityMinIntervalMs + " ms" : "unlimited") +
                   " / deadband " + JointVelocityDeadband.ToString("0.###", CultureInfo.InvariantCulture);
        }

        public static OptimizerConfig Load()
        {
            var cfg = new OptimizerConfig();
            string path = FilePath;

            if(path == null)
            {
                Log.Error("the game's user data folder is not set up yet; using default settings.");
                cfg.Clamp();
                return cfg;
            }

            try
            {
                if(File.Exists(path))
                {
                    foreach(string raw in File.ReadAllLines(path))
                    {
                        string line = raw.Trim();

                        if(line.Length == 0 || line.StartsWith("#") || line.StartsWith(";"))
                            continue;

                        int eq = line.IndexOf('=');

                        if(eq <= 0)
                            continue;

                        cfg.Set(line.Substring(0, eq).Trim(), line.Substring(eq + 1).Trim());
                    }
                }
            }
            catch(Exception e)
            {
                Log.Error("could not read " + path + ", using defaults: " + e.Message);
            }

            cfg.Clamp();

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, cfg.ToFileText());
            }
            catch(Exception e)
            {
                Log.Error("could not write " + path + ": " + e.Message);
            }

            return cfg;
        }

        void Set(string key, string value)
        {
            var ci = CultureInfo.InvariantCulture;
            int i;
            double d;
            bool b;

            switch(key.ToLowerInvariant())
            {
                case "enabled":
                    if(bool.TryParse(value, out b)) Enabled = b;
                    break;
                case "solveriterations":
                    if(int.TryParse(value, NumberStyles.Integer, ci, out i)) SolverIterations = i;
                    break;
                case "solvermicrosteps":
                    if(int.TryParse(value, NumberStyles.Integer, ci, out i)) SolverMicrosteps = i;
                    break;
                case "farsendintervalmultiplier":
                    if(double.TryParse(value, NumberStyles.Float, ci, out d)) FarSendIntervalMultiplier = d;
                    break;
                case "nomechselfcollision":
                    if(bool.TryParse(value, out b)) NoMechSelfCollision = b;
                    break;
                case "gyrosleepdeadband":
                    if(double.TryParse(value, NumberStyles.Float, ci, out d)) GyroSleepDeadband = d;
                    break;
                case "skipidlegridmotion":
                    if(bool.TryParse(value, out b)) SkipIdleGridMotion = b;
                    break;
                case "selfcollisiononwheeledbuilds":
                    if(bool.TryParse(value, out b)) SelfCollisionOnWheeledBuilds = b;
                    break;
                case "minmechgrids":
                    if(int.TryParse(value, NumberStyles.Integer, ci, out i)) MinMechGrids = i;
                    break;
                case "subgridsendintervalmultiplier":
                    if(double.TryParse(value, NumberStyles.Float, ci, out d)) SubgridSendIntervalMultiplier = d;
                    break;
                case "includewheels":
                    if(bool.TryParse(value, out b)) IncludeWheels = b;
                    break;
                case "jointvelocitydeadband":
                    if(double.TryParse(value, NumberStyles.Float, ci, out d)) JointVelocityDeadband = d;
                    break;
                case "jointvelocityminintervalms":
                    if(int.TryParse(value, NumberStyles.Integer, ci, out i)) JointVelocityMinIntervalMs = i;
                    break;
                case "jointvelocitysettlems":
                    if(int.TryParse(value, NumberStyles.Integer, ci, out i)) JointVelocitySettleMs = i;
                    break;
                case "statslogseconds":
                    if(int.TryParse(value, NumberStyles.Integer, ci, out i)) StatsLogSeconds = i;
                    break;
            }
        }

        void Clamp()
        {
            if(SolverIterations < 0) SolverIterations = 0;
            if(SolverIterations > 0 && SolverIterations < 2) SolverIterations = 2;
            if(SolverIterations > 16) SolverIterations = 16;
            if(SolverMicrosteps < 0) SolverMicrosteps = 0;
            if(SolverMicrosteps > 4) SolverMicrosteps = 4;
            if(FarSendIntervalMultiplier < 1.0) FarSendIntervalMultiplier = 1.0;
            if(FarSendIntervalMultiplier > 4.0) FarSendIntervalMultiplier = 4.0;
            if(MinMechGrids < 2) MinMechGrids = 2;
            if(SubgridSendIntervalMultiplier < 1.0) SubgridSendIntervalMultiplier = 1.0;
            if(SubgridSendIntervalMultiplier > 6.0) SubgridSendIntervalMultiplier = 6.0;
            if(JointVelocityDeadband < 0) JointVelocityDeadband = 0;
            if(JointVelocityDeadband > 1.0) JointVelocityDeadband = 1.0;
            if(JointVelocityMinIntervalMs < 0) JointVelocityMinIntervalMs = 0;
            if(JointVelocityMinIntervalMs > 1000) JointVelocityMinIntervalMs = 1000;
            if(JointVelocitySettleMs < 100) JointVelocitySettleMs = 100;
            if(JointVelocitySettleMs > 10000) JointVelocitySettleMs = 10000;
            if(StatsLogSeconds < 0) StatsLogSeconds = 0;
            if(GyroSleepDeadband < 0) GyroSleepDeadband = 0;
            if(GyroSleepDeadband > 0.2) GyroSleepDeadband = 0.2;
        }

        string ToFileText()
        {
            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine("# Optimizer settings. Restart the world after changing solver values.");
            sb.AppendLine("# Everyone in the game should use the same values.");
            sb.AppendLine();
            sb.AppendLine("# false = plugin does nothing");
            sb.AppendLine("Enabled=" + (Enabled ? "true" : "false"));
            sb.AppendLine();
            sb.AppendLine("# Physics solver iterations. Game default/minimum 8. 6 = safe, 4 = fast. 0 = game value.");
            sb.AppendLine("SolverIterations=" + SolverIterations.ToString(ci));
            sb.AppendLine();
            sb.AppendLine("# Solver microsteps. Game default 2. 1 = much cheaper, softer joints. 0 = game value.");
            sb.AppendLine("SolverMicrosteps=" + SolverMicrosteps.ToString(ci));
            sb.AppendLine();
            sb.AppendLine("# Network: send things farther than 20 m this many times less often. 1.0 = game default, max 4.");
            sb.AppendLine("FarSendIntervalMultiplier=" + FarSendIntervalMultiplier.ToString("0.##", ci));
            sb.AppendLine();
            sb.AppendLine("# true = parts of the same mech stop colliding with each other.");
            sb.AppendLine("NoMechSelfCollision=" + (NoMechSelfCollision ? "true" : "false"));
            sb.AppendLine();
            sb.AppendLine("# Grids a rotor/hinge/piston group needs to count as a mech.");
            sb.AppendLine("MinMechGrids=" + MinMechGrids.ToString(ci));
            sb.AppendLine();
            sb.AppendLine("# Gyro override asking for less rotation than this (rad/s) no longer keeps a mech awake. 0 = off, try 0.01.");
            sb.AppendLine("GyroSleepDeadband=" + GyroSleepDeadband.ToString("0.###", ci));
            sb.AppendLine();
            sb.AppendLine("# true = grids that haven't moved skip the per-frame position update (saves time on standing builds).");
            sb.AppendLine("SkipIdleGridMotion=" + (SkipIdleGridMotion ? "true" : "false"));
            sb.AppendLine();
            sb.AppendLine("# true = NoMechSelfCollision also applies to builds with wheels (test it, wheels may behave differently).");
            sb.AppendLine("SelfCollisionOnWheeledBuilds=" + (SelfCollisionOnWheeledBuilds ? "true" : "false"));
            sb.AppendLine();
            sb.AppendLine("# ---- Network (only matters on the host) ----");
            sb.AppendLine();
            sb.AppendLine("# Grids on rotors/hinges/pistons send their position this many times less often.");
            sb.AppendLine("# 1.0 = game default (off), 2 = half the updates, max 6.");
            sb.AppendLine("SubgridSendIntervalMultiplier=" + SubgridSendIntervalMultiplier.ToString("0.##", ci));
            sb.AppendLine();
            sb.AppendLine("# false = wheels keep the normal rate.");
            sb.AppendLine("IncludeWheels=" + (IncludeWheels ? "true" : "false"));
            sb.AppendLine();
            sb.AppendLine("# Rotor/hinge velocity changes smaller than this (rad/s, pistons m/s) wait. 0.01 = ~0.1 RPM.");
            sb.AppendLine("JointVelocityDeadband=" + JointVelocityDeadband.ToString("0.####", ci));
            sb.AppendLine();
            sb.AppendLine("# Send each joint's velocity at most once per this many ms. 0 = no limit.");
            sb.AppendLine("JointVelocityMinIntervalMs=" + JointVelocityMinIntervalMs.ToString(ci));
            sb.AppendLine();
            sb.AppendLine("# Small held-back changes are still sent after this many ms.");
            sb.AppendLine("JointVelocitySettleMs=" + JointVelocitySettleMs.ToString(ci));
            sb.AppendLine();
            sb.AppendLine("# Write network numbers to the game log every N seconds (0 = off). /optimizer in chat shows them too.");
            sb.AppendLine("StatsLogSeconds=" + StatsLogSeconds.ToString(ci));
            return sb.ToString();
        }
    }
}
