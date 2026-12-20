# Optimizer

A [Pulsar](https://github.com/SpaceGT/Pulsar) plugin for Space Engineers that improves sim speed and cuts network traffic for mechs and other builds with many rotors, hinges and pistons.

## What it does

- **Lighter physics solver:** 5 solver iterations and 1 microstep instead of the game's forced 8 and 2.
- **No collisions between parts of the same mech:** grids linked by rotors, hinges or pistons stop colliding with each other.
- **Fewer network updates (host only):**
  - Subgrids on rotors, hinges and pistons send their position half as often.
  - Joint velocities that scripts change every tick are sent at most ~7 times per second.
  - Objects more than 20 m from a player are sent to that player less often.
- **Built-in profiler:** type `/optimizer profile` in chat to see what slows your world down.

In tests on a 90,000-block mech build, sim speed went from 0.55 to about 0.71.

## Install

**From the PluginHub (once approved):** in Pulsar, press **+**, search for **Optimizer**, enable it, click Apply and restart.

**From this folder:**

1. Install Pulsar and start the game with it.
2. Put this `Optimizer` folder somewhere permanent. Pulsar compiles the plugin from it, so keep it.
3. Add `-sources` to the end of Pulsar's shortcut target, start the game, click **Sources**, then **Add developer folder**, and pick this `Optimizer` folder (the one with `Optimizer.xml` in it). If it asks for a file, pick `Optimizer.xml`.
4. Restart the game, open Pulsar's plugin list, press **+**, enable **Optimizer**, click Apply and restart again.
5. Load a world. Chat shows `Optimizer: active: ...` when it works.

## Chat commands

| Command | What it does |
|---|---|
| `/optimizer` | Network numbers (host only) |
| `/optimizer profile` | Measures for 30 s (or `/optimizer profile 60` for 60 s) and saves a report to `%AppData%\SpaceEngineers\Optimizer_profile_*.txt` |

## Settings

`%AppData%\SpaceEngineers\Optimizer.ini` is created on first run with the tested defaults. You don't need to change anything. Restart the game after editing it. To turn the plugin off, set `Enabled=false`.

## Multiplayer

Guests without the plugin can join normally. The network savings run on the host and help everyone. The physics settings only affect the PC that has the plugin, so guests get the smoothest result if they install it too.
