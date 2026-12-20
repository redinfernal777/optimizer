using System;
using System.Collections.Generic;
using HarmonyLib;
using Havok;
using Sandbox.Engine.Physics;
using VRage.Network;

namespace Optimizer
{
    // Sandbox.Engine.Physics.MyPhysics.CreateWorldCInfo (private static) builds
    // the settings for every Havok physics world (one per physics cluster).
    // The game sets SolverIterations = max(world setting, 8) and
    // SolverMicrosteps = 2. We override those after it runs.
    [HarmonyPatch(typeof(MyPhysics), "CreateWorldCInfo")]
    static class SolverPatch
    {
        public static int WorldsPatched;

        static void Postfix(ref HkWorld.CInfo __result)
        {
            var cfg = Plugin.Config;

            if(cfg == null || !cfg.Enabled)
                return;

            int oldIterations = __result.SolverIterations;
            int oldMicrosteps = __result.SolverMicrosteps;

            if(cfg.SolverIterations > 0)
                __result.SolverIterations = cfg.SolverIterations;

            if(cfg.SolverMicrosteps > 0)
                __result.SolverMicrosteps = cfg.SolverMicrosteps;

            WorldsPatched++;

            if(WorldsPatched <= 3)
            {
                Log.Info("physics world solver " + oldIterations + "x" + oldMicrosteps +
                         " -> " + __result.SolverIterations + "x" + __result.SolverMicrosteps);
            }
        }
    }

    // VRage.Network.MyLayers.SetSyncDistance rebuilds the distance layers that
    // decide how often each object is sent to each player:
    //   20 m: every 4 frames, 80 m: 8, 320 m: 16, 1280 m: 32 ... up to sync distance.
    // We stretch every layer past the first (20 m) by FarSendIntervalMultiplier.
    // Only the server (the host) sends state, so this matters on the host.
    [HarmonyPatch(typeof(MyLayers), nameof(MyLayers.SetSyncDistance))]
    static class SyncLayersPatch
    {
        static void Postfix()
        {
            var cfg = Plugin.Config;

            if(cfg == null || !cfg.Enabled || cfg.FarSendIntervalMultiplier <= 1.0)
                return;

            List<MyLayers.UpdateLayerDesc> layers = MyLayers.UpdateLayerDescriptors;
            var summary = new System.Text.StringBuilder();

            for(int i = 0; i < layers.Count; i++)
            {
                MyLayers.UpdateLayerDesc layer = layers[i];

                if(i > 0)
                {
                    layer.SendInterval = Math.Max(
                        1,
                        (int)Math.Round(layer.SendInterval * cfg.FarSendIntervalMultiplier));

                    layers[i] = layer;
                }

                summary.Append(layer.Radius).Append("m:").Append(layer.SendInterval).Append(' ');
            }

            Log.Info("network layers (radius:frames) " + summary);
        }
    }
}
