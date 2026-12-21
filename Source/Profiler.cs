using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading;
using HarmonyLib;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ModAPI;

namespace Optimizer
{
    // In-game profiler. "/optimizer profile [seconds]" measures what the game
    // spends its simulation time on and writes a report to
    //   <game user data folder>\Optimizer_profile_<date>_<time>.txt
    //   (normally %AppData%\SpaceEngineers)
    //
    // It measures:
    //  - the whole simulation frame (MySession.Update), the physics step
    //    (MyPhysics.StepWorlds) and session components / mods
    //  - every update of every block and grid, grouped by block type,
    //    by grid, by machine (grids linked by rotors/hinges/pistons),
    //    and per programmable block
    //  - sim speed
    // It also counts what each machine contains (joints, locked joints,
    // gyros, seats, ...), since physics cost can't be split per machine.
    //
    // When no profile is running, the timing hooks only check one flag.
    static class Profiler
    {
        public static volatile bool Active;

        class Acc
        {
            public long Ticks;
            public long Calls;
        }

        static readonly ConcurrentDictionary<MyDefinitionId, Acc> byBlockDef = new ConcurrentDictionary<MyDefinitionId, Acc>();
        static readonly ConcurrentDictionary<Type, Acc> byOtherType = new ConcurrentDictionary<Type, Acc>();
        static readonly ConcurrentDictionary<long, Acc> byGrid = new ConcurrentDictionary<long, Acc>();
        static readonly ConcurrentDictionary<long, Acc> byPB = new ConcurrentDictionary<long, Acc>();
        static readonly ConcurrentDictionary<long, string> pbNames = new ConcurrentDictionary<long, string>();

        public static long SessionTicks, PhysicsTicks, ComponentsTicks, EntityWallTicks, EntityCpuTicks;

        // Detailed timing (added in v2.2)
        static readonly ConcurrentDictionary<string, Acc> sections = new ConcurrentDictionary<string, Acc>();
        static readonly ConcurrentDictionary<string, Acc> components = new ConcurrentDictionary<string, Acc>();
        static readonly ConcurrentDictionary<MethodInfo, Acc> gridJobs = new ConcurrentDictionary<MethodInfo, Acc>();
        static readonly Acc contacts = new Acc();
        static long idleUpdated0, idleSkipped0, gyroHeld0;

        static long frames;
        static readonly List<float> simSpeeds = new List<float>();

        static int framesLeft;
        static DateTime startedAt;

        public static bool Running { get { return Active; } }

        // ---------- control ----------

        public static void Start(int seconds)
        {
            byBlockDef.Clear(); byOtherType.Clear(); byGrid.Clear(); byPB.Clear(); pbNames.Clear();
            sections.Clear(); components.Clear(); gridJobs.Clear();
            contacts.Ticks = 0; contacts.Calls = 0;
            idleUpdated0 = Interlocked.Read(ref IdleGridMotionPatch.Updated);
            idleSkipped0 = Interlocked.Read(ref IdleGridMotionPatch.SkippedTotal);
            gyroHeld0 = Interlocked.Read(ref GyroSleepUpdatePatch.Held);
            MotionProfiler.Reset();
            SessionTicks = PhysicsTicks = ComponentsTicks = EntityWallTicks = EntityCpuTicks = 0;
            frames = 0;
            simSpeeds.Clear();
            framesLeft = Math.Max(1, seconds) * 60;
            startedAt = DateTime.Now;
            Active = true;
        }

        // Called once per game frame from Plugin.Update. Returns the report
        // path when a profile has just finished, otherwise null.
        public static string Tick()
        {
            if(!Active)
                return null;

            frames++;
            MotionProfiler.Sample((int)frames);

            if(frames % 30 == 0 && MyAPIGateway.Physics != null)
                simSpeeds.Add(MyAPIGateway.Physics.SimulationRatio);

            if(--framesLeft > 0)
                return null;

            Active = false;
            return WriteReport();
        }

        // ---------- recording (called from patched game code, any thread) ----------

        public static void Record(MyEntity entity, long ticks)
        {
            Interlocked.Add(ref EntityCpuTicks, ticks);

            var block = entity as MyCubeBlock;
            MyCubeGrid grid;

            if(block != null)
            {
                Add(byBlockDef.GetOrAdd(block.BlockDefinition.Id, k => new Acc()), ticks);
                grid = block.CubeGrid;

                var pb = block as MyProgrammableBlock;

                if(pb != null)
                {
                    Add(byPB.GetOrAdd(pb.EntityId, k => new Acc()), ticks);

                    if(!pbNames.ContainsKey(pb.EntityId))
                        pbNames[pb.EntityId] = pb.CustomName != null ? pb.CustomName.ToString() : "?";
                }
            }
            else
            {
                Add(byOtherType.GetOrAdd(entity.GetType(), k => new Acc()), ticks);
                grid = entity as MyCubeGrid;
            }

            if(grid != null)
                Add(byGrid.GetOrAdd(grid.EntityId, k => new Acc()), ticks);
        }

        static void Add(Acc acc, long ticks)
        {
            Interlocked.Add(ref acc.Ticks, ticks);
            Interlocked.Increment(ref acc.Calls);
        }

        // Replacements for the virtual calls inside the update loops.
        // Same stack shape as the original callvirt (entity in, nothing out).
        public static void UpdateBeforeSimulation(MyEntity e) { if(!Active) { e.UpdateBeforeSimulation(); return; } long t = Stopwatch.GetTimestamp(); try { e.UpdateBeforeSimulation(); } finally { Record(e, Stopwatch.GetTimestamp() - t); } }
        public static void UpdateBeforeSimulation10(MyEntity e) { if(!Active) { e.UpdateBeforeSimulation10(); return; } long t = Stopwatch.GetTimestamp(); try { e.UpdateBeforeSimulation10(); } finally { Record(e, Stopwatch.GetTimestamp() - t); } }
        public static void UpdateBeforeSimulation100(MyEntity e) { if(!Active) { e.UpdateBeforeSimulation100(); return; } long t = Stopwatch.GetTimestamp(); try { e.UpdateBeforeSimulation100(); } finally { Record(e, Stopwatch.GetTimestamp() - t); } }
        public static void UpdateAfterSimulation(MyEntity e) { if(!Active) { e.UpdateAfterSimulation(); return; } long t = Stopwatch.GetTimestamp(); try { e.UpdateAfterSimulation(); } finally { Record(e, Stopwatch.GetTimestamp() - t); } }
        public static void UpdateAfterSimulation10(MyEntity e) { if(!Active) { e.UpdateAfterSimulation10(); return; } long t = Stopwatch.GetTimestamp(); try { e.UpdateAfterSimulation10(); } finally { Record(e, Stopwatch.GetTimestamp() - t); } }
        public static void UpdateAfterSimulation100(MyEntity e) { if(!Active) { e.UpdateAfterSimulation100(); return; } long t = Stopwatch.GetTimestamp(); try { e.UpdateAfterSimulation100(); } finally { Record(e, Stopwatch.GetTimestamp() - t); } }
        public static void UpdateOnceBeforeFrame(MyEntity e) { if(!Active) { e.UpdateOnceBeforeFrame(); return; } long t = Stopwatch.GetTimestamp(); try { e.UpdateOnceBeforeFrame(); } finally { Record(e, Stopwatch.GetTimestamp() - t); } }
        public static void Simulate(MyEntity e) { if(!Active) { e.Simulate(); return; } long t = Stopwatch.GetTimestamp(); try { e.Simulate(); } finally { Record(e, Stopwatch.GetTimestamp() - t); } }

        public static void UpdateBeforeSimulationParallel(IMyParallelUpdateable e)
        {
            if(!Active) { e.UpdateBeforeSimulationParallel(); return; }
            long t = Stopwatch.GetTimestamp();
            try { e.UpdateBeforeSimulationParallel(); }
            finally { var me = e as MyEntity; if(me != null) Record(me, Stopwatch.GetTimestamp() - t); }
        }

        public static void UpdateAfterSimulationParallel(IMyParallelUpdateable e)
        {
            if(!Active) { e.UpdateAfterSimulationParallel(); return; }
            long t = Stopwatch.GetTimestamp();
            try { e.UpdateAfterSimulationParallel(); }
            finally { var me = e as MyEntity; if(me != null) Record(me, Stopwatch.GetTimestamp() - t); }
        }

        // ---------- detailed timing ----------

        public static void SectionTime(string key, long ticks)
        {
            Add(sections.GetOrAdd(key, k => new Acc()), ticks);
        }

        // Session components (physics, entities, networking, mods, ...)
        static void Component(VRage.Game.Components.MySessionComponentBase c, string phase, long ticks)
        {
            Add(components.GetOrAdd(c.GetType().Name + " (" + phase + ")", k => new Acc()), ticks);
        }

        public static void ComponentUpdateBeforeSimulation(VRage.Game.Components.MySessionComponentBase c) { if(!Active) { c.UpdateBeforeSimulation(); return; } long t = Stopwatch.GetTimestamp(); try { c.UpdateBeforeSimulation(); } finally { Component(c, "before", Stopwatch.GetTimestamp() - t); } }
        public static void ComponentSimulate(VRage.Game.Components.MySessionComponentBase c) { if(!Active) { c.Simulate(); return; } long t = Stopwatch.GetTimestamp(); try { c.Simulate(); } finally { Component(c, "simulate", Stopwatch.GetTimestamp() - t); } }
        public static void ComponentUpdateAfterSimulation(VRage.Game.Components.MySessionComponentBase c) { if(!Active) { c.UpdateAfterSimulation(); return; } long t = Stopwatch.GetTimestamp(); try { c.UpdateAfterSimulation(); } finally { Component(c, "after", Stopwatch.GetTimestamp() - t); } }

        // Jobs inside a grid's own update (gyros, thrust, conveyors, ...)
        public static void GridJob(MyCubeGrid grid, Action job)
        {
            if(!Active || job == null)
            {
                job();
                return;
            }

            long t = Stopwatch.GetTimestamp();

            try
            {
                job();
            }
            finally
            {
                Add(gridJobs.GetOrAdd(job.Method, k => new Acc()), Stopwatch.GetTimestamp() - t);
            }
        }

        public static void ContactDone(long ticks)
        {
            Add(contacts, ticks);
        }

        static void AppendTable(StringBuilder sb, string title, IEnumerable<KeyValuePair<string, Acc>> rows, double f, int max)
        {
            var list = rows.OrderByDescending(r => r.Value.Ticks).Take(max).ToList();

            if(list.Count == 0)
                return;

            sb.AppendLine("== " + title + " ==");

            foreach(var r in list)
                sb.AppendLine("  " + (Ms(r.Value.Ticks) / f).ToString("0.000").PadLeft(8) + " ms  " + (r.Value.Calls / f).ToString("0.#").PadLeft(7) + " calls/frame  " + r.Key);

            sb.AppendLine();
        }

        static string JobName(MethodInfo m)
        {
            Type t = m.DeclaringType;
            string type = t == null ? "?" : t.Name;

            // Lambdas live in compiler classes like <>c__DisplayClass12_0 inside the real class.
            while(t != null && t.IsNested && t.Name.StartsWith("<"))
            {
                t = t.DeclaringType;
                type = t != null ? t.Name : type;
            }

            return type + "." + m.Name;
        }

        static void AppendDetails(StringBuilder sb, double f)
        {
            sb.AppendLine("################ DETAILS ################");
            sb.AppendLine("Times are ms per frame. Sections nest: a line includes everything it calls.");
            sb.AppendLine();

            foreach(var parent in sections.Keys.Select(k => k.Substring(0, k.IndexOf(" > "))).Distinct().ToList())
                AppendTable(sb, "Inside " + parent, sections.Where(kv => kv.Key.StartsWith(parent + " > ")).Select(kv => new KeyValuePair<string, Acc>(kv.Key.Substring(parent.Length + 3), kv.Value)), f, 20);

            AppendTable(sb, "Session components (physics, entities, network, mods ...)", components, f, 25);
            AppendTable(sb, "Jobs inside grid updates (all grids together)", gridJobs.Select(kv => new KeyValuePair<string, Acc>(JobName(kv.Key), kv.Value)), f, 25);

            long upd = Interlocked.Read(ref IdleGridMotionPatch.Updated) - idleUpdated0;
            long skp = Interlocked.Read(ref IdleGridMotionPatch.SkippedTotal) - idleSkipped0;
            sb.AppendLine("== SkipIdleGridMotion ==");
            sb.AppendLine(Plugin.Config != null && Plugin.Config.SkipIdleGridMotion
                ? "  grid position updates per frame: " + (upd / f).ToString("0.#") + " done, " + (skp / f).ToString("0.#") + " skipped (" + (upd + skp > 0 ? (100.0 * skp / (upd + skp)).ToString("0") : "0") + "% skipped)"
                : "  off");
            sb.AppendLine();

            MotionProfiler.Append(sb, f);

            sb.AppendLine("== GyroSleepDeadband ==");
            sb.AppendLine(Plugin.Config != null && Plugin.Config.GyroSleepDeadband > 0
                ? "  gyro updates held back on sleeping grids: " + ((Interlocked.Read(ref GyroSleepUpdatePatch.Held) - gyroHeld0) / f).ToString("0.##") + " per frame"
                : "  off");
            sb.AppendLine();

            sb.AppendLine("== Contacts (parts touching each other or the ground) ==");
            sb.AppendLine("  " + (contacts.Calls / f).ToString("0.#") + " contact events/frame handled by the game, " + (Ms(contacts.Ticks) / f).ToString("0.000") + " ms/frame (part of the physics step)");
            sb.AppendLine();
        }

        // ---------- report ----------

        static double Ms(long ticks)
        {
            return ticks * 1000.0 / Stopwatch.Frequency;
        }

        static string WriteReport()
        {
            double f = Math.Max(1, frames);
            var sb = new StringBuilder();

            sb.AppendLine("Optimizer profile  " + startedAt.ToString("yyyy-MM-dd HH:mm:ss") + "  (" + frames + " frames, ~" + (frames / 60) + " s)");
            sb.AppendLine("World: " + (MySession.Static != null ? MySession.Static.Name : "?") +
                          ", online mode: " + (MySession.Static != null ? MySession.Static.OnlineMode.ToString() : "?") +
                          ", Optimizer: " + (Plugin.Config != null ? Plugin.Config.Describe() : "?"));
            sb.AppendLine();

            if(simSpeeds.Count > 0)
                sb.AppendLine("Sim speed: average " + simSpeeds.Average().ToString("0.00") + ", min " + simSpeeds.Min().ToString("0.00") + ", max " + simSpeeds.Max().ToString("0.00"));

            sb.AppendLine("A frame must take under 16.7 ms for sim speed 1.00.");
            sb.AppendLine();
            sb.AppendLine("== Time per frame (ms, average) ==");
            sb.AppendLine("  Whole simulation frame (MySession.Update):  " + (Ms(SessionTicks) / f).ToString("0.00"));
            sb.AppendLine("  Physics step (Havok, all joints + contacts): " + (Ms(PhysicsTicks) / f).ToString("0.00"));
            sb.AppendLine("  Block + grid updates (wall time):           " + (Ms(EntityWallTicks) / f).ToString("0.00"));
            sb.AppendLine("     sum over all threads:                    " + (Ms(EntityCpuTicks) / f).ToString("0.00"));
            sb.AppendLine("  Other session components and mods:          " + (Math.Max(0, Ms(ComponentsTicks - PhysicsTicks)) / f).ToString("0.00"));
            sb.AppendLine("  (The rest of the frame is networking, conveyors, other game systems.)");
            sb.AppendLine();

            // Block types
            var rows = new List<KeyValuePair<string, Acc>>();

            foreach(var kv in byBlockDef)
                rows.Add(new KeyValuePair<string, Acc>(kv.Key.TypeId.ToString().Replace("MyObjectBuilder_", "") + "/" + kv.Key.SubtypeName, kv.Value));

            foreach(var kv in byOtherType)
                rows.Add(new KeyValuePair<string, Acc>(kv.Key.Name, kv.Value));

            rows.Sort((a, b) => b.Value.Ticks.CompareTo(a.Value.Ticks));

            sb.AppendLine("== Block types by update time (ms per frame, all copies together) ==");

            foreach(var r in rows.Take(40))
                sb.AppendLine("  " + (Ms(r.Value.Ticks) / f).ToString("0.000").PadLeft(8) + "  " + (r.Value.Calls / f).ToString("0").PadLeft(6) + " updates/frame  " + r.Key);

            sb.AppendLine();

            // Programmable blocks
            if(byPB.Count > 0)
            {
                sb.AppendLine("== Programmable blocks (ms per frame, including the script) ==");

                foreach(var kv in byPB.OrderByDescending(k => k.Value.Ticks))
                {
                    string name;
                    pbNames.TryGetValue(kv.Key, out name);
                    sb.AppendLine("  " + (Ms(kv.Value.Ticks) / f).ToString("0.000").PadLeft(8) + "  " + name);
                }

                sb.AppendLine();
            }

            AppendMachines(sb, f);
            sb.AppendLine();
            AppendDetails(sb, f);

            string dir = OptimizerConfig.DataFolder;

            if(dir == null)
                throw new InvalidOperationException("the game's user data folder is not set up");

            string path = Path.Combine(dir, "Optimizer_profile_" + startedAt.ToString("yyyyMMdd_HHmmss") + ".txt");
            File.WriteAllText(path, sb.ToString());
            return path;
        }

        // Grids grouped into machines (linked by rotors, hinges, pistons),
        // with their update time and what they contain.
        static void AppendMachines(StringBuilder sb, double f)
        {
            if(MyAPIGateway.Entities == null || MyAPIGateway.GridGroups == null)
                return;

            var entities = new HashSet<IMyEntity>();
            MyAPIGateway.Entities.GetEntities(entities, e => e is MyCubeGrid);

            var seen = new HashSet<long>();
            var group = new List<IMyCubeGrid>();
            var machines = new List<Machine>();

            foreach(var e in entities)
            {
                var grid = (MyCubeGrid)e;

                if(grid.Closed || seen.Contains(grid.EntityId))
                    continue;

                group.Clear();
                MyAPIGateway.GridGroups.GetGroup(grid, GridLinkTypeEnum.Mechanical, group);

                if(group.Count == 0)
                    group.Add(grid);

                var m = new Machine();

                foreach(var g in group)
                {
                    seen.Add(g.EntityId);
                    var mg = g as MyCubeGrid;

                    if(mg == null)
                        continue;

                    m.Grids++;
                    m.Blocks += mg.BlocksCount;

                    if(mg.BlocksCount <= 5)
                        m.TinyGrids++;

                    if(mg.Physics != null && mg.Physics.IsActive)
                        m.ActiveBodies++;

                    if(m.Main == null || mg.BlocksCount > m.Main.BlocksCount)
                        m.Main = mg;

                    Acc acc;

                    if(byGrid.TryGetValue(mg.EntityId, out acc))
                        m.Ticks += acc.Ticks;

                    foreach(var block in mg.GetFatBlocks())
                    {
                        if(block is MyMotorSuspension) m.Wheels++;
                        else if(block is MyMotorStator)
                        {
                            m.Rotors++;
                            var ms = block as Sandbox.ModAPI.Ingame.IMyMotorStator; if(ms != null && ms.RotorLock) m.Locked++;
                        }
                        else if(block is MyPistonBase) m.Pistons++;
                        else if(block is MyGyro) { m.Gyros++; if(((MyGyro)block).GyroOverride) m.GyroOverride++; }
                        else if(block is MyCryoChamber) m.Beds++;
                        else if(block is MyCockpit) m.Seats++;
                        else if(block is MyProgrammableBlock && ((MyProgrammableBlock)block).Enabled) m.PBs++;
                        else if(block is MyThrust) m.Thrusters++;
                    }
                }

                machines.Add(m);
            }

            machines.Sort((a, b) => b.Blocks.CompareTo(a.Blocks));

            sb.AppendLine("== Machines (grids linked by rotors/hinges/pistons), biggest first ==");
            sb.AppendLine("Physics time can't be split per machine; joints and grids are what it scales with.");

            foreach(var m in machines.Take(15))
            {
                sb.AppendLine("  '" + (m.Main != null ? m.Main.DisplayName : "?") + "': " + m.Grids + " grids (" + m.TinyGrids + " with <=5 blocks), " +
                              m.Blocks + " blocks, " + m.ActiveBodies + " physics bodies awake, block updates " + (Ms(m.Ticks) / f).ToString("0.00") + " ms/frame");
                sb.AppendLine("      joints: " + m.Rotors + " rotors/hinges (" + m.Locked + " locked), " + m.Pistons + " pistons, " + m.Wheels + " wheels;  " +
                              m.Gyros + " gyros (" + m.GyroOverride + " override), " + m.Seats + " seats/desks, " + m.Beds + " beds, " + m.Thrusters + " thrusters, " + m.PBs + " PBs on");
            }

            sb.AppendLine();
            sb.AppendLine("== Single grids by block update time (ms per frame) ==");

            foreach(var kv in byGrid.OrderByDescending(k => k.Value.Ticks).Take(15))
            {
                var g = MyAPIGateway.Entities.GetEntityById(kv.Key) as MyCubeGrid;
                sb.AppendLine("  " + (Ms(kv.Value.Ticks) / f).ToString("0.000").PadLeft(8) + "  " + (g != null ? g.DisplayName + " (" + g.BlocksCount + " blocks)" : kv.Key.ToString()));
            }
        }

        class Machine
        {
            public MyCubeGrid Main;
            public int Grids, TinyGrids, Blocks, ActiveBodies, Rotors, Locked, Pistons, Wheels, Gyros, GyroOverride, Seats, Beds, PBs, Thrusters;
            public long Ticks;
        }
    }

    // ---------- hooks ----------

    // Swaps the per-entity update calls in the update loops for the timed versions above.
    [HarmonyPatch]
    static class ProfilerEntityPatch
    {
        static readonly string[] loops =
        {
            "UpdateBeforeSimulation", "UpdateBeforeSimulation10", "UpdateBeforeSimulation100",
            "UpdateAfterSimulation", "UpdateAfterSimulation10", "UpdateAfterSimulation100",
            "DispatchSimulate", "DispatchOnceBeforeFrame",
            "ParallelUpdateHandlerBeforeSimulation", "ParallelUpdateHandlerAfterSimulation",
        };

        static IEnumerable<MethodBase> TargetMethods()
        {
            foreach(string name in loops)
            {
                MethodInfo m = AccessTools.Method(typeof(MyParallelEntityUpdateOrchestrator), name);

                if(m != null)
                    yield return m;
                else
                    Log.Error("profiler: update loop " + name + " not found (game update?)");
            }
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase original)
        {
            int swapped = 0;

            foreach(var ins in code)
            {
                var called = ins.operand as MethodInfo;

                if(ins.opcode == OpCodes.Callvirt && called != null && called.GetParameters().Length == 0 && called.ReturnType == typeof(void) &&
                   (called.DeclaringType == typeof(MyEntity) || called.DeclaringType == typeof(IMyParallelUpdateable)))
                {
                    MethodInfo timed = typeof(Profiler).GetMethod(called.Name, BindingFlags.Public | BindingFlags.Static);

                    if(timed != null)
                    {
                        ins.opcode = OpCodes.Call;
                        ins.operand = timed;
                        swapped++;
                    }
                }

                yield return ins;
            }

            if(swapped == 0)
                Log.Error("profiler: nothing to time in " + original.Name + " (game update?)");
        }
    }

    [HarmonyPatch(typeof(MySession), "Update")]
    static class ProfilerSessionPatch
    {
        static void Prefix(out long __state) { __state = Profiler.Active ? Stopwatch.GetTimestamp() : 0; }
        static void Postfix(long __state) { if(__state != 0) Interlocked.Add(ref Profiler.SessionTicks, Stopwatch.GetTimestamp() - __state); }
    }

    [HarmonyPatch(typeof(MySession), "UpdateComponents")]
    static class ProfilerComponentsPatch
    {
        static void Prefix(out long __state) { __state = Profiler.Active ? Stopwatch.GetTimestamp() : 0; }
        static void Postfix(long __state) { if(__state != 0) Interlocked.Add(ref Profiler.ComponentsTicks, Stopwatch.GetTimestamp() - __state); }
    }

    [HarmonyPatch(typeof(MyPhysics), "StepWorlds")]
    static class ProfilerPhysicsPatch
    {
        static void Prefix(out long __state) { __state = Profiler.Active ? Stopwatch.GetTimestamp() : 0; }
        static void Postfix(long __state) { if(__state != 0) Interlocked.Add(ref Profiler.PhysicsTicks, Stopwatch.GetTimestamp() - __state); }
    }

    [HarmonyPatch]
    static class ProfilerDispatchPatch
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            foreach(string name in new[] { "DispatchBeforeSimulation", "DispatchSimulate", "DispatchAfterSimulation", "DispatchOnceBeforeFrame" })
            {
                MethodInfo m = AccessTools.Method(typeof(MyParallelEntityUpdateOrchestrator), name);

                if(m != null)
                    yield return m;
            }
        }

        static void Prefix(out long __state) { __state = Profiler.Active ? Stopwatch.GetTimestamp() : 0; }
        static void Postfix(long __state) { if(__state != 0) Interlocked.Add(ref Profiler.EntityWallTicks, Stopwatch.GetTimestamp() - __state); }
    }
}


namespace Optimizer
{
    // Times the methods called from inside selected game methods (the frame
    // and the physics step), by patching each called method with a plain
    // prefix/postfix. No game code is rewritten.
    static class ProfilerSections
    {
        static readonly Dictionary<MethodBase, string> names = new Dictionary<MethodBase, string>();

        public static void Apply(Harmony harmony)
        {
            var parents = new[]
            {
                AccessTools.Method(typeof(MySession), "Update"),
                AccessTools.Method(typeof(MyPhysics), "Simulate"),
                AccessTools.Method(typeof(MyPhysics), "SimulateInternal"),
                AccessTools.Method(typeof(MyPhysics), "StepWorlds"),
            };

            var prefix = new HarmonyMethod(AccessTools.Method(typeof(ProfilerSections), "Prefix"));
            var postfix = new HarmonyMethod(AccessTools.Method(typeof(ProfilerSections), "Postfix"));
            int patched = 0;

            foreach(var parent in parents)
            {
                if(parent == null)
                    continue;

                string parentName = parent.DeclaringType.Name + "." + parent.Name;
                List<CodeInstruction> code;

                try
                {
                    code = PatchProcessor.GetOriginalInstructions(parent);
                }
                catch(Exception e)
                {
                    Log.Error("profiler: could not read " + parentName + ": " + e.Message);
                    continue;
                }

                foreach(var ins in code)
                {
                    if(ins.opcode != OpCodes.Call && ins.opcode != OpCodes.Callvirt)
                        continue;

                    var callee = ins.operand as MethodInfo;

                    if(!Worth(callee))
                        continue;

                    foreach(var target in Concrete(callee))
                    {
                        if(names.ContainsKey(target))
                            continue;

                        names[target] = parentName + " > " + callee.DeclaringType.Name + "." + callee.Name;

                        try
                        {
                            harmony.Patch(target, prefix, postfix);
                            patched++;
                        }
                        catch(Exception e)
                        {
                            names.Remove(target);
                            Log.Info("profiler: skipped " + target.DeclaringType.Name + "." + target.Name + ": " + e.Message);
                        }
                    }
                }
            }

            Log.Info("profiler: timing " + patched + " parts of the frame and physics step");
        }

        static bool Worth(MethodInfo callee)
        {
            if(callee == null || callee.DeclaringType == null || callee.IsGenericMethod || callee.DeclaringType.ContainsGenericParameters || callee.DeclaringType.IsGenericType)
                return false;

            string ns = callee.DeclaringType.Namespace ?? "";

            if(!(ns.StartsWith("Sandbox") || ns.StartsWith("VRage") || ns.StartsWith("Havok") || ns.StartsWith("ParallelTasks")))
                return false;

            string n = callee.Name;

            if(n.StartsWith("get_") || n.StartsWith("set_") || n.StartsWith("op_") || n.StartsWith("add_") || n.StartsWith("remove_"))
                return false;

            string t = callee.DeclaringType.Name;

            if(t.Contains("Profiler") || t.Contains("StatsGraph") || t == "MyLog" || t.Contains("SpinLock") || t.Contains("Enumerator") || t == "MyTimeSpan" || t == "MyStringId")
                return false;

            // Called from all over the game, or not worth timing.
            switch(n)
            {
                case "AddForce": case "PlayMusic": case "GetGCMemory": case "OnSessionReady": case "SetGameReady":
                case "AddTimestamp": case "DebugDraw": case "DrawIslands": case "StepVDB": case "ReplayHavokTimers": case "Start":
                    return false;
            }

            return true;
        }

        // The method itself, or for abstract/interface methods every
        // concrete override in the game's assemblies.
        static IEnumerable<MethodInfo> Concrete(MethodInfo callee)
        {
            if(!callee.IsAbstract)
            {
                if(callee.GetMethodBody() != null)
                    yield return callee;

                yield break;
            }

            var ps = callee.GetParameters().Select(p => p.ParameterType).ToArray();
            var baseType = callee.DeclaringType;

            foreach(var asm in new[] { typeof(MySession).Assembly, baseType.Assembly })
            {
                Type[] types;

                try { types = asm.GetTypes(); }
                catch(ReflectionTypeLoadException e) { types = e.Types.Where(x => x != null).ToArray(); }

                foreach(var type in types)
                {
                    if(type.IsAbstract || type.IsInterface || !baseType.IsAssignableFrom(type) || type.ContainsGenericParameters)
                        continue;

                    MethodInfo m = null;

                    try { m = type.GetMethod(callee.Name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, ps, null); }
                    catch(AmbiguousMatchException) { }

                    if(m == null && baseType.IsInterface)
                    {
                        // explicit interface implementation
                        try
                        {
                            var map = type.GetInterfaceMap(baseType);
                            int i = Array.FindIndex(map.InterfaceMethods, x => x.Name == callee.Name && x.GetParameters().Length == ps.Length);
                            if(i >= 0 && map.TargetMethods[i].DeclaringType == type) m = map.TargetMethods[i];
                        }
                        catch(Exception) { }
                    }

                    if(m != null && !m.IsAbstract && m.GetMethodBody() != null)
                        yield return m;
                }
            }
        }

        static void Prefix(out long __state)
        {
            __state = Profiler.Active ? Stopwatch.GetTimestamp() : 0;
        }

        static void Postfix(long __state, MethodBase __originalMethod)
        {
            if(__state == 0)
                return;

            string name;

            if(names.TryGetValue(__originalMethod, out name))
                Profiler.SectionTime(name, Stopwatch.GetTimestamp() - __state);
        }
    }

    // Times each session component's update separately.
    [HarmonyPatch(typeof(MySession), "UpdateComponents")]
    static class ProfilerComponentListPatch
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var baseType = typeof(VRage.Game.Components.MySessionComponentBase);
            int swapped = 0;

            foreach(var ins in code)
            {
                var called = ins.operand as MethodInfo;

                if(ins.opcode == OpCodes.Callvirt && called != null && called.DeclaringType == baseType && called.GetParameters().Length == 0 && called.ReturnType == typeof(void))
                {
                    MethodInfo timed = AccessTools.Method(typeof(Profiler), "Component" + called.Name);

                    if(timed != null)
                    {
                        ins.opcode = OpCodes.Call;
                        ins.operand = timed;
                        swapped++;
                        yield return ins;
                        continue;
                    }
                }

                yield return ins;
            }

            if(swapped == 0)
                Log.Error("profiler: session component loop not found (game update?)");
        }
    }

    // Times each job inside a grid's update. MyCubeGrid.Invoke(ref Update, queue)
    // is inlined by the JIT, so we replace the call to it in Dispatch with:
    //   pop queue; load Update.Callback; Profiler.GridJob(grid, callback)
    [HarmonyPatch]
    static class ProfilerGridJobPatch
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            foreach(string n in new[] { "Dispatch", "DispatchOnce" })
            {
                var m = AccessTools.Method(typeof(MyCubeGrid), n);

                if(m != null)
                    yield return m;
            }
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase original)
        {
            Type updateType = AccessTools.Inner(typeof(MyCubeGrid), "Update");
            FieldInfo callback = updateType != null ? AccessTools.Field(updateType, "Callback") : null;
            MethodInfo job = AccessTools.Method(typeof(Profiler), "GridJob");
            int swapped = 0;

            foreach(var ins in code)
            {
                var called = ins.operand as MethodInfo;

                if(callback != null && ins.opcode == OpCodes.Call && called != null && called.DeclaringType == typeof(MyCubeGrid) && called.Name == "Invoke" && called.GetParameters().Length == 2)
                {
                    var pop = new CodeInstruction(OpCodes.Pop);
                    pop.labels.AddRange(ins.labels);
                    pop.blocks.AddRange(ins.blocks);
                    yield return pop;                                            // queue
                    yield return new CodeInstruction(OpCodes.Ldfld, callback);   // ref Update -> Callback
                    yield return new CodeInstruction(OpCodes.Call, job);         // GridJob(grid, callback)
                    swapped++;
                    continue;
                }

                yield return ins;
            }

            if(swapped == 0 && original.Name == "Dispatch")
                Log.Error("profiler: grid job call not found in MyCubeGrid.Dispatch (game update?)");
        }
    }

    // Contact events: the game's handler that runs when two bodies touch.
    [HarmonyPatch(typeof(MyPhysicsBody), "OnContactPointCallback")]
    static class ProfilerContactPatch
    {
        static void Prefix(out long __state) { __state = Profiler.Active ? Stopwatch.GetTimestamp() : 0; }
        static void Postfix(long __state) { if(__state != 0) Profiler.ContactDone(Stopwatch.GetTimestamp() - __state); }
    }
}
