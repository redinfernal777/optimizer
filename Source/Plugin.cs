using System;
using System.Reflection;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Plugins;

namespace Optimizer
{
    // Optimizer: lowers physics and network cost of rotor/hinge-heavy builds.
    //
    //  1. Physics solver:  the game forces at least 8 solver iterations and
    //     2 microsteps for every joint and contact. This plugin can lower
    //     that (fewer = cheaper, but joints get a bit softer).
    //  2. Network, far:    objects farther than 20 m from a player are sent
    //     to that player less often.
    //  3. Network, subgrids: grids on rotors/hinges/pistons send their
    //     position less often (NetworkPatches.cs).
    //  4. Network, joint velocity: scripts that change rotor/hinge/piston
    //     velocity every tick no longer cause a network update every tick.
    //  5. Self-collision:  (optional) parts of the same mech stop colliding
    //     with each other.
    //
    // Settings: Optimizer.ini in the game's user data folder (normally
    // %AppData%\SpaceEngineers), created on first run.
    public class Plugin : IPlugin
    {
        public const string Name = "Optimizer";

        public static OptimizerConfig Config;

        SelfCollision selfCollision;
        bool announced;
        bool chatHooked;
        int frame;
        int statsFrames;

        public void Init(object gameInstance)
        {
            Config = OptimizerConfig.Load();

            if(!Config.Enabled)
            {
                Log.Info("disabled in Optimizer.ini, no patches applied.");
                return;
            }

            // Patch class by class, so one hook that no longer matches the
            // game (after an update) doesn't stop all the others.
            var harmony = new Harmony("redinfernal777.optimizer");

            foreach(Type type in Assembly.GetExecutingAssembly().GetTypes())
            {
                if(type.GetCustomAttributes(typeof(HarmonyPatch), false).Length == 0)
                    continue;

                try
                {
                    harmony.CreateClassProcessor(type).Patch();
                }
                catch(Exception e)
                {
                    Log.Error("patch " + type.Name + " not applied: " + e.Message);
                }
            }
            try
            {
                ProfilerSections.Apply(harmony);
            }
            catch(Exception e)
            {
                Log.Error("profiler details not available: " + e.Message);
            }

            selfCollision = new SelfCollision();

            Log.Info("loaded. " + Config.Describe());
        }

        public void Update()
        {
            if(Config == null || !Config.Enabled)
                return;

            var session = MySession.Static;

            if(session == null || !session.Ready)
            {
                if(announced)
                    OnWorldUnloaded();

                return;
            }

            AnnounceOnce();
            frame++;

            try
            {
                string report = Profiler.Tick();

                if(report != null)
                    MyAPIGateway.Utilities.ShowMessage(Name, "profile done, report saved: " + report);
            }
            catch(Exception e)
            {
                Profiler.Active = false;
                Log.Error("profiler failed: " + e);
                MyAPIGateway.Utilities.ShowMessage(Name, "profile failed, see game log.");
            }

            if(IsHost())
            {
                try
                {
                    if(frame % 60 == 1)
                        Subgrids.Rebuild(Config);

                    JointVelocityPatch.Flush(Config);

                    if(Config.StatsLogSeconds > 0 && ++statsFrames >= Config.StatsLogSeconds * 60)
                    {
                        statsFrames = 0;
                        Log.Info("network: " + NetStats.TakeSummary() + ", " + Subgrids.Count + " subgrids");
                    }
                }
                catch(Exception e)
                {
                    Log.Error("network update failed: " + e);
                }
            }

            if(selfCollision == null)
                return;

            try
            {
                selfCollision.Update();
            }
            catch(Exception e)
            {
                // Never take the game down: switch the feature off instead.
                Log.Error("self-collision feature failed and was turned off: " + e);
                Config.NoMechSelfCollision = false;
            }
        }

        public void Dispose()
        {
            try
            {
                if(selfCollision != null)
                    selfCollision.RestoreAll();
            }
            catch(Exception)
            {
            }

            UnhookChat();

            // Deliberately no UnpatchAll(): it can break other plugins.
        }

        static bool IsHost()
        {
            return MyMultiplayer.Static != null && Sandbox.Game.Multiplayer.Sync.IsServer;
        }

        void OnWorldUnloaded()
        {
            announced = false;
            frame = 0;
            Subgrids.Clear();
            Profiler.Active = false;
            JointVelocityPatch.Clear();
            UnhookChat();
        }

        void AnnounceOnce()
        {
            if(announced || MyAPIGateway.Utilities == null)
                return;

            announced = true;
            HookChat();

            try
            {
                MyAPIGateway.Utilities.ShowMessage(
                    Name,
                    "active: " + Config.Describe() +
                    (SolverPatch.WorldsPatched > 0
                        ? " (solver applied to " + SolverPatch.WorldsPatched + " physics world(s))"
                        : "") +
                    ". Type /optimizer profile to measure what is slow.");
            }
            catch(Exception)
            {
            }
        }

        void HookChat()
        {
            if(chatHooked || MyAPIGateway.Utilities == null)
                return;

            MyAPIGateway.Utilities.MessageEntered += OnChat;
            chatHooked = true;
        }

        void UnhookChat()
        {
            if(!chatHooked)
                return;

            try
            {
                if(MyAPIGateway.Utilities != null)
                    MyAPIGateway.Utilities.MessageEntered -= OnChat;
            }
            catch(Exception)
            {
            }

            chatHooked = false;
        }

        void OnChat(string text, ref bool sendToOthers)
        {
            if(text == null)
                return;

            string[] words = text.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            if(words.Length == 0 || !words[0].Equals("/optimizer", StringComparison.OrdinalIgnoreCase))
                return;

            sendToOthers = false;

            if(words.Length >= 2 && words[1].Equals("profile", StringComparison.OrdinalIgnoreCase))
            {
                if(Profiler.Running)
                {
                    MyAPIGateway.Utilities.ShowMessage(Name, "a profile is already running.");
                    return;
                }

                int seconds = 30;

                if(words.Length >= 3)
                    int.TryParse(words[2], out seconds);

                seconds = Math.Max(5, Math.Min(300, seconds));
                Profiler.Start(seconds);
                MyAPIGateway.Utilities.ShowMessage(Name, "profiling for " + seconds + " s. Keep the game in focus and do what's slow.");
                return;
            }

            string msg;

            if(MyMultiplayer.Static == null)
                msg = "single player: no network traffic to save. Type /optimizer profile to measure what is slow.";
            else if(Sandbox.Game.Multiplayer.Sync.IsServer)
                msg = NetStats.TakeSummary() + ", " + Subgrids.Count + " subgrids";
            else
                msg = "network savings run on the host; ask the host to type /optimizer.";

            MyAPIGateway.Utilities.ShowMessage(Name, msg);
        }
    }
}
