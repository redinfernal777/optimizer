using System.Threading;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.GameSystems;
using VRageMath;

namespace Optimizer
{
    // GyroSleepDeadband (rad/s, 0 = off)
    //
    // The game never lets a grid sleep while its gyros are in override with
    // any non-zero target rotation, and the gyros push the grid (which wakes
    // it) every frame in override. A script that keeps making tiny levelling
    // corrections therefore keeps a whole mech awake forever, and every grid
    // linked to it with it.
    //
    // With a deadband, a target rotation smaller than the deadband counts as
    // "no rotation" for these two rules only:
    //  - the grid is allowed to sleep, and
    //  - while it is asleep and barely turning, the gyros don't push it.
    // A bigger target, or anything else touching or moving the mech, wakes it
    // and the gyros work exactly as before.
    [HarmonyPatch(typeof(MyGridGyroSystem), "UpdateAutomaticDeactivation")]
    static class GyroSleepDeactivationPatch
    {
        static bool Prefix(Vector3 ___m_overrideTargetVelocity, VRage.Game.Components.MyPhysicsComponentBase ___m_gridPhysics)
        {
            var cfg = Plugin.Config;

            if(cfg == null || !cfg.Enabled || cfg.GyroSleepDeadband <= 0)
                return true;

            if(Vector3.IsZero(___m_overrideTargetVelocity) || ___m_overrideTargetVelocity.LengthSquared() > cfg.GyroSleepDeadband * cfg.GyroSleepDeadband)
                return true; // the game's own rule

            var physics = ___m_gridPhysics;

            if(physics == null || physics.RigidBody == null || physics.RigidBody.IsFixed)
                return true;

            physics.RigidBody.EnableDeactivation = true;
            return false;
        }
    }

    [HarmonyPatch(typeof(MyGridGyroSystem), "UpdateGyros")]
    static class GyroSleepUpdatePatch
    {
        public static long Held;

        static bool Prefix(Vector3 ___m_overrideTargetVelocity, VRage.Game.Components.MyPhysicsComponentBase ___m_gridPhysics)
        {
            var cfg = Plugin.Config;

            if(cfg == null || !cfg.Enabled || cfg.GyroSleepDeadband <= 0)
                return true;

            float dead = (float)cfg.GyroSleepDeadband;

            if(Vector3.IsZero(___m_overrideTargetVelocity) || ___m_overrideTargetVelocity.LengthSquared() > dead * dead)
                return true;

            var physics = ___m_gridPhysics;

            // Only hold back while the grid is asleep and barely turning;
            // awake grids get their normal gyro update.
            if(physics == null || physics.RigidBody == null || physics.IsActive)
                return true;

            if(physics.AngularVelocity.LengthSquared() > dead * dead)
                return true;

            Interlocked.Increment(ref Held);
            return false;
        }
    }
}
