using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using VRageMath;

namespace Optimizer
{
    // SkipIdleGridMotion
    //
    // After every physics step the game copies each awake body's position
    // into the game world (MyPhysicsBody.OnMotionDynamic). Other objects are
    // skipped when they haven't moved, but grids are always updated, so a
    // standing mech pays for every one of its grids every frame.
    //
    // With this setting, a grid that has moved less than 1 mm and turned less
    // than ~0.1 degree since its last update, and is barely moving, is skipped.
    // It still gets a full update at least every 30 frames, and right away
    // once it moves. Physics itself is unchanged.
    [HarmonyPatch(typeof(MyPhysicsBody), "OnMotionDynamic")]
    static class IdleGridMotionPatch
    {
        class State
        {
            public bool Has;
            public Matrix Applied;
            public int Skipped;
        }

        static readonly ConditionalWeakTable<MyPhysicsBody, State> states = new ConditionalWeakTable<MyPhysicsBody, State>();

        public static long Updated, SkippedTotal;

        static bool Prefix(MyPhysicsBody __instance, out bool __state)
        {
            __state = false;
            var cfg = Plugin.Config;

            if(cfg == null || !cfg.Enabled || !cfg.SkipIdleGridMotion)
                return true;

            var grid = __instance.Entity as MyCubeGrid;
            var rb = __instance.RigidBody;

            if(grid == null || rb == null || grid.Parent != null)
                return true;

            __state = true; // track this body

            State st = states.GetOrCreateValue(__instance);

            if(!st.Has || st.Skipped >= 30)
                return true;

            if(rb.LinearVelocity.LengthSquared() > 1e-4f || rb.AngularVelocity.LengthSquared() > 1e-4f)
                return true;

            Matrix m;
            rb.GetRigidBodyMatrix(out m);

            if((m.Translation - st.Applied.Translation).LengthSquared() > 1e-6f)
                return true;

            if(Vector3.Dot(m.Forward, st.Applied.Forward) < 0.999998f || Vector3.Dot(m.Up, st.Applied.Up) < 0.999998f)
                return true;

            st.Skipped++;
            Interlocked.Increment(ref SkippedTotal);
            __state = false; // skipped: nothing to record
            return false;
        }

        static void Postfix(MyPhysicsBody __instance, bool __state)
        {
            if(!__state)
                return;

            var rb = __instance.RigidBody;

            if(rb == null)
                return;

            State st = states.GetOrCreateValue(__instance);
            rb.GetRigidBodyMatrix(out st.Applied);
            st.Has = true;
            st.Skipped = 0;
            Interlocked.Increment(ref Updated);
        }
    }
}
