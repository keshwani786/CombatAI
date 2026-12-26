# BattleBoard — CombatAI whiteboard simulator

A standalone top-down whiteboard that shares CombatAI's group coordination,
formation detection, commitment rules, nearby-body maps and footwork controller.
It uses a flat board and approximate 2D motion, not Bannerlord terrain or
engine physics. A headless exchange model simulates ready, hold, release, block,
and recovery without Bannerlord's engine, weapon animations, or damage.
Built for fast iteration on group-fight spatial behavior.

## Run

- Windowed: double-click `run.bat` (or `run.bat <perSide> <line|offset|scatter|uneven>`). It checks for source changes and builds before launching (`dotnet run` alone uses the wrong runtime here; see below).
- Headless smoke: `dotnet run -c Debug -- --headless <seconds> <perSide> [killEvery]`
  e.g. `--headless 60 8 3` = 8v8, 60s, a kill every 3s after contact.
- Combat checks: `run.bat --check-exchange` runs the scripted stage and guard checks.
- Footwork checks: `run.bat --check-footwork` checks the shared controller and normal sim ticks.

**ARM64 gotcha:** this PC is ARM64 Windows. raylib (the renderer) ships only
x64 native DLLs, so the app must run on the x64 .NET runtime:
`"C:\Program Files\dotnet\x64\dotnet.exe" bin\Debug\net10.0\BattleBoard.dll`
(run.bat does this for you). The plain `dotnet` on PATH is ARM64 and crashes
with DllNotFound/BadImageFormat.

## What you see

- Green = team 1, red-orange = team 2. Agents are circles with a long black
  nose tick = look direction (the facing control system, live).
- Thin colored lines join each fighter to its committed target (the real
  target system: suggestion->commit arbitration, coverage, relief rules).
- Short blue whisker = current velocity. Gold ring = selected. Purple ring = you.
- Select a fighter to see its fixed half-meter grid: gold is its own square,
  green are sampled friends, orange are sampled hostiles. The long blue line
  is movement heading, separate from the fighter's look arrow. Squares are
  map addresses, not movement slots; travel stays continuous.
- The awareness map reaches 6 m. When a closing flank makes the fighter leave
  the line, magenta shows the planned look and the gold dot marks the exit.
  An idle distant enemy does not trigger an escape.
- Combat dots leave team colors intact: amber = ready/hold, magenta = release,
  blue = block, gray = recovery. A short release or block trail stays visible
  after the action without changing its timing.
- The board is flat and empty by default. Optional grey walls are a legacy
  sim feature, not a model of the mod's terrain probes.
- HUD: pass/commit counts, flips, player focus, and movement/combat stages for the selected fighter.
- Before contact, the selected fighter shows its group's stage and intended
  enemy group. Individual target lines appear only as fighters get close.
- `G` shows group circles; `C` toggles gold contact lines. Colored formation
  lines connect detected effective groups independently of those toggles.

## Controls

- Click an agent: select it (shows its committed target, movement phase,
  frontline frame state in the HUD)
- K or the KILL button: remove the selected agent (simulates a kill)
- P: toggle player mode — you control one green fighter (WASD move, mouse aim;
  your look direction feeds the real PlayerFocus inference, so teammates treat
  your focus as coverage). Default is all-AI mode.
- F: line slots on/off. L: cycle layouts (line, offset, scatter, uneven).
- Space: pause. Period (`.`): step one frame while paused. R: reset.
  O: toggle obstacles. `+`/`-`: speed (defaults to real-time `1x`).
- 1/2/5/8/0: reset to 1v1, 2v2, 5v5, 8v8, 20v20.

## Fighting line

Slot crosses show where the line wants each fighter (research/39): grey in
line, red push, amber giving ground, purple turning to a threat at the back,
blue regrouping. The headless run prints a `FORMATION` line: abreast, exposed
back, shoving, inside a fighting pair, in reach.

## Logs

Every session (windowed or headless) writes `logs/battleboard_<timestamp>.log`
under `bin/Debug/net10.0/`: `[PICK]` target decisions with the production rule
that fired, `[SNAP]` full position/facing/phase snapshots every 5s, `[SWING]`
and `[BLOCK]` simulated releases and guards, `[KILL]` removals, `[METRIC]`
cohesion numbers. `[TEMP-STATS]` counts published temporary switches and how
many produced an in-range unguarded release (a proxy for an in-game hit).

## What it reuses

`ManagedSuggestCommit.cs`, `ManagedChargeTargetPlanner.cs`,
`ManagedGroupTactics.cs`, `ManagedGroupCoordination.cs`, `ManagedBattleLine.cs`
and `FootMovement.cs` are linked from the mod. Candidate construction mirrors `ManagedChargeTargeting.BuildSnapshot` (grades,
lead/projected distance, crossing pairs, pressured-ally, lone, flank).
Movement is a 2D port of `NativeMarchGoal` (same gates, blend weights,
cohesion constants, FightGoal/Advance/Rejoin frame logic). Facing is the same
`CombatFacing` blend with a finite turn rate. Exchange uses the shared guard
visibility/range checks, threat attention, and a pause to reposition between
attacks. Ready, hold, and feint can move and keep free facing; only final aim
and release plant the feet. A feint is a single timed fake on the board, not
a Bannerlord weapon-direction change. Timers approximate animation stages;
the board does not model hit physics, weapon directions, or the full duel FSM.

Both runtimes use the same short-step policy: press during a recovery or
retreat, give ground against a close visible windup, and use the outside
angle only at a free end of the line. No step rewrites a target or replaces
the normal movement/terrain checks.

`formation-repair` is a short step toward an effective group during a lull.
It requires the current opponent to stay in reach and in front of both the
fighter's view and the formation's heading. If rejoining would expose the
fighter's back, it keeps fighting off-line.
