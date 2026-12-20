using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;
using VRage.ModAPI;

namespace Optimizer
{
    // Part of the profiler: finds what keeps grids moving (and so awake).
    //  - every 10 frames, samples the speed of every grid with physics
    //  - counts every push (MyPhysicsBody.AddForce) per grid, and for 1 in
    //    16 pushes records which game code made it
    static class MotionProfiler
    {
        class GridMotion
        {
            public string Name;
            public int Blocks;
            public int Samples, Moving;
            public double SumLin, SumAng;
            public float MaxLin, MaxAng;
            public long Pushes;
        }

        static readonly ConcurrentDictionary<long, GridMotion> grids = new ConcurrentDictionary<long, GridMotion>();
        static readonly ConcurrentDictionary<string, long[]> pushers = new ConcurrentDictionary<string, long[]>();
        static readonly HashSet<IMyEntity> entities = new HashSet<IMyEntity>();
        static long pushCounter;

        public static void Reset()
        {
            grids.Clear();
            pushers.Clear();
        }

        public static void Sample(int frame)
        {
            if(frame % 10 != 0 || MyAPIGateway.Entities == null)
                return;

            entities.Clear();
            MyAPIGateway.Entities.GetEntities(entities, e => e is MyCubeGrid);

            foreach(var e in entities)
            {
                var g = (MyCubeGrid)e;
                var ph = g.Physics;

                if(g.Closed || ph == null || ph.RigidBody == null || ph.IsStatic)
                    continue;

                var gm = grids.GetOrAdd(g.EntityId, k => new GridMotion());
                gm.Name = g.DisplayName;
                gm.Blocks = g.BlocksCount;

                float lin = ph.LinearVelocity.Length();
                float ang = ph.AngularVelocity.Length();

                gm.Samples++;
                gm.SumLin += lin;
                gm.SumAng += ang;
                gm.MaxLin = Math.Max(gm.MaxLin, lin);
                gm.MaxAng = Math.Max(gm.MaxAng, ang);

                // Havok's own idea of "still": about 1 cm/s and 0.01 rad/s
                if(lin > 0.01f || ang > 0.01f)
                    gm.Moving++;
            }
        }

        public static void RecordPush(MyPhysicsBody body)
        {
            var grid = body.Entity as MyCubeGrid;

            if(grid != null)
            {
                var gm = grids.GetOrAdd(grid.EntityId, k => new GridMotion { Name = grid.DisplayName, Blocks = grid.BlocksCount });
                Interlocked.Increment(ref gm.Pushes);
            }

            if(Interlocked.Increment(ref pushCounter) % 16 != 0)
                return;

            string who = Caller();
            var acc = pushers.GetOrAdd(who, k => new long[1]);
            Interlocked.Add(ref acc[0], 16);
        }

        static string Caller()
        {
            var trace = new StackTrace(2, false);

            for(int i = 0; i < trace.FrameCount && i < 8; i++)
            {
                MethodBase m = trace.GetFrame(i).GetMethod();

                if(m == null || m.DeclaringType == null)
                    continue;

                Type t = m.DeclaringType;

                if(t == typeof(MyPhysicsBody) || t.Namespace == "Optimizer" || t.Namespace == "HarmonyLib" || m.Name.Contains("AddForce"))
                    continue;

                while(t.IsNested && t.Name.StartsWith("<") && t.DeclaringType != null)
                    t = t.DeclaringType;

                return t.Name + "." + m.Name;
            }

            return "?";
        }

        public static void Append(StringBuilder sb, double frames)
        {
            var list = grids.Values.Where(g => g.Samples > 0).ToList();

            sb.AppendLine("== Motion: which grids keep moving (and so stay awake) ==");

            if(list.Count == 0)
            {
                sb.AppendLine("  no data");
                sb.AppendLine();
                return;
            }

            int moving = list.Count(g => g.Moving * 2 > g.Samples);
            sb.AppendLine("  " + moving + " of " + list.Count + " grids were moving more than half the time (faster than 1 cm/s or 0.01 rad/s).");
            sb.AppendLine("  Grids that keep moving can't sleep. Fastest first (average / max):");

            foreach(var g in list.OrderByDescending(g => g.SumAng / g.Samples * 5 + g.SumLin / g.Samples).Take(20))
            {
                sb.AppendLine("  " + (g.SumLin / g.Samples).ToString("0.000").PadLeft(7) + " m/s (max " + g.MaxLin.ToString("0.00") + ")  " +
                              (g.SumAng / g.Samples).ToString("0.000").PadLeft(7) + " rad/s (max " + g.MaxAng.ToString("0.00") + ")  moving " +
                              (100 * g.Moving / g.Samples).ToString().PadLeft(3) + "%  pushes " + (g.Pushes / frames).ToString("0.#").PadLeft(5) + "/frame  " +
                              g.Name + " (" + g.Blocks + " blocks)");
            }

            sb.AppendLine();
            sb.AppendLine("== What pushes grids (game code calling AddForce, estimated from 1 in 16 pushes) ==");

            long total = grids.Values.Sum(g => g.Pushes);
            sb.AppendLine("  " + (total / frames).ToString("0.#") + " pushes per frame in total");

            foreach(var kv in pushers.OrderByDescending(k => k.Value[0]).Take(12))
                sb.AppendLine("  " + (kv.Value[0] / frames).ToString("0.#").PadLeft(7) + " /frame  " + kv.Key);

            sb.AppendLine();
        }
    }

    [HarmonyPatch(typeof(MyPhysicsBody), "AddForce")]
    static class MotionPushPatch
    {
        static void Prefix(MyPhysicsBody __instance)
        {
            if(Profiler.Active)
                MotionProfiler.RecordPush(__instance);
        }
    }
}
