using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Havok;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;
using VRage.ModAPI;

namespace Optimizer
{
    // Every grid normally gets its own Havok "system group". Bodies that
    // share a system group (with the sub-ids the game uses) never collide.
    // We give all grids of one mech the group of its biggest grid, the same
    // trick the game uses for docked connectors and piston parts.
    //
    // Runs every 2 seconds, on whichever machine has the plugin.
    class SelfCollision
    {
        const int IntervalFrames = 120;

        // Protected setter; the grid override also notifies pistons etc.
        static readonly MethodInfo SetSystemId =
            AccessTools.PropertySetter(typeof(MyPhysicsBody), "HavokCollisionSystemID");

        // Grids we moved into a shared group -> the group id we gave them.
        readonly Dictionary<long, int> changed = new Dictionary<long, int>();

        readonly HashSet<IMyEntity> entities = new HashSet<IMyEntity>();
        readonly HashSet<long> seen = new HashSet<long>();
        readonly HashSet<long> sharedNow = new HashSet<long>();
        readonly HashSet<int> usedIds = new HashSet<int>();
        readonly List<IMyCubeGrid> group = new List<IMyCubeGrid>();
        readonly List<long> toFree = new List<long>();

        int frame;
        bool warnedSetter;

        public void Update()
        {
            var session = MySession.Static;

            if(session == null || !session.Ready || MyAPIGateway.Entities == null || MyAPIGateway.GridGroups == null)
            {
                // World unloaded: nothing to restore, ids die with the world.
                changed.Clear();
                return;
            }

            if(++frame % IntervalFrames != 0)
                return;

            var cfg = Plugin.Config;

            if(cfg == null || !cfg.Enabled || !cfg.NoMechSelfCollision)
            {
                if(changed.Count > 0)
                    RestoreAll();

                return;
            }

            if(SetSystemId == null)
            {
                if(!warnedSetter)
                {
                    Log.Error("HavokCollisionSystemID setter not found (game update?). Self-collision feature inactive.");
                    warnedSetter = true;
                }

                return;
            }

            Pass(cfg);
        }

        void Pass(OptimizerConfig cfg)
        {
            entities.Clear();
            seen.Clear();
            sharedNow.Clear();
            usedIds.Clear();

            MyAPIGateway.Entities.GetEntities(entities, e => e is MyCubeGrid);

            foreach(IMyEntity entity in entities)
            {
                var grid = entity as MyCubeGrid;

                if(!Usable(grid) || seen.Contains(grid.EntityId))
                    continue;

                group.Clear();
                MyAPIGateway.GridGroups.GetGroup(grid, GridLinkTypeEnum.Mechanical, group);

                if(group.Count == 0)
                    group.Add(grid);

                for(int i = 0; i < group.Count; i++)
                    seen.Add(group[i].EntityId);

                if(!IsMech(group, cfg))
                    continue;

                MyCubeGrid root = null;

                for(int i = 0; i < group.Count; i++)
                {
                    var g = group[i] as MyCubeGrid;

                    if(Usable(g) && (root == null || g.BlocksCount > root.BlocksCount))
                        root = g;
                }

                if(root == null)
                    continue;

                int id = root.Physics.HavokCollisionSystemID;

                // Two mechs must never end up sharing one group (e.g. after a
                // mech splits in two). Give the root a fresh group if taken.
                if(usedIds.Contains(id))
                {
                    if(!GiveOwnGroup(root))
                        continue;

                    id = root.Physics.HavokCollisionSystemID;
                }

                usedIds.Add(id);

                for(int i = 0; i < group.Count; i++)
                {
                    var g = group[i] as MyCubeGrid;

                    if(!Usable(g) || g == root)
                        continue;

                    if(g.Physics.HavokCollisionSystemID != id)
                        Assign(g, id);

                    changed[g.EntityId] = id;
                    sharedNow.Add(g.EntityId);
                }
            }

            // Grids that left their mech (detached, mech no longer qualifies):
            // give them their own group back so they collide normally again.
            toFree.Clear();

            foreach(var pair in changed)
            {
                if(!sharedNow.Contains(pair.Key))
                    toFree.Add(pair.Key);
            }

            foreach(long gridId in toFree)
            {
                var g = MyAPIGateway.Entities.GetEntityById(gridId) as MyCubeGrid;

                if(Usable(g) && g.Physics.HavokCollisionSystemID == changed[gridId])
                    GiveOwnGroup(g);

                changed.Remove(gridId);
            }
        }

        bool IsMech(List<IMyCubeGrid> grids, OptimizerConfig cfg)
        {
            if(grids.Count < cfg.MinMechGrids)
                return false;

            // Wheels use their own collision setup; leave vehicles alone
            // unless SelfCollisionOnWheeledBuilds is on.
            if(cfg.SelfCollisionOnWheeledBuilds)
                return true;

            for(int i = 0; i < grids.Count; i++)
            {
                foreach(var unused in grids[i].GetFatBlocks<IMyMotorSuspension>())
                    return false;
            }

            return true;
        }

        public void RestoreAll()
        {
            foreach(var pair in changed)
            {
                if(MyAPIGateway.Entities == null)
                    break;

                var g = MyAPIGateway.Entities.GetEntityById(pair.Key) as MyCubeGrid;

                if(Usable(g) && g.Physics.HavokCollisionSystemID == pair.Value)
                    GiveOwnGroup(g);
            }

            changed.Clear();
        }

        static bool Usable(MyCubeGrid grid)
        {
            return grid != null && !grid.Closed && !grid.MarkedForClose &&
                   grid.Physics != null && grid.Physics.RigidBody != null;
        }

        static void Assign(MyCubeGrid grid, int id)
        {
            SetSystemId.Invoke(grid.Physics, new object[] { id });

            if(grid.Physics.HavokWorld != null && grid.Physics.IsInWorld)
                MyPhysics.RefreshCollisionFilter(grid.Physics);
        }

        static bool GiveOwnGroup(MyCubeGrid grid)
        {
            HkWorld world = grid.Physics.HavokWorld;

            if(world == null)
                return false;

            HkGroupFilter filter = world.GetCollisionFilter();
            Assign(grid, filter.GetNewSystemGroup());
            return true;
        }
    }
}
