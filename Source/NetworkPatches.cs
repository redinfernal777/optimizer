using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Replication.StateGroups;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;
using VRage.Library;
using VRage.ModAPI;
using VRage.Network;
using VRage.Sync;

namespace Optimizer
{
    // Network savings for rotor/hinge/piston-heavy builds. Host/server only:
    // only the host sends world state to the other players.
    //
    // What the game sends for mechanical builds (checked in the game code):
    //
    //  1. Subgrid positions. Every grid hanging off a rotor, hinge or piston
    //     is its own network object and gets a full position + velocity
    //     snapshot sent to each player every few frames
    //     (MyReplicationServer.ScheduleStateGroupSync). A mech with 20 joints
    //     sends 20 of these per player, all the time it moves.
    //     -> SubgridSendIntervalMultiplier spaces those out.
    //
    //  2. Joint velocity. A script that sets TargetVelocityRPM (rotors, hinges)
    //     or Velocity (pistons) every tick changes a synced value every tick.
    //     Each change is marked "dirty" for every player and re-sent
    //     (MyPropertySyncStateGroup.Notify). Tiny changes are sent too.
    //     -> JointVelocityDeadband / JointVelocityMinIntervalMs skip tiny
    //        changes and cap the rate. The host still uses the exact value
    //        for physics; only what is sent to other players is thinned out,
    //        and the exact final value is always sent shortly after.
    static class NetStats
    {
        public static long SubgridSchedules;
        public static long SubgridDelayed;
        public static long VelocitySent;
        public static long VelocitySkipped;
        public static long VelocityFlushed;

        public static readonly Stopwatch Since = Stopwatch.StartNew();

        public static string TakeSummary()
        {
            double seconds = Math.Max(1.0, Since.Elapsed.TotalSeconds);

            long sched = Interlocked.Exchange(ref SubgridSchedules, 0);
            long delayed = Interlocked.Exchange(ref SubgridDelayed, 0);
            long sent = Interlocked.Exchange(ref VelocitySent, 0);
            long skipped = Interlocked.Exchange(ref VelocitySkipped, 0);
            long flushed = Interlocked.Exchange(ref VelocityFlushed, 0);
            Since.Restart();

            long velTotal = sent + skipped;
            string velPct = velTotal > 0 ? (100.0 * skipped / velTotal).ToString("0") + "%" : "-";

            return "last " + seconds.ToString("0") + " s: " +
                   "subgrid updates " + (sched / seconds).ToString("0") + "/s, " + delayed + " spaced out; " +
                   "joint velocity changes " + (velTotal / seconds).ToString("0") + "/s, " +
                   velPct + " not sent (" + flushed + " caught up later)";
        }
    }

    // Keeps the set of grids that hang off a rotor/hinge/piston (every grid of
    // a mechanical group except its biggest one). Rebuilt every second on the
    // main thread; readers only ever see a finished set.
    static class Subgrids
    {
        static volatile HashSet<long> current = new HashSet<long>();

        static readonly List<IMyCubeGrid> group = new List<IMyCubeGrid>();
        static readonly HashSet<IMyEntity> entities = new HashSet<IMyEntity>();
        static readonly HashSet<long> seen = new HashSet<long>();

        public static int Count { get { return current.Count; } }

        public static bool Contains(long gridId)
        {
            return current.Contains(gridId);
        }

        public static void Clear()
        {
            current = new HashSet<long>();
        }

        public static void Rebuild(OptimizerConfig cfg)
        {
            var next = new HashSet<long>();

            if(MyAPIGateway.Entities == null || MyAPIGateway.GridGroups == null)
            {
                current = next;
                return;
            }

            entities.Clear();
            seen.Clear();
            MyAPIGateway.Entities.GetEntities(entities, e => e is MyCubeGrid);

            foreach(IMyEntity entity in entities)
            {
                var grid = entity as MyCubeGrid;

                if(grid == null || grid.Closed || seen.Contains(grid.EntityId))
                    continue;

                group.Clear();
                MyAPIGateway.GridGroups.GetGroup(grid, GridLinkTypeEnum.Mechanical, group);

                if(group.Count < 2)
                {
                    seen.Add(grid.EntityId);
                    continue;
                }

                IMyCubeGrid root = null;
                int rootBlocks = -1;

                for(int i = 0; i < group.Count; i++)
                {
                    IMyCubeGrid g = group[i];
                    seen.Add(g.EntityId);

                    var mg = g as MyCubeGrid;
                    int blocks = mg != null ? mg.BlocksCount : 0;

                    // A station (static grid) is always the root.
                    if(g.IsStatic)
                        blocks = int.MaxValue;

                    if(blocks > rootBlocks)
                    {
                        root = g;
                        rootBlocks = blocks;
                    }
                }

                for(int i = 0; i < group.Count; i++)
                {
                    IMyCubeGrid g = group[i];

                    if(g == root || g.IsStatic)
                        continue;

                    if(!cfg.IncludeWheels && IsWheel(g))
                        continue;

                    next.Add(g.EntityId);
                }
            }

            current = next;
        }

        static bool IsWheel(IMyCubeGrid grid)
        {
            foreach(var unused in grid.GetFatBlocks<IMyWheel>())
                return true;

            return false;
        }
    }

    // 1. Subgrid position updates.
    //
    // MyReplicationServer.ScheduleStateGroupSync(client, entry, currentTime, ...)
    // puts a state group in a player's send queue at
    //   currentTime + random(1 .. 2 x SendInterval of its distance layer).
    // For subgrid physics groups we stretch that delay by the multiplier.
    // The game's own exceptions stay: the grid a player controls and the
    // player's character are still sent every frame.
    [HarmonyPatch(typeof(MyReplicationServer), "ScheduleStateGroupSync")]
    static class SubgridSchedulePatch
    {
        static FieldInfo dirtyQueueField;   // MyClient.DirtyQueue (MyClient is internal)
        static FieldInfo clientStateField;  // MyClient.State
        static FieldInfo priorityField;     // FastPriorityQueue<T>.Node.Priority (internal)

        // Remembers the send time we set, so that rescheduling an entry that
        // is already queued doesn't stretch it a second time.
        static readonly ConditionalWeakTable<MyStateDataEntry, StrongBox<long>> adjusted =
            new ConditionalWeakTable<MyStateDataEntry, StrongBox<long>>();

        static bool broken;

        static bool Prepare()
        {
            try
            {
                Type clientType = AccessTools.TypeByName("VRage.Network.MyClient");
                dirtyQueueField = AccessTools.Field(clientType, "DirtyQueue");
                clientStateField = AccessTools.Field(clientType, "State");
                priorityField = AccessTools.Field(typeof(MyStateDataEntry).BaseType, "Priority");

                if(dirtyQueueField == null || clientStateField == null || priorityField == null)
                    throw new Exception("MyClient.DirtyQueue/State or queue priority not found");

                return true;
            }
            catch(Exception e)
            {
                Log.Error("subgrid network patch not applied (game update?): " + e.Message);
                return false;
            }
        }

        static void Postfix(object client, MyStateDataEntry groupEntry, long currentTime)
        {
            if(broken)
                return;

            var cfg = Plugin.Config;

            if(cfg == null || !cfg.Enabled || cfg.SubgridSendIntervalMultiplier <= 1.0)
                return;

            try
            {
                var physics = groupEntry.Group as MyEntityPhysicsStateGroupBase;

                if(physics == null)
                    return;

                var grid = physics.Entity as MyCubeGrid;

                if(grid == null || !Subgrids.Contains(grid.EntityId))
                    return;

                Interlocked.Increment(ref NetStats.SubgridSchedules);

                var state = (MyClientStateBase)clientStateField.GetValue(client);

                if(state != null && (groupEntry.Owner == state.ControlledReplicable || groupEntry.Owner == state.CharacterReplicable))
                    return;

                var queue = (FastPriorityQueue<MyStateDataEntry>)dirtyQueueField.GetValue(client);

                if(queue == null || !queue.Contains(groupEntry))
                    return;

                long due = (long)priorityField.GetValue(groupEntry);
                StrongBox<long> mark;

                if(adjusted.TryGetValue(groupEntry, out mark) && mark.Value == due)
                    return; // already stretched, unchanged since

                long delay = due - currentTime;

                if(delay <= 0)
                    return;

                long newDue = currentTime + (long)Math.Round(delay * cfg.SubgridSendIntervalMultiplier);

                if(newDue == due)
                    return;

                queue.UpdatePriority(groupEntry, newDue);

                if(mark == null)
                    adjusted.Add(groupEntry, new StrongBox<long>(newDue));
                else
                    mark.Value = newDue;

                Interlocked.Increment(ref NetStats.SubgridDelayed);
            }
            catch(Exception e)
            {
                broken = true;
                Log.Error("subgrid network patch failed and was turned off: " + e);
            }
        }
    }

    // 2. Joint velocity changes.
    //
    // On the host, MyPropertySyncStateGroup.Notify(sync) runs every time a
    // synced block value changes and marks it to be sent to every player.
    // For rotor/hinge TargetVelocity and piston Velocity we skip that when
    // the change is tiny or too soon after the last one, and send the
    // latest value a little later instead.
    [HarmonyPatch(typeof(MyPropertySyncStateGroup), "Notify")]
    static class JointVelocityPatch
    {
        class Joint
        {
            public bool IsJoint;
            public MyPropertySyncStateGroup Group;
            public Sync<float, SyncDirection.BothWays> Sync;
            public bool HasSent;
            public float LastSent;
            public long LastSentMs;
            public bool Pending;
        }

        static readonly ConditionalWeakTable<SyncBase, Joint> joints = new ConditionalWeakTable<SyncBase, Joint>();
        static readonly List<Joint> pending = new List<Joint>();
        static readonly Stopwatch clock = Stopwatch.StartNew();

        static Type terminalReplicableType;
        static MethodInfo getBlock;
        static MethodInfo notify;

        [ThreadStatic]
        static bool flushing;

        static bool broken;

        static bool Prepare()
        {
            try
            {
                terminalReplicableType = AccessTools.TypeByName("Sandbox.Game.Replication.MyTerminalReplicable");
                getBlock = AccessTools.PropertyGetter(terminalReplicableType, "Block");
                notify = AccessTools.Method(typeof(MyPropertySyncStateGroup), "Notify");

                if(terminalReplicableType == null || getBlock == null || notify == null)
                    throw new Exception("MyTerminalReplicable.Block or Notify not found");

                return true;
            }
            catch(Exception e)
            {
                Log.Error("joint velocity network patch not applied (game update?): " + e.Message);
                return false;
            }
        }

        static bool Prefix(MyPropertySyncStateGroup __instance, SyncBase sync)
        {
            if(flushing || broken || sync == null)
                return true;

            var cfg = Plugin.Config;

            if(cfg == null || !cfg.Enabled || cfg.JointVelocityMinIntervalMs <= 0 && cfg.JointVelocityDeadband <= 0)
                return true;

            // Only the host thins out what it sends. Clients and single player run normally.
            if(MyMultiplayer.Static == null || !Sandbox.Game.Multiplayer.Sync.IsServer)
                return true;

            try
            {
                Joint joint = joints.GetValue(sync, s => Identify(__instance, s));

                if(!joint.IsJoint)
                    return true;

                float value = joint.Sync.Value;
                long now = clock.ElapsedMilliseconds;

                bool send;

                if(!joint.HasSent)
                    send = true;
                else if((value == 0f) != (joint.LastSent == 0f))
                    send = true; // starting or stopping: always send right away
                else if(Math.Abs(value - joint.LastSent) <= cfg.JointVelocityDeadband)
                    send = false;
                else
                    send = now - joint.LastSentMs >= cfg.JointVelocityMinIntervalMs;

                if(send)
                {
                    joint.HasSent = true;
                    joint.LastSent = value;
                    joint.LastSentMs = now;
                    joint.Pending = false;
                    Interlocked.Increment(ref NetStats.VelocitySent);
                    return true;
                }

                Interlocked.Increment(ref NetStats.VelocitySkipped);

                if(!joint.Pending)
                {
                    joint.Pending = true;

                    lock(pending)
                        pending.Add(joint);
                }

                return false;
            }
            catch(Exception e)
            {
                broken = true;
                Log.Error("joint velocity network patch failed and was turned off: " + e);
                return true;
            }
        }

        static Joint Identify(MyPropertySyncStateGroup group, SyncBase sync)
        {
            var joint = new Joint();
            object owner = group.Owner;

            if(owner == null || owner.GetType() != terminalReplicableType)
                return joint;

            object block = getBlock.Invoke(owner, null);
            Sync<float, SyncDirection.BothWays> velocity = null;

            var stator = block as MyMotorStator; // rotors, advanced rotors and hinges

            if(stator != null)
                velocity = stator.TargetVelocity;

            var piston = block as MyPistonBase;

            if(piston != null)
                velocity = piston.Velocity;

            if(velocity != null && ReferenceEquals(velocity, sync))
            {
                joint.IsJoint = true;
                joint.Group = group;
                joint.Sync = velocity;
            }

            return joint;
        }

        // Main thread, every frame. Sends the latest value of joints whose
        // changes were held back, once they are due.
        public static void Flush(OptimizerConfig cfg)
        {
            if(broken)
                return;

            lock(pending)
            {
                if(pending.Count == 0)
                    return;
            }

            long now = clock.ElapsedMilliseconds;
            long settle = Math.Max(cfg.JointVelocitySettleMs, cfg.JointVelocityMinIntervalMs);

            lock(pending)
            {
                for(int i = pending.Count - 1; i >= 0; i--)
                {
                    Joint joint = pending[i];

                    if(!joint.Pending)
                    {
                        pending.RemoveAt(i);
                        continue;
                    }

                    float value = joint.Sync.Value;
                    bool bigChange = Math.Abs(value - joint.LastSent) > cfg.JointVelocityDeadband;
                    long waited = now - joint.LastSentMs;

                    if(bigChange ? waited < cfg.JointVelocityMinIntervalMs : waited < settle)
                        continue;

                    joint.Pending = false;
                    joint.LastSent = value;
                    joint.LastSentMs = now;
                    pending.RemoveAt(i);

                    try
                    {
                        flushing = true;
                        notify.Invoke(joint.Group, new object[] { joint.Sync });
                        Interlocked.Increment(ref NetStats.VelocityFlushed);
                    }
                    catch(Exception e)
                    {
                        Log.Error("could not send held-back joint velocity: " + e.Message);
                    }
                    finally
                    {
                        flushing = false;
                    }
                }
            }
        }

        public static void Clear()
        {
            lock(pending)
                pending.Clear();
        }
    }
}
