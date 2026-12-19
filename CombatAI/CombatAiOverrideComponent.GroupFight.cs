using System;
using System.Collections.Generic;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace CombatAI
{
    // Stage-2 free-target group fight: per-agent flag fn. Threats = up to 3
    // close enemies scored by intent/proximity/facing; defense reads the
    // GroupEngagement registry instantly (never the native target slot);
    // attacks go through the duel FSM with the StartDuelAttack gate.
    public partial class CombatAiOverrideComponent
    {
        private readonly List<Agent> _gfThreats = new List<Agent>(4);
        private readonly List<float> _gfThreatW = new List<float>(4);
        private readonly List<GroupEngagement.Intent> _gfIncoming = new List<GroupEngagement.Intent>(4);
        private float _gfThreatAt = -99f, _gfMemberAt = -99f;
        private int _gthreatLogCount, _gviewLogCount, _gfightLogCount;
        private float _gthreatLastAt = -99f, _gviewLastAt = -99f, _gfightLastAt = -99f;
        private const int MaxGthreatLogs = 400, MaxGviewLogs = 100, MaxGfightLogs = 60;
        private bool _gfReturning, _gfHomeSet;
        private Vec2 _gfHome;
        private Agent _gfPair;                       // pair fight: the ACTIVE target (anchor unless switched)
        private float _gfInViewSum;
        private int _gfInViewN;

        // Group-fight phase flag shared by both stage-2 paths: the pair
        // fight's defense reads the ATTACKER's combat lock ("target info is
        // enough", no engagement registry); the free-fallback keeps the
        // claim check as the OR inside FindSparThreat's group branch.
        private bool GroupLockDefense => CombatAiState.GroupFightMode && CombatAiState.GroupFree
            && GroupLineup.Phase == GroupLineup.Ph.Fight;

        // Group fighter = the SPAR RIG stack with N threats: shared duel FSM
        // for attack/defense (spar side-threat finder + frontal/side rolls),
        // SparRigPlanner for movement (top-2 threats), the same clearance /
        // stuck / escape layer, and the lineup slot as a leash on the goal.
        private Agent.MovementControlFlag ComputeGroupFreeFightFlag(float dt)
        {
            _brainClock += dt;
            _nmReturningToLine = false;
            Mission m = Agent.Mission;
            if (m == null) return Agent.MovementControlFlag.None;
            // Steered pair fight (user spec): permanent counterpart lock +
            // native-steer facing. The free registry path below stays as the
            // fail-closed fallback for when the steer hook can't arm.
            // The pair drive IS the group FSM (GfTargetTick -> _gfPair ->
            // ComputeDuelFlag). It used to require the native-steer session,
            // whose flag is set in DrivePerFrameCore AFTER the DriveTargetHookTest
            // early-return - so under managed targeting it never became true and
            // the whole FSM layer stayed dead. The managed scope routes here too.
            if (_steerGroup || ManagedChargeTargeting.ManagedScope(Agent.Mission))
                return ComputeGroupPairFlag(dt, m);
            GroupEngagement.Housekeep(m, _brainClock);
            GroupEngagement.IncomingOn(m, Agent.Index, _brainClock, _gfIncoming);
            if (_brainClock - _gfThreatAt >= 0.2f)
            {
                _gfThreatAt = _brainClock;
                UpdateThreats(m);
            }

            // Spar-rig mode flags (the caller set _useAssignedThreats=true for
            // the legacy brain -- override: defense goes through FindSparThreat).
            _rigDriving = true;
            _sparThreats = true;
            _useAssignedThreats = false;
            _groupDefender = true;
            _pureReactiveDefense = false;
            _legPinOwned = false;
            GroupTrackReleaseEdges(m);
            int liveIncoming = _gfIncoming.Count;
            _multiEnemy = _gfThreats.Count > 1 || liveIncoming > 1;
            _feintRateScale = liveIncoming > 1 ? 0.5f : 1f;

            // ---------- home slot / leash ----------
            Vec2 pos = Agent.Position.AsVec2;
            Vec2 home = _gfHomeSet ? _gfHome : pos;
            if (GroupLineup.GoalOf(Agent.Index, out Vec2 hg))
            {
                Vec2 fd = GroupLineup.FacingDir(Agent.Index);
                float shift = MathF.Max(0f, (CombatAiState.GroupGapMeters - CombatAiState.GroupFightGapMeters) * 0.5f);
                home = fd.LengthSquared > 0.0001f ? hg + FlatUnit(fd) * shift : hg;
                _gfHome = home; _gfHomeSet = true;
            }
            else if (!_gfHomeSet) { _gfHome = pos; _gfHomeSet = true; home = pos; }
            float leash = CombatAiState.GroupLeashMeters;
            float dHome = (pos - home).Length;
            if (dHome > leash) _gfReturning = true;
            else if (dHome < 0.35f) _gfReturning = false;

            // ---------- planner (top-2 threats) ----------
            _rigEnemies.Clear();
            for (int i = 0; i < _gfThreats.Count && _rigEnemies.Count < 2; i++)
            {
                Agent t = _gfThreats[i];
                if (!CombatLive(t)) continue;
                bool inc = GroupAimedAtMe(t) || RigIncoming(t, out bool _);
                _rigEnemies.Add((t.Index, t.Position.AsVec2, false, inc));
            }
            Vec2 face2 = Agent.GetMovementDirection();
            if (face2.LengthSquared < 0.0001f) face2 = Agent.Frame.rotation.f.AsVec2;
            _rigPlan = SparRigPlanner.Compute(pos, face2, _rigEnemies, MeleeReach(), _brainClock,
                ref _rigState, _rigRanked, out _rigRankedCount);
            Agent primary = null;
            for (int i = 0; i < _gfThreats.Count; i++)
                if (_gfThreats[i].Index == _rigPlan.PrimaryKey && CombatLive(_gfThreats[i]))
                { primary = _gfThreats[i]; break; }
            _rigPrimary = primary;

            // ---------- attack target (any threat in reach, 90deg cone, lane clear) ----------
            if (_duelState != DuelState.Approach && CombatLive(_forcedDuelTarget))
            { }   // mid-chain: keep the committed target so the FSM can finish
            else
                _forcedDuelTarget = _gfReturning ? null : PickAttackTarget();
            if (_forcedDuelTarget == null && _duelState == DuelState.Approach)
                EnsureTargetAgent(null);   // nothing to swing at: drop any stale lock

            // ---------- surroundings (clearance ring, wall veto, stuck, escape) ----------
            GroupSurroundings(primary);

            // ---------- line hold on top of the rig goal ----------
            if (_gfReturning)
            {
                Vec2 back = home - pos;
                _rigGoal = back.LengthSquared > 0.0001f
                    ? FlatUnit(back) * MathF.Min(1f, back.Length / 1.0f) : Vec2.Zero;
            }
            else if (_gfThreats.Count == 0)
                _rigGoal = dHome > 0.35f ? FlatUnit(home - pos) * MathF.Min(1f, dHome) : Vec2.Zero;
            else if (_rigGoal.LengthSquared > 0.0001f)
            {
                Vec2 next = pos + _rigGoal * 0.5f;
                if ((next - home).Length > leash && (next - home).Length > dHome)
                    _rigGoal = Vec2.Zero;
            }

            GThreatLog(m);
            GViewSample(m);
            GFightLog(m);
            GRigLog(dHome);

            Agent.MovementControlFlag fsm = _forcedDuelTarget != null
                ? ComputeDuelFlag(dt, advanceClock: false)
                : Agent.MovementControlFlag.None;
            if (_dodgeTime > 0f)
                return fsm;
            return fsm & ~Agent.MovementControlFlag.MoveMask;   // all locomotion is input-channel (_rigGoal)
        }

        // =====================================================================
        // PAIR FIGHT (user spec, steer path): distributed target + threat
        // free-look. Each agent keeps ONE combat lock -- the ACTIVE target:
        // its GroupTargeting anchor (order-preserving counterpart across
        // the enemy line) unless a closer enemy earns a switch or the local
        // leash pulls it back; it may return to the anchor after a hit.
        // Facing comes from the native steer channel aimed at _duelTarget
        // (the registration block in DrivePerFrameCore) -- face-the-lock
        // while attacking, else the median bearing of the close-threat set
        // (GroupComputeLook -> _gfLookDir). Attack/block go through the
        // standard duel FSM with the steer side-match + live side re-eval
        // the spar defender already uses. Legs: single-enemy rig plan +
        // the same clearance/stuck/escape layer, all on the input channel.
        // =====================================================================
        private Agent.MovementControlFlag ComputeGroupPairFlag(float dt, Mission m)
        {
            _rigDriving = true;
            _sparThreats = true;   // side-threat scan -> FindSparThreat (lock-aim group branch)
            _useAssignedThreats = false;
            _groupDefender = false;
            _pureReactiveDefense = false;
            _legPinOwned = false;
            _multiEnemy = false;
            _feintRateScale = 1f;
            // gtnative: native keeps its own auto-selection on (its pick feeds
            // the weighted pick); anchor mode disables it (the lock is ours).
            if (!CombatAiState.GroupNativeTarget)
                SetAutoTargeting(false);

            // ---------- the active target: weighted pick + threat look ----------
            // gtnative (4r): WE own the lock -- GroupPickWeighted scores the
            // native pick against the close-threat set (proximity /
            // targeting-me / 2-attacker cap) and chooses; native auto-select
            // stays ON so its pick is only a candidate, anchor pick is the
            // fallback. GroupComputeLook arms the free-look heading for the
            // steer block (dissolved while attacking, aimed at the worst
            // threat while exposed).
            // targethook: native owns the lock -- the score detour
            // (apply_crowd_adjustment) applies our FSM-demand factor inside
            // the REAL native formula, so targets commit through the native
            // pending-pair/hysteresis path instead of SetTargetAgent writes.
            // Weight phase = pass-through (x1.0): the FSM pick still computes
            // every tick; only a DIVERGENT pick becomes a native-side demand.
            // Entry proof: when this line appears, the pair drive - and with it
            // the whole duel FSM - is executing for this agent.
            if (_brainClock - _gfPairDiagAt >= 3f && _gfPairDiagCount < 60)
            {
                _gfPairDiagAt = _brainClock;
                _gfPairDiagCount++;
                CombatAiLog.Log($"[GPAIR] Agent #{Agent.Index}: pair drive running");
            }
            // Managed targeting owns target WRITES in its scope: the FSM follows
            // the managed commit (nativePick) and must not demand targets or
            // re-enable native auto-select.
            bool managedOwnsTargets = ManagedChargeTargeting.ManagedScope(Agent.Mission);
            bool hookTarget = !managedOwnsTargets && CombatAiState.GroupNativeTarget && CombatAiState.GfTargetHook
                && NativeTargetScoring.EnsureArmed();
            bool wasHook = _gfHookMode;
            _gfHookMode = false;
            if (CombatAiState.GroupNativeTarget)
            {
                GroupThreatScan(m);   // scan first: the weighted pick reads _gfLookScan/_gfNearest
                Agent nativePick = null;
                // FULL-BYPASS: in managed scope the "pick" is the MATRIX
                // assignment, never the native bank. Attack/defense/facing/
                // movement all follow _gfPair downstream, so this one source
                // switch carries the whole behavior.
                if (managedOwnsTargets)
                    ManagedChargeTargeting.TryGetMatrixTarget(Agent, out nativePick);
                else
                {
                    try { nativePick = Agent.GetTargetAgent(); }
                    catch { }
                }
                Agent fsmPick = GfTargetTick(m, nativePick, hookTarget);   // what the FSM wants
                if (hookTarget)
                {
                    // auto-select must be ON: the enemy-cache eval is what
                    // runs apply_crowd_adjustment (the detour). Managed target
                    // writes are suppressed by the EnsureTargetAgent funnel
                    // while _gfHookMode is true.
                    if (_autoTargetDisabled)
                        SetAutoTargeting(true);
                    // native owns the target slot for the WHOLE hook drive
                    // (demand AND baseline ticks) -- the funnel suppresses
                    // every managed write, not just on demand ticks.
                    _gfHookMode = true;
                    // Demands are for FSM DECISIONS only (defender pick, quick
                    // excursion, swap/cover, mid-chain holds). A plain baseline
                    // weight divergence follows native -- the weight formula is
                    // not re-imposed through the demand channel.
                    //
                    // STICKY DEMAND (ai75): the FSM layer stores ONE demanded
                    // agent id (_gfDemandHold) and keeps demanding it as long
                    // as the FSM wants it -- the demand only moves when the
                    // held target dies / leaves range, or the FSM pick has
                    // been a DIFFERENT candidate for the full hold window
                    // (a deliberate re-pick: defender switch, quick/swap/
                    // cover). Per-tick argmax jitter between two equally-
                    // scored attackers can no longer churn the demand table.
                    if (_gfPickDemand && CombatLive(fsmPick))
                    {
                        // A DELIBERATE FSM decision this tick (quick/swap/
                        // cover/defender-switch/excursion-return) adopts the
                        // pick immediately -- only jitter between identical
                        // decisions is held.
                        if (_gfDemandForce)
                        {
                            _gfDemandHold = fsmPick;
                            _gfDemandHoldAt = _brainClock;
                            _gfDemandForce = false;
                        }
                        Agent held = CombatLive(_gfDemandHold)
                            && (_gfDemandHold.Position.AsVec2 - Agent.Position.AsVec2).Length
                                <= DemandHoldRangeR * MeleeReach() ? _gfDemandHold : null;
                        if (held == null)
                        {
                            _gfDemandHold = fsmPick;          // first demand / held died: adopt
                            _gfDemandHoldAt = _brainClock;
                            held = fsmPick;
                        }
                        else if (held.Index != fsmPick.Index)
                        {
                            if (_brainClock - _gfDemandHoldAt >= DemandHoldSeconds)
                            {
                                _gfDemandHold = fsmPick;      // deliberate re-pick after the hold
                                _gfDemandHoldAt = _brainClock;
                                held = fsmPick;
                            }
                            // else: fsmPick flipped to a jitter rival -- the
                            // held candidate stays the demand until the hold
                            // elapses (ONE target, not the whole attacker set).
                        }
                        else
                            _gfDemandHoldAt = _brainClock;    // same pick: keep the hold fresh
                        // The demand stays SET for the whole hold -- clearing
                        // it whenever native happens to commit the same target
                        // opens a window where native's next re-score runs
                        // unmultiplied and can unseat the held target mid-
                        // fight (the x1000 must be present at every re-eval
                        // of the defender's cache, not just the first).
                        if (!CombatAiState.ManagedChargeTargets)
                            NativeTargetScoring.SetFsmDemand(Agent.Index, held.Index);
                        _gfDemandSet = true;
                        _gfPair = held;
                    }
                    else
                    {
                        // baseline: native owns the pick -- the FSM follows
                        // the native commit (fsmPick IS the native target in
                        // hook mode) so the duel FSM fights whoever native
                        // actually chose. ai76 bug: _gfPair was never written
                        // here -> null/stale pair -> ComputeDuelFlag skipped
                        // -> agents stood in reach without attacking.
                        // Managed mode: the FSM has NO target pick at all. The
                        // planner owns selection (mutual pairs, no greedy 2v1,
                        // help, crossing vetoes, coordinated switches); the FSM
                        // reads the managed commit and maintains only its
                        // combat-layer state (defender detection, free camera).
                        if (managedOwnsTargets)
                        {
                            _gfPair = CombatLive(nativePick) ? nativePick : null;
                            int att = GfEnemyOn.TryGetValue(Agent.Index, out int an) ? an : 0;
                            _gfAttOnMe = att;
                            if (CombatAiState.GfDefender && att >= 2)
                                _gfDefenderUntil = _brainClock + DefenderGraceSeconds;
                            _gfDefenderActive = _brainClock < _gfDefenderUntil;
                            _gfLayerActive = _gfDefenderActive;
                            _gfLayerReason = _gfDefenderActive ? "defender" : "";
                        }
                        else
                        {
                            _gfPair = CombatLive(fsmPick) ? fsmPick : null;
                        }
                        if (_gfDemandSet)
                        {
                            NativeTargetScoring.ClearFsmDemand(Agent.Index);
                            _gfDemandSet = false;
                        }
                        _gfDemandHold = null;
                    }
                    _gfDemandForce = false;   // consumed either way
                }
                else
                {
                    if (wasHook)
                        SetAutoTargeting(false);   // back to the managed-lock model
                    // Managed mode: the pair is ALWAYS the managed commit (the
                    // engine target the planner wrote) -- including for an active
                    // defender layer. GfTargetTick still runs and maintains the
                    // combat-layer state (attacker count, defender detection,
                    // layer reason), but its defender pick must not reach
                    // EnsureTargetAgent: that write fought the managed publisher
                    // every frame whenever the defender pick differed from the
                    // planner's assignment (dfd9b91's managed branch sits under
                    // `if (hookTarget)`, which is false whenever managed mode
                    // owns targets, so the pair drive fell through to here).
                    _gfPair = managedOwnsTargets
                        ? (CombatLive(nativePick) ? nativePick : null)
                        : fsmPick;
                }
            }
            else
            {
                // combatai.gtnative off while managed Charge runs: the legacy
                // anchor pick must not reach EnsureTargetAgent either -- the
                // pair stays the managed commit, or the drive would fight the
                // publisher's writes every frame.
                Agent legacyPick = GroupPickTarget(m);
                if (managedOwnsTargets)
                {
                    // FULL-BYPASS: the pair is the matrix assignment, not the bank.
                    Agent commit = null;
                    ManagedChargeTargeting.TryGetMatrixTarget(Agent, out commit);
                    _gfPair = CombatLive(commit) ? commit : null;
                }
                else
                    _gfPair = legacyPick;
            }
            MaybeDemandSwitch(m, ManagedChargeTargeting.ManagedScope(m));
            TrackPlayerSpam(m);
            // Demand cleanup when the hook path is off this tick (hook
            // disarmed, mode left, non-gtnative branch): a stale demand
            // would keep forcing an old candidate.
            if (!hookTarget && _gfDemandSet)
            {
                NativeTargetScoring.ClearFsmDemand(Agent.Index);
                _gfDemandSet = false;
                _gfDemandHold = null;
            }
            GroupComputeLook(m, dt);
            // Mid-chain commits keep their target so the FSM can finish the
            // swing; a dead target always re-resolves.
            if (_duelState == DuelState.Approach || !CombatLive(_forcedDuelTarget))
                _forcedDuelTarget = _gfPair;
            _duelTarget = _forcedDuelTarget;   // steer heading reads this before the FSM does
            // Permanent lock -- asserted EVERY tick, and never a null write
            // here: a dead lock self-heals on the next positive write while a
            // null write is the active-melee crash window (research 12).
            // targethook: the score detour owns the pick -- no asserts.
            if (_gfPair != null && !hookTarget)
                EnsureTargetAgent(_gfPair);
            CombatAiOverrideComponent.FsmDriven[Agent.Index] = true;

            // ---------- legs: MARCH TO THE PAIR, nothing else ----------
            // Native model (research 11): walls/props hard-veto via the fit
            // probe, but agent BODIES are never walls -- native sidesteps
            // around them (sidestep sampling + capsule slide). Our ClampFree
            // treated every nearby body as a hard cap, which is why 5v5
            // pairs never reached each other (ai40 log: kind=Forward
            // goal=(0,0) for 50s). March = straight at the pair; a body in
            // the way -> latched sidestep on the freer side; a wall pocket
            // -> Zero (surroundings escape takes it); inside the melee band
            // -> Zero (the FSM owns the fight distance).
            Vec2 pos = Agent.Position.AsVec2;
            Vec2 toP = CombatLive(_gfPair) ? _gfPair.Position.AsVec2 - pos : Vec2.Zero;
            float pd = toP.Length;
            float reach = MeleeReach();
            _rigEnemies.Clear();
            if (CombatLive(_gfPair))
                _rigEnemies.Add((_gfPair.Index, _gfPair.Position.AsVec2, false, RigIncoming(_gfPair, out bool _)));
            // gtnative: also feed the close threats into the rig so its band
            // movement reduces the threat spread (keeps them in view while
            // fighting), not just the single pair. _gfPair can be null here
            // (native pick absent + anchor fallback found nobody -- crash fix).
            if (CombatAiState.GroupNativeTarget && CombatLive(_gfPair))
            {
                for (int ti = 0; ti < _gfLook.Count && _rigEnemies.Count < 2; ti++)
                {
                    Agent t = _gfLook[ti];
                    if (t != null && t.Index != _gfPair.Index && CombatLive(t))
                        _rigEnemies.Add((t.Index, t.Position.AsVec2, false, RigIncoming(t, out bool _)));
                }
            }
            Vec2 face2 = Agent.GetMovementDirection();
            if (face2.LengthSquared < 0.0001f) face2 = Agent.Frame.rotation.f.AsVec2;
            _rigPlan = SparRigPlanner.Compute(pos, face2, _rigEnemies, reach, _brainClock,
                ref _rigState, _rigRanked, out _rigRankedCount);
            _rigPrimary = CombatLive(_gfPair) ? _gfPair : null;
            // FULL-BYPASS managed scope: simple movement only -- march at the
            // matrix target through the else branch below (PairMarchGoal).
            // The whole layered experiment stack (translator/rig2v1/assist/
            // defmove) is skipped: user spec is "get close to the target,
            // nothing else". Attack/defense come from ComputeDuelFlag on the
            // same _gfPair; facing comes from the native-steer channel aimed
            // at the target (no median look).
            if (!managedOwnsTargets && CombatAiState.GroupNativeTarget && CombatAiState.GfNativemove)
            {
                // 4x native-move: legs belong to the engine. While the layer
                // steers our facing we replay native's last locomotion
                // INTENT (world frame, captured in OnAIInputSetCore) through
                // the rig writer so the MovementInputVector is expressed in
                // the CURRENT body frame -- otherwise the detoured body
                // would walk native's stale local vector. Layer off: no
                // _rigGoal, no writer, pure native window.
                // 4aa rigged 2v1 (rig2v1): exactly-two-attackers case. The
                // DEFENDER keeps both attackers inside +-RigViewDeg of its
                // body facing (else steps back/out of the line); each
                // ATTACKER orbits to stay in the defender's view. Both
                // REPLACE native movement -- not blended -- through the same
                // rig writer, released exactly like the translator.
                bool attacking = _duelState == DuelState.Windup
                    || _duelState == DuelState.FeintReady
                    || _duelState == DuelState.FeintCancel
                    || _duelState == DuelState.Release;
                bool rigDef = CombatAiState.GfRig2v1 && !CombatAiState.TargetHookTest
                    && _gfDefenderActive
                    && _gfAttOnMe == 2 && _gfAtk.Count >= 2
                    && CombatLive(_gfAtk[0]) && CombatLive(_gfAtk[1]);
                Agent rigD = null, rigOther = null;
                if (!rigDef && CombatAiState.GfRig2v1 && !CombatAiState.TargetHookTest && !_gfLayerActive
                    && CombatLive(_gfPair) && !GfAssign.ContainsKey(Agent.Index)
                    && GfEnemyOn.TryGetValue(_gfPair.Index, out int te2) && te2 == 2)
                {
                    foreach (Agent a2v in m.Agents)
                    {
                        if (!CombatLive(a2v) || a2v == Agent || !a2v.IsHuman
                            || Agent.IsEnemyOf(a2v))
                            continue;
                        Agent lt = null;
                        try { lt = a2v.GetTargetAgent(); } catch { }
                        if (lt == _gfPair) { rigOther = a2v; rigD = _gfPair; break; }
                    }
                }
                bool rigAtk = rigOther != null;
                _gfRigged = (rigDef || rigAtk) && !attacking;
                int rigRoleNow = rigDef ? 1 : rigAtk ? 2 : 0;
                if (rigRoleNow != _gfRigRole)
                {
                    _gfRigRole = rigRoleNow;
                    GFsmLog(m, rigRoleNow == 0 ? "rig-off"
                        : rigRoleNow == 1 ? "rig-on defender" : "rig-on attacker",
                        _gfPair, rigDef && _gfAtk.Count > 0 ? _gfAtk[0] : rigD);
                }
                _gfTranslating = _gfLayerActive && !_gfRigged && !CombatAiState.TargetHookTest;
                Vec2 intent = _brainClock - _nativeWorldMoveAt <= IntentExpireSeconds
                    ? _nativeWorldMove : Vec2.Zero;
                _rigGoal = _gfTranslating ? intent : Vec2.Zero;
                if (_gfRigged && rigDef)
                {
                    _gsumRigDef++;
                    _clear.Tick(Agent, _brainClock);
                    Vec2 fu = FlatUnit(face2);
                    Vec2 w1 = _gfAtk[0].Position.AsVec2 - pos;
                    Vec2 w2 = _gfAtk[1].Position.AsVec2 - pos;
                    float l1 = w1.Length, l2 = w2.Length;
                    if (fu.LengthSquared > 0.0001f && l1 > 0.0001f && l2 > 0.0001f)
                    {
                        Vec2 a1 = new Vec2(w1.x / l1, w1.y / l1);
                        Vec2 a2 = new Vec2(w2.x / l2, w2.y / l2);
                        float b1 = MathF.Acos(MathF.Max(-1f, MathF.Min(1f, Vec2.DotProduct(fu, a1)))) * 57.2958f;
                        float b2 = MathF.Acos(MathF.Max(-1f, MathF.Min(1f, Vec2.DotProduct(fu, a2)))) * 57.2958f;
                        if (b1 <= RigViewDeg && b2 <= RigViewDeg)
                        {
                            // both in view: hold ground; re-close when the
                            // nearest attacker drifts beyond the melee band
                            Vec2 near = l1 <= l2 ? a1 : a2;
                            _rigGoal = MathF.Min(l1, l2) > 1.0f * reach
                                ? near * 0.6f : Vec2.Zero;
                        }
                        else
                        {
                            Vec2 away = FlatUnit(new Vec2(-(a1.x + a2.x), -(a1.y + a2.y)));
                            float spr = MathF.Acos(MathF.Max(-1f, MathF.Min(1f, Vec2.DotProduct(a1, a2)))) * 57.2958f;
                            if (spr > DefSpreadDeg)
                            {
                                Vec2 line = _gfAtk[1].Position.AsVec2 - _gfAtk[0].Position.AsVec2;
                                if (line.LengthSquared > 0.0001f)
                                {
                                    Vec2 lu = FlatUnit(line);
                                    Vec2 pp = new Vec2(-lu.y, lu.x);
                                    Vec2 ppN = new Vec2(lu.y, -lu.x);
                                    int sd = GfPickStepSide(pp, ppN, intent);
                                    Vec2 step = new Vec2(pp.x * sd, pp.y * sd);
                                    Vec2 mix = new Vec2(away.x * 0.5f + step.x * 0.5f,
                                                        away.y * 0.5f + step.y * 0.5f);
                                    _rigGoal = mix.LengthSquared > 0.0001f
                                        ? FlatUnit(mix) * 0.8f : Vec2.Zero;
                                }
                                else
                                    _rigGoal = away * 0.8f;
                            }
                            else
                                _rigGoal = away * 0.8f;
                        }
                        _rigGoal = GfRigCheck(_rigGoal);
                    }
                }
                else if (_gfRigged && rigAtk)
                {
                    _gsumRigAtk++;
                    _clear.Tick(Agent, _brainClock);
                    Vec2 df = rigD.GetMovementDirection();
                    if (df.LengthSquared < 0.0001f) df = rigD.Frame.rotation.f.AsVec2;
                    Vec2 dm = pos - rigD.Position.AsVec2;
                    float dd = dm.Length;
                    Vec2 dov = rigOther.Position.AsVec2 - rigD.Position.AsVec2;
                    float odv = dov.Length;
                    if (df.LengthSquared > 0.0001f && dd > 0.0001f)
                    {
                        Vec2 fu = FlatUnit(df);
                        Vec2 mu = new Vec2(dm.x / dd, dm.y / dd);
                        float bi = MathF.Atan2(fu.x * mu.y - fu.y * mu.x,
                            fu.x * mu.x + fu.y * mu.y) * 57.2958f;
                        float bo = 0f, sep = 180f;
                        if (odv > 0.0001f)
                        {
                            Vec2 ou = new Vec2(dov.x / odv, dov.y / odv);
                            bo = MathF.Atan2(fu.x * ou.y - fu.y * ou.x,
                                fu.x * ou.x + fu.y * ou.y) * 57.2958f;
                            sep = MathF.Acos(MathF.Max(-1f, MathF.Min(1f,
                                Vec2.DotProduct(mu, ou)))) * 57.2958f;
                        }
                        Vec2 goal;
                        if (MathF.Abs(bi) > RigViewDeg)
                            goal = (bi > 0f ? new Vec2(mu.y, -mu.x)
                                : new Vec2(-mu.y, mu.x)) * RigMag;   // orbit toward D's front
                        else if (sep < 20f && MathF.Abs(bi) > MathF.Abs(bo))
                            goal = (bi > 0f ? new Vec2(-mu.y, mu.x)
                                : new Vec2(mu.y, -mu.x)) * RigMag;   // open ~35deg of separation
                        else if (dd > 0.95f * reach)
                            goal = PairMarchGoal(toP, pd, reach);
                        else
                            goal = Vec2.Zero;
                        _rigGoal = GfRigCheck(goal);
                    }
                }
                // 4ab closing assist (assist): native parks at ITS engagement
                // distance (~1.4-1.7m) while the FSM refuses to swing beyond
                // reach -- a stalled Approach gets the march goal through the
                // same writer. Arms at >0.95*reach, releases below 0.9*reach
                // (or out of Approach) so the edge never oscillates.
                float spd = Agent.GetCurrentVelocity().Length;
                if (_duelState != DuelState.Approach || spd >= AssistSpeed * 2f)
                    _gfStallSince = -1f;
                else if (spd < AssistSpeed && _gfStallSince < 0f)
                    _gfStallSince = _brainClock;
                // ai77 user directive: NO native-movement modification in 1v1
                // -- only the 2v1 layer (translator/rig) may move the body.
                // The assist is a 1v1 movement override, so it never arms in
                // hook mode; the stall metric below keeps measuring how often
                // native parks out of reach (the real fix is the native
                // combat-range read replacing the MeleeReach heuristic).
                if (CombatAiState.GfAssist && !hookTarget && !_gfRigged && !_gfDefFixOn
                    && _duelState == DuelState.Approach && CombatLive(_gfPair)
                    && pd > 0.95f * reach && pd <= AssistMaxR * reach
                    && ((_gfStallSince >= 0f && _brainClock - _gfStallSince >= AssistStallSeconds)
                        || _duelTimer > AssistTimerSeconds))
                    _gfAssist = true;
                if (_gfAssist)
                {
                    if (_duelState == DuelState.Approach && CombatLive(_gfPair)
                        && pd > AssistReleaseR * reach)
                    {
                        _gfRigged = true;
                        _gfTranslating = false;
                        _clear.Tick(Agent, _brainClock);
                        _rigGoal = PairMarchGoal(toP, pd, reach);
                        _gsumAssist++;
                    }
                    else
                        _gfAssist = false;
                }
                // stalled metric + [STALL] diagnostic (the bug this fixes)
                bool outReach = _duelState == DuelState.Approach && CombatLive(_gfPair)
                    && pd > reach && pd <= AssistMaxR * reach;
                if (outReach && spd < AssistSpeed)
                    _gsumStalled++;
                if (outReach)
                {
                    if (_gfOutReachSince < 0f)
                        _gfOutReachSince = _brainClock;
                    if (_brainClock - _gfOutReachSince > 4f && _gsumStallLogs < MaxGfStallLogs
                        && _brainClock - _gfStallLogAt >= 5f)
                    {
                        _gfStallLogAt = _brainClock;
                        _gsumStallLogs++;
                        Agent nl = null;
                        try { nl = Agent.GetTargetAgent(); } catch { }
                        CombatAiLog.Log($"[STALL] Agent #{Agent.Index}: pair=#{_gfPair.Index} " +
                            $"pd={pd:F2} reach={reach:F2} speed={spd:F2} timer={_duelTimer:F1} " +
                            $"assist={(_gfAssist ? 1 : 0)} lock=#{(nl != null ? nl.Index : -1)} " +
                            $"steer={(_steerGroup ? 1 : 0)} layer={(_gfLayerActive ? 1 : 0)}");
                    }
                }
                else
                    _gfOutReachSince = -1f;

                // ai77 native strike probe: sample native's own combat-range
                // verdicts (eval_strike_windows bytes + the effective strike
                // distance float) next to our pd/reach heuristic. strike= in
                // GFSM-SUM is used/yes/no; [NRNG] lines are the validation
                // evidence for the byte semantics (bounded budget).
                if (hookTarget && CombatAiState.GfStrike && CombatLive(_gfPair))
                {
                    NativeStrikeProbe.StrikeRead sr = NativeStrikeProbe.Read(Agent);
                    if (sr.Valid && sr.Fresh)
                    {
                        bool strikable = sr.CanStrike != 0 && sr.InReach != 0;
                        if (strikable) _gsumStrikeYes++; else _gsumStrikeNo++;
                        if (_gsumNrngLogs < 140 && _brainClock - _gfNrngAt >= 2f
                            && pd <= 2.5f * reach)
                        {
                            _gfNrngAt = _brainClock;
                            _gsumNrngLogs++;
                            int ownPid, candPid;
                            bool pidOk = NativeStrikeProbe.ReadPairIds(Agent, _gfPair, out ownPid, out candPid);
                            CombatAiLog.Log($"[NRNG] Agent #{Agent.Index}: pair=#{_gfPair.Index} pd={pd:F2} " +
                                $"reach={reach:F2} ar={sr.AtkRange:F2} sd={sr.StrikeDist:F2} cs={sr.CanStrike} ir={sr.InReach} " +
                                $"ia={sr.InAtkAct} th={sr.Threat} fr={(sr.Fresh ? 1 : 0)} state={_duelState} " +
                                $"pid={(pidOk ? ownPid + "/" + candPid + (ownPid == candPid && ownPid >= 0 ? "=MATCH" : "") : "-")}");
                        }
                    }
                }

                // 4z defender step-out (defmove): caught BETWEEN two
                // attackers (spread > 110deg) -> slide out of their line.
                // Hysteresis: keep correcting until the spread closes under
                // 80deg; the step side latches 0.6s. Quick excursions and
                // narrow spreads keep the pure translated intent.
                if (CombatAiState.GfDefmove && _gfDefenderActive && !_gfQuickOn && !rigDef
                    && _gfAtk.Count >= 2 && CombatLive(_gfAtk[0]) && CombatLive(_gfAtk[1]))
                {
                    Vec2 w1 = _gfAtk[0].Position.AsVec2 - pos;
                    Vec2 w2 = _gfAtk[1].Position.AsVec2 - pos;
                    float l1 = w1.Length, l2 = w2.Length;
                    if (l1 > 0.0001f && l2 > 0.0001f)
                    {
                        Vec2 a1 = new Vec2(w1.x / l1, w1.y / l1);
                        Vec2 a2 = new Vec2(w2.x / l2, w2.y / l2);
                        float cs = Vec2.DotProduct(a1, a2);
                        if (cs > 1f) cs = 1f; else if (cs < -1f) cs = -1f;
                        float spreadDeg = MathF.Acos(cs) * 57.2958f;
                        if (spreadDeg > DefSpreadDeg)
                        {
                            _gsumSpread110++;
                            _gfDefFixOn = true;
                        }
                        else if (spreadDeg < DefSpreadEndDeg)
                            _gfDefFixOn = false;
                        if (_gfDefFixOn)
                        {
                            // "Runs along just one side": intent mostly
                            // tangential to the attackers' centroid dir gets
                            // damped before blending.
                            Vec2 cen = a1 + a2;
                            if (spreadDeg > 90f && intent.LengthSquared > 0.0001f
                                && cen.LengthSquared > 0.0001f
                                && MathF.Abs(Vec2.DotProduct(intent, FlatUnit(cen))) < 0.3f)
                                intent = new Vec2(intent.x * DefFixDamp, intent.y * DefFixDamp);
                            Vec2 line = _gfAtk[1].Position.AsVec2 - _gfAtk[0].Position.AsVec2;
                            if (line.LengthSquared > 0.0001f)
                            {
                                Vec2 lu = FlatUnit(line);
                                Vec2 pp = new Vec2(-lu.y, lu.x);   // perp to the A1->A2 line
                                Vec2 ppN = new Vec2(lu.y, -lu.x);
                                if (_brainClock >= _gfDefFixSideUntil)
                                {
                                    float fp = _clear.NearestAgentInDir(Agent, pp, nonEnemiesOnly: true);
                                    float fn = _clear.NearestAgentInDir(Agent, ppN, nonEnemiesOnly: true);
                                    bool posOk = (fp > 1f || fp <= 0f)
                                        && _clear.WallFree(Agent, pp, _brainClock) >= 0.8f;
                                    bool negOk = (fn > 1f || fn <= 0f)
                                        && _clear.WallFree(Agent, ppN, _brainClock) >= 0.8f;
                                    int side;
                                    if (posOk != negOk)
                                        side = posOk ? 1 : -1;
                                    else if (intent.LengthSquared > 0.0001f)
                                        side = Vec2.DotProduct(intent, pp) >= 0f ? 1 : -1;
                                    else
                                    {
                                        Vec2 ad = Vec2.Zero;
                                        foreach (Agent al in m.Agents)
                                        {
                                            if (!CombatLive(al) || al == Agent || !al.IsHuman
                                                || Agent.IsEnemyOf(al))
                                                continue;
                                            Vec2 rel = al.Position.AsVec2 - pos;
                                            ad = new Vec2(ad.x + rel.x, ad.y + rel.y);
                                        }
                                        side = ad.LengthSquared > 0.0001f
                                            ? (Vec2.DotProduct(FlatUnit(ad), pp) >= 0f ? 1 : -1)
                                            : _gfDefFixSide;
                                    }
                                    _gfDefFixSide = side;
                                    _gfDefFixSideUntil = _brainClock + DefFixSideLatch;
                                }
                                Vec2 step = new Vec2(pp.x * _gfDefFixSide, pp.y * _gfDefFixSide);
                                Vec2 mix = new Vec2(step.x * DefFixBlend + intent.x * 0.4f,
                                                    step.y * DefFixBlend + intent.y * 0.4f);
                                _rigGoal = mix.LengthSquared > 0.0001f
                                    ? FlatUnit(mix) * DefFixMag : Vec2.Zero;
                                _gsumDefFix++;
                            }
                        }
                    }
                }
                _pairWantsMove = false;
            }
            else
            {
                // nativemove OFF fallback + the anchor (non-gtnative) path:
                // the a069e7f march, nothing else. FULL-BYPASS managed scope
                // uses the research-28 native-shaped standoff-orbit instead.
                _gfTranslating = false;
                _rigGoal = managedOwnsTargets && CombatAiState.ManagedNativeMarch
                    ? (CombatLive(_gfPair) ? NativeMarchGoal(toP, pd, reach, _gfPair) : NativeRegroupGoal())
                    : PairMarchGoal(toP, pd, reach);
                GroupSurroundings(_gfPair, false);
            }
            for (int i = 0; i < _gfLookScan.Count; i++)
                GfNoteReadyStage(_gfLookScan[i].e);   // 4z held-attack classifier feed
            GfNoteReadyStage(_gfPair);
            if (CombatAiState.GroupNativeTarget)
            {
                _gsumTicks++;
                if (_gfDefenderActive) _gsumDefender++;
                // 4y greedy-2v1 metric: in contact, mobbing an enemy an ally
                // already fights while an attacker-on-me is unaddressed.
                if (_gfThreatNear && CombatLive(_gfPair) && pd <= 1.5f * reach
                    && AlliesLockedOn(m, _gfPair) >= 1)
                    _gsumGreedy2v1++;
                GTnLog(nativePickSeen: _gfPair != null && _gfLookValid);
            }

            GPairLog();

            // The group wrapper owns the clock. A fallback target is for defense
            // only: all new attack entries require the published commitment.
            Agent.MovementControlFlag fsm = ComputeDuelFlag(dt, advanceClock: false);
            // The duel dodge owns the body: flags-only, no locomotion input
            // fighting the sidestep. The group input channel kept pushing
            // toward the pair through the dodge, which ate the displacement
            // (the duel never writes MovementInputVector - that is why its
            // dodge is the correct one). DodgeOwnsBody now extends past
            // _dodgeTime through the clip tail + a post-dodge settle beat, so
            // the march can't rubber-band the agent back mid-clip.
            if (_dodgeTime > 0f || DodgeOwnsBody)
            {
                _rigGoal = Vec2.Zero;
                // Zero the persistent input channel so the pre-dodge beeline
                // can't fight the clip root motion -- but NOT while the
                // locomotion-step fallback is live: that dodge IS its input
                // (TickDodgeStep writes _dodgeDir here every frame).
                bool stepLive = _dodgeTime > 0f && !_dodgeIsAnim && !_dodgeBlockOnly;
                if (!stepLive)
                    Agent.MovementInputVector = Vec2.Zero;
                return fsm;
            }

            return fsm & ~Agent.MovementControlFlag.MoveMask;   // all locomotion is input-channel (_rigGoal)
        }

        private bool ManagedAttackCommitted(Agent target)
            => !ManagedChargeTargeting.AgentInManagedScope(Agent, Agent.Mission)
                || (ManagedChargeTargeting.TryGetMatrixTarget(Agent, out Agent committed)
                    && ReferenceEquals(committed, target));

        internal bool CommitmentActionInFlight => _duelState == DuelState.Windup
            || _duelState == DuelState.Release || _duelState == DuelState.FeintCancel;

        internal bool CanTakeTemporaryAttack(Agent target)
        {
            if (_nmReturningToLine || !CombatLive(target) || _duelState != DuelState.Approach
                || _defCommitState != 0 || _dodgeTime > 0f || DodgeOwnsBody
                || _duelTimer < ThinkDelayVs(target) || _brainClock < _nextInitiateAt
                || _brainClock < _watchUntil || !MayInitiate(target, false, requireCommitment: false))
                return false;
            Agent.ActionStage own = Agent.GetCurrentActionStage(1);
            if (own == Agent.ActionStage.AttackReady || own == Agent.ActionStage.AttackQuickReady
                || own == Agent.ActionStage.AttackRelease)
                return false;
            Vec2 to = target.Position.AsVec2 - Agent.Position.AsVec2;
            float distance = to.Length;
            Vec2 face = Agent.LookDirection.AsVec2;
            return distance <= MeleeReach() * 1.1f && distance > 0.01f
                && face.LengthSquared > 0.0001f && Vec2.DotProduct(face.Normalized(), to / distance) >= 0.65f;
        }

        // Fallback pick for when the anchor registry has nobody for us
        // (Assign returned null, e.g. mid-melee churn): the nearest live
        // enemy. The lineup counterpart is gone -- GroupTargeting owns the
        // distributed assignment now.
        // ---- MasterStrike window: do not feed the counter ---------------------
        // The MasterStrikes module turns a well-timed block into a counter. A
        // player spamming three attacks inside 3 s is exactly that window, so the
        // group fighter stops attacking and holds its guard for a moment.
        private const float MsSpamWindow = 2f;
        private const int MsSpamCount = 3;
        private const float MsGuardSeconds = 1.5f;
        private float _gfPlayerAtkSeen = -99f;
        private float _gfMsGuardUntil = -99f;
        private int _gfPlayerAtkCount;
        private Agent.ActionStage _gfPlayerStagePrev;
        private int _gfMsLogCount;
        private const int MaxGfMsLogs = 40;

        private void TrackPlayerSpam(Mission m)
        {
            Agent player = m != null ? m.MainAgent : null;
            if (player == null || !CombatLive(player)) return;
            Agent.ActionStage st = player.GetCurrentActionStage(1);
            bool ready = st == Agent.ActionStage.AttackReady || st == Agent.ActionStage.AttackQuickReady;
            bool started = ready && _gfPlayerStagePrev != st;
            _gfPlayerStagePrev = st;
            if (!started) return;
            if (_brainClock - _gfPlayerAtkSeen > MsSpamWindow) _gfPlayerAtkCount = 0;
            _gfPlayerAtkSeen = _brainClock;
            if (++_gfPlayerAtkCount < MsSpamCount) return;
            // Only a player who is actually on us counts as spam pressure; a player
            // swinging at someone else must not freeze our attacks.
            Vec2 toPlayer = player.Position.AsVec2 - Agent.Position.AsVec2;
            if (toPlayer.Length > 3.5f) { _gfPlayerAtkCount = 0; return; }
            Vec2 look = player.LookDirection.AsVec2;
            if (look.LengthSquared > 0.0001f && toPlayer.LengthSquared > 0.0001f
                && Vec2.DotProduct(look.Normalized(), (-toPlayer).Normalized()) < 0.3f) { _gfPlayerAtkCount = 0; return; }
            _gfPlayerAtkCount = 0;
            _gfMsGuardUntil = _brainClock + MsGuardSeconds;
            if (_gfMsLogCount < MaxGfMsLogs)
            {
                _gfMsLogCount++;
                CombatAiLog.Log($"[GFMS] Agent #{Agent.Index}: player spam detected, guard held for {MsGuardSeconds:F1}s");
            }
        }

        // ---- FSM switch demand (managed Charge only) ---------------------------
        // When the primary target is holding a block and a validated candidate
        // stands right next to it, take a short excursion (a few seconds) to that
        // candidate and come back. The targeting system owns the decision: this
        // only asks through RequestSwitch, which refuses pending writes and swings.
        private const int MaxGfSwDiagLogs = 60;
        private int _gfSwDiagCount;
        private float _gfPairDiagAt = -99f;
        private int _gfPairDiagCount;
        private float _gfSwDiagAt = -99f;

        // First reason the switch demand cannot fire this tick, or null when it
        // could (and the request path itself decides).
        private string SwitchStallReason(Mission m)
        {
            Agent.ActionStage theirs = _gfPair.GetCurrentActionStage(1);
            if (theirs != Agent.ActionStage.Defend && theirs != Agent.ActionStage.DefendParry)
                return "primary-not-blocking";
            Agent.ActionStage own = Agent.GetCurrentActionStage(1);
            if (own == Agent.ActionStage.AttackReady || own == Agent.ActionStage.AttackQuickReady
                || own == Agent.ActionStage.AttackRelease)
                return "own-swing";
            List<int> candidates = ManagedChargeTargeting.CandidatesFor(Agent.Index, 3);
            if (candidates.Count == 0) return "no-candidates";
            Vec2 primaryPos = _gfPair.Position.AsVec2;
            foreach (int id in candidates)
            {
                Agent candidate = null;
                foreach (Agent a in m.Agents)
                    if (a != null && a.Index == id) { candidate = a; break; }
                if (candidate == null || !candidate.IsActive() || candidate.Health <= 0f) continue;
                float toPrimary = (candidate.Position.AsVec2 - primaryPos).Length;
                float toMe = (candidate.Position.AsVec2 - Agent.Position.AsVec2).Length;
                if (toPrimary > SwitchCandidateMeters) return $"candidate-too-far-from-primary({toPrimary:F1})";
                if (toMe > 6f) return $"candidate-too-far-from-me({toMe:F1})";
                int claims = 0;
                foreach (Agent mate in m.Agents)
                {
                    if (mate == null || mate == Agent || !CombatLive(mate) || mate.Team != Agent.Team) continue;
                    Agent mateTarget = null;
                    try { mateTarget = mate.GetTargetAgent(); } catch (Exception) { }
                    if (ReferenceEquals(mateTarget, candidate)) claims++;
                }
                if (claims == 0) return "candidate-not-a-teammates-target";
                return null;   // this one would fire
            }
            return "no-valid-candidate";
        }

        private const int MaxGfDefLogs = 60;
        private int _gfDefLogCount;
        // User directive (ai138): the FSM never demands target switches. The
        // planner owns targets; a future coordinated quick-2v1 must live in the
        // planner and never fire when the player is one of the fighters.
        private static readonly bool SwitchDemandEnabled = false;
        private const float SwitchDemandCooldown = 4f;
        private const float SwitchCandidateMeters = 4f;
        private const float SwitchExcursionSeconds = 2.5f;
        private float _gfDemandSwitchAt = -99f;

        private void MaybeDemandSwitch(Mission m, bool managed)
        {
            // DISABLED (user directive, ai138): the excursion demand bypassed every
            // planner stability rule (it force-sets JointPick), deliberately created
            // 2v1 piles in a fight whose correct shape is stable unique pairs, and
            // the anti-pile peel then yanked the teammate -- the mirror demand fired
            // back and the assignments rotated forever (77 demand events in one
            // arena round; the 36-second stretch with ZERO demands was perfectly
            // stable). A coordinated quick-2v1 is a 4-AI manoeuvre anyway: when one
            // of the fighters is the player (3 AI in the 2v2) there is nobody to
            // coordinate with, so it must never fire there either. Re-enable only
            // as a planner-level rule with fixed-point analysis, and never when the
            // player is one of the fighters involved.
            if (!SwitchDemandEnabled) return;
            if (!managed || m == null || _gfPair == null || !CombatLive(_gfPair)) return;
            float now = _brainClock;
            if (now - _gfDemandSwitchAt < SwitchDemandCooldown) return;
            // Why the demand is not firing must be visible, or a silent gate looks
            // like a dead feature. One bounded line per stall reason.
            if (now >= _gfSwDiagAt)
            {
                _gfSwDiagAt = now + 3f;
                string stall = SwitchStallReason(m);
                if (stall != null && _gfSwDiagCount < MaxGfSwDiagLogs)
                {
                    _gfSwDiagCount++;
                    CombatAiLog.Log($"[GFSW] Agent #{Agent.Index}: no demand ({stall})");
                }
            }

            // Our own swing must not be interrupted, and the target has to be
            // actually holding a block for the switch to be worth anything.
            Agent.ActionStage own = Agent.GetCurrentActionStage(1);
            if (own == Agent.ActionStage.AttackReady || own == Agent.ActionStage.AttackQuickReady
                || own == Agent.ActionStage.AttackRelease) return;
            Agent.ActionStage theirs = _gfPair.GetCurrentActionStage(1);
            bool blocking = theirs == Agent.ActionStage.Defend || theirs == Agent.ActionStage.DefendParry;
            if (!blocking) return;
            // The enemy-targeting-me rule governs the PRIMARY pick (the planner).
            // An explicit FSM switch demand is allowed to leave even an attacker:
            // that is the whole point of a demanded excursion, and it returns.


            List<int> candidates = ManagedChargeTargeting.CandidatesFor(Agent.Index, 3);
            if (candidates.Count == 0) return;
            Vec2 primaryPos = _gfPair.Position.AsVec2;
            foreach (int id in candidates)
            {
                Agent candidate = null;
                foreach (Agent a in m.Agents)
                    if (a != null && a.Index == id) { candidate = a; break; }
                if (candidate == null || !candidate.IsActive() || candidate.Health <= 0f) continue;
                float toPrimary = (candidate.Position.AsVec2 - primaryPos).Length;
                float toMe = (candidate.Position.AsVec2 - Agent.Position.AsVec2).Length;
                if (toPrimary > SwitchCandidateMeters || toMe > 6f) continue;
                // The point of the demand is a QUICK 2v1: join a teammate's fight
                // for a moment, land a hit, come back. So the candidate must be an
                // enemy a teammate is already on - a free enemy is not a 2v1.
                int claims = 0;
                foreach (Agent mate in m.Agents)
                {
                    if (mate == null || mate == Agent || !CombatLive(mate) || mate.Team != Agent.Team) continue;
                    Agent mateTarget = null;
                    try { mateTarget = mate.GetTargetAgent(); } catch (Exception) { }
                    if (ReferenceEquals(mateTarget, candidate)) claims++;
                }
                if (claims == 0) continue;
                if (!ManagedChargeTargeting.RequestSwitchFor(Agent.Index, id, SwitchExcursionSeconds)) continue;
                _gfDemandSwitchAt = now;
                if (_cavEscLogCount < MaxCavEscLogs)
                {
                    _cavEscLogCount++;
                    CombatAiLog.Log($"[GFSW] Agent #{Agent.Index}: primary #{_gfPair.Index} blocking -> #{id} " +
                        $"for {SwitchExcursionSeconds:F1}s (toPrimary={toPrimary:F1} toMe={toMe:F1})");
                }
                return;
            }
        }

        private Agent ResolveGroupPair(Mission m)
        {
            Agent best = null;
            float bd = float.MaxValue;
            foreach (Agent a in m.Agents)
            {
                if (!CombatLive(a) || a == Agent || !a.IsHuman || !Agent.IsEnemyOf(a))
                    continue;
                float d = Agent.Position.DistanceSquared(a.Position);
                if (d < bd) { bd = d; best = a; }
            }
            return best;
        }

        private float _thTestLogAt;
        private int _thTestLastWant = -2;
        private int _thTestLines;
        private bool DriveTargetHookTest()
        {
            bool managed = ManagedChargeTargeting.ManagedScope(Agent.Mission);
            // Managed scope: the drive NEVER owns the agent. ai27 proved the
            // fighters (IsAIControlled=true, unlike the audience) passed this
            // gate, hit "return true" below, and DrivePerFrameCore returned
            // before ComputeDesiredFlag - the FSM body never ran for them.
            // Returning false here sends every managed agent down the flag
            // path, where ComputeGroupPairFlag runs the duel FSM.
            if (managed || !CombatAiState.TargetHookTest || !CombatAiState.GroupFightMode || !CombatAiState.GroupFree
                || GroupLineup.Phase != GroupLineup.Ph.Fight || !Agent.IsAIControlled || !Agent.IsHuman
                || Agent.HasMount || !IsEligibleForTestModes())
            {
                if (_targetHookTestNative)
                {
                    NativeTargetScoring.SetTestDemand(Agent.Index, -1);
                    _targetHookTestNative = false;
                }
                return false;
            }
            if (!_targetHookTestNative)
            {
                _targetHookTestNative = true;
                _thTestLogAt = -1f;
                _thTestLastWant = -2;
                _thTestLines = 0;
                if (_steerRegistered)
                {
                    NativeSteerOverride.Unregister(_steerChan);
                    _steerRegistered = false;
                }
                _steerGroup = false;
                if (_gfDemandSet) NativeTargetScoring.ClearFsmDemand(Agent.Index);
                _gfDemandSet = false;
                _gfDemandHold = null;
                _gfLayerActive = _gfDefenderActive = _gfLookValid = _gfLookInit = _gfRigged = _gfTranslating = false;
                _gfHookMode = false;
                _gfPair = _forcedDuelTarget = _duelTarget = null;
                _duelState = DuelState.Approach;
                _handOffToNative = _freeTargetActive = _freeMarked = _freeStance = false;
                NativeTargetGuard.UnmarkReleased(Agent);
                SetAutoTargeting(true);
                if (_targetFrameSet)
                {
                    Agent.ClearTargetFrame();
                    Agent.DisableScriptedMovement();
                    _targetFrameSet = false;
                }
                TorsoMoveCleanup();
                if (_driveSpeedScaled || _dodgeSpeedRaised)
                {
                    Agent.SetMaximumSpeedLimit(-1f, isMultiplier: false);
                    _driveSpeedScaled = _dodgeSpeedRaised = false;
                }
                if (_drivingMovementFlags) Agent.MovementFlags = Agent.MovementControlFlag.None;
                _drivingMovementFlags = _nativeLocoWindow = false;
                _desiredMovementFlag = Agent.MovementControlFlag.None;
            }
            if (managed || NativeTargetScoring.SpreadJoinTest) return true;
            var m = Agent.Mission;
            bool armed = CombatAiState.GroupNativeTarget && CombatAiState.GfTargetHook && NativeTargetScoring.EnsureArmed();
            if (NativeTargetScoring.SpreadTest)
            {
                bool ready = armed && NativeTargetScoring.EnsureSpreadReady();
                if (ready && NativeTargetScoring.SpreadEvaluatorTest) ready = NativeTargetTrace.EnsureSpreadEvaluatorArmed();
                if (ready && NativeTargetScoring.SpreadPathTest) ready = NativeTargetTrace.EnsureSpreadPathArmed();
                NativeTargetScoring.SetTestDemand(Agent.Index, ready ? NativeTargetScoring.SpreadParticipant : -1);
                if (_thTestLines < 80 && (_thTestLastWant != NativeTargetScoring.SpreadParticipant || m.CurrentTime >= _thTestLogAt))
                {
                    _thTestLines++;
                    _thTestLastWant = NativeTargetScoring.SpreadParticipant;
                    _thTestLogAt = m.CurrentTime + 0.5f;
                    int target = Agent.GetTargetAgent()?.Index ?? -1;
                    CombatAiLog.Log($"[THSPREADLOCK] agent=#{Agent.Index} team={Agent.Team?.TeamIndex} active=#{target} armed={(ready ? 1 : 0)}");
                }
                return true;
            }
            if (armed) NativeTargetTrace.EnsureArmed();
            int want = armed ? PickTestVictim(Agent, m)?.Index ?? -1 : -1;
            NativeTargetScoring.SetTestDemand(Agent.Index, want);
            if (_thTestLines < 80 && (_thTestLastWant != want || m.CurrentTime >= _thTestLogAt))
            {
                _thTestLines++;
                _thTestLastWant = want;
                _thTestLogAt = m.CurrentTime + 0.5f;
                int target = Agent.GetTargetAgent()?.Index ?? -1;
                CombatAiLog.Log($"[THLOCK] agent=#{Agent.Index} team={Agent.Team?.TeamIndex} want=#{want} active=#{target} armed={(armed ? 1 : 0)}");
            }
            return true;
        }

        // ---- targethooktest victim pick ----------------------------------
        // The lowest-index alive AI-controlled rostered participant on a
        // DIFFERENT team than the scorer. Deterministic and stable: while
        // that agent lives every scorer on the opposing team resolves the
        // same victim; on death the next-lowest index takes over (the demand
        // table entry just moves -- native does the retarget). Selection is
        // test configuration only; enforcement is entirely inside the native
        // score detour. [THTEST] lines log victim changes per team (bounded).
        private static readonly System.Collections.Generic.Dictionary<Team, int> _testVictimLog =
            new System.Collections.Generic.Dictionary<Team, int>(4);
        private static readonly System.Collections.Generic.Dictionary<Team, int> _testVictim =
            new System.Collections.Generic.Dictionary<Team, int>(4);
        private static readonly System.Collections.Generic.Dictionary<Team, float> _testVictimSince =
            new System.Collections.Generic.Dictionary<Team, float>(4);

        // STICKY victim (fix): remember the current victim per team and only
        // roll forward when it is CONFIRMED gone -- agent dead, not active,
        // or missing from the mission for a full ConfirmedGoneSeconds. A
        // single-frame flicker (knockdown ragdoll, IsActive blip) no longer
        // abandons a live victim, and the pick never rolls backward.
        private const float ConfirmedGoneSeconds = 1.5f;

        private static Agent PickTestVictim(Agent self, Mission m)
        {
            if (self == null || m == null)
                return null;
            Team myTeam = self.Team;
            if (myTeam == null)
                return null;
            bool rostered = CombatAiState.ArenaRoster != null && CombatAiState.ArenaRoster.Count > 0;
            // resolve the agent for an index (agent list walk -- tiny roster)
            Agent OfIndex(int idx)
            {
                if (idx < 0) return null;
                foreach (Agent a in m.Agents)
                    if (a != null && a.Index == idx) return a;
                return null;
            }
            Agent cur = null;
            int curIdx;
            float now = m.CurrentTime;
            if (_testVictim.TryGetValue(myTeam, out curIdx))
                cur = OfIndex(curIdx);
            if (cur != null)
            {
                bool alive = cur.IsActive() && cur.IsHuman && cur.Health > 0f && cur.IsAIControlled
                    && cur.Team != null && cur.Team != myTeam
                    && (!rostered || CombatAiState.ArenaRoster.Contains(curIdx));
                if (!alive)
                {
                    float since;
                    if (!_testVictimSince.TryGetValue(myTeam, out since))
                        _testVictimSince[myTeam] = now;
                    if (now - since >= ConfirmedGoneSeconds)
                        cur = null;   // confirmed gone: allow a roll
                    // else: keep demanding the flickering victim for now
                }
                else
                    _testVictimSince.Remove(myTeam);
            }
            if (cur == null)
            {
                Agent best = null;
                foreach (Agent a in m.Agents)
                {
                    if (a == null || !a.IsActive() || !a.IsHuman || a.Health <= 0f || !a.IsAIControlled)
                        continue;
                    if (a.Team == null || a.Team == myTeam)
                        continue;
                    if (rostered && !CombatAiState.ArenaRoster.Contains(a.Index))
                        continue;
                    if (best == null || a.Index < best.Index)
                        best = a;
                }
                if (best != null)
                {
                    _testVictim[myTeam] = best.Index;
                    _testVictimSince.Remove(myTeam);
                }
            }
            curIdx = _testVictim.ContainsKey(myTeam) ? _testVictim[myTeam] : -1;
            if (curIdx >= 0)
            {
                int prev;
                if (!_testVictimLog.TryGetValue(myTeam, out prev) || prev != curIdx)
                {
                    _testVictimLog[myTeam] = curIdx;
                    if (_testVictimLog.Count > 8)
                        _testVictimLog.Clear();
                    CombatAiLog.Log($"[THTEST] team{(myTeam == null ? "?" : myTeam.TeamIndex.ToString())} victim=#" +
                        $"{curIdx} -- every enemy scorer demands this agent through the native detour");
                }
            }
            return OfIndex(curIdx);
        }

        // Pair march (research 11 avoidance model): dir = at the pair; the
        // wall probe (WallFree = fit-probe + boundary, NO body cap) still
        // vetoes real walls; a BODY inside the ~30deg command cone produces
        // a latched ~55deg sidestep on the freer side instead of a veto, and
        // the pair itself never counts as a blocker (bodyD < pd - 0.35).
        private const float MarchSideAngle = 0.96f;   // ~55 deg
        private int _gpairSide;
        private float _rigStuckLastAt = -99f;       // 4w [STUCK] per-agent rate limit
        private bool _pairWantsMove;
        private float _gpairSideUntil = -99f, _gpairWall = -1f, _gpairBody = -1f;

        private Vec2 PairMarchGoal(Vec2 toP, float pd, float reach)
        {
            _gpairWall = -1f; _gpairBody = -1f;
            // _pairWantsMove: is the march TRYING to move (vs the in-band
            // stop)? The escape layer keys on it -- an intentional band
            // Zero must not look like a wall pocket.
            _pairWantsMove = false;
            if (pd < 0.0001f) { _gpairSide = 0; return Vec2.Zero; }
            Vec2 dir = new Vec2(toP.x / pd, toP.y / pd);
            if (pd <= reach * 0.95f) { _gpairSide = 0; return Vec2.Zero; }
            _pairWantsMove = true;
            float mag = pd < reach * 1.6f ? 0.6f : 1f;   // taper the last stretch
            return MarchAvoid(dir, mag, pd);
        }

        // The shared avoidance tail of the march: wall veto, then a friendly
        // body inside the command cone (closer than the destination) produces
        // a latched ~55deg sidestep on the freer side instead of a veto.
        // pdGoal = distance to the destination the march is driving at.
        private Vec2 MarchAvoid(Vec2 dir, float mag, float pdGoal)
        {
            _gpairWall = _clear.WallFree(Agent, dir, _brainClock);
            if (_gpairWall < 0.30f)
            {
                // research/30 spatial awareness (spar clearance reused): a wall
                // ahead is sidestepped around (rotated free-direction pick)
                // instead of stopping the march dead.
                Vec2 wallEsc = PickWallSide(dir);
                if (wallEsc.LengthSquared > 0.0001f)
                {
                    _pairWantsMove = true;
                    return new Vec2(wallEsc.x * mag, wallEsc.y * mag);
                }
                _gpairSide = 0;
                return Vec2.Zero;
            }
            // Native occupancy rule (research 13 sec.4): enemy bodies never
            // veto a goal -- only NON-hostile bodies do. Friendlies get
            // sidesteps; enemies are pushed through (it's a melee).
            float bodyD = _clear.NearestAgentInDir(Agent, dir, nonEnemiesOnly: true);
            _gpairBody = bodyD;
            bool bodyAhead = bodyD > 0f && bodyD < pdGoal - 0.35f;
            bool stuckBlocked = _clear.Watch.IsBlocked(dir, _brainClock);
            if (!bodyAhead && !stuckBlocked)
            {
                _gpairSide = 0;
                return new Vec2(dir.x * mag, dir.y * mag);
            }
            if (_gpairSide == 0 || _brainClock >= _gpairSideUntil)
                _gpairSide = PickMarchSide(dir);
            _gpairSideUntil = _brainClock + 0.7f;
            Vec2 esc = RotDir(dir, _gpairSide * MarchSideAngle);
            if (_clear.WallFree(Agent, esc, _brainClock) >= 0.30f)
                return new Vec2(esc.x * mag, esc.y * mag);
            esc = RotDir(dir, -_gpairSide * MarchSideAngle);
            if (_clear.WallFree(Agent, esc, _brainClock) >= 0.30f)
            {
                _gpairSide = -_gpairSide;
                return new Vec2(esc.x * mag, esc.y * mag);
            }
            return Vec2.Zero;
        }

        // Native-shaped charge movement (research 28, decoded from Retail
        // 1.4.5 steer_submit_chase 6c46a0): there is NO slot ring in native
        // charge -- the goal is a STANDOFF-ORBIT point around the victim.
        // Far: intercept-lead chase straight at the victim. Close: the goal
        // is victimPos + velocityLead - orbitDir * standoff, where orbitDir
        // is a persistent per-agent vector re-rotated by a random +-45deg
        // every ~1.6s (the native xorshift/timer mechanism at pathObj+0x11e0)
        // -- fighters never stand statue-still, they keep drifting around the
        // victim. Standoff widens when the victim is mid-swing (back off the
        // arc), tightens when the victim is crowded (press the distracted).
        //
        // research 29 movement layer (user spec): agents advance TOGETHER,
        // roughly in line -- the far chase is blended toward the group
        // forward with a bounded depth-alignment + lateral-spacing cohesion
        // term (position is a preference, never a constraint). When the
        // lines meet both sides hover at 1.5-2x reach and dart in to strike
        // range and back out on a jittered rhythm ("moves back and forth so
        // they can quickly come in combat range and attack"). The band/dart
        // cycle only changes the STANDOFF radius of the same orbit goal.
        private const float NmCloseGate = 3.0f;        // x reach: far->close transition
        private const float NmLeadFar = 0.4f;          // intercept lead seconds, far phase
        private const float NmLeadClose = 0.25f;       // lead seconds, close phase
        private const float NmStandoffBase = 0.85f;    // x reach
        private const float NmStandoffAtk = 0.5f;      // +x reach when victim mid-attack
        private const float NmStandoffCrowd = 0.8f;    // x when victim crowded
        private const float NmStandoffFloor = 0.55f;   // x reach minimum
        private const float NmReroll = 1.6f;           // orbit re-roll base seconds
        private const float NmOrbitMaxRot = 0.785398f; // +-45 deg per re-roll (native constant)
        private const float NmArriveIn = 0.3f, NmArriveOut = 0.45f;
        // research 29 advance cohesion (step 1)
        private const float NmCohesionRange = 6.0f;    // neighbour scan radius (m)
        private const float NmDepthDead = 0.75f;       // depth dead zone (m): inside = no correction
        private const float NmSpacingDist = 1.6f;      // lateral spacing repulsion radius (m)
        private const float NmSpacingGain = 0.55f;     // lateral push scale
        // ai141: line spread -- the dense spawn cluster (20 agents in ~4 m) had
        // no lateral spread at all, so the teams advanced as columns and merged
        // into one blob. A soft, order-preserving line: rank along the lateral
        // axis -> desired lateral offset from the team centroid.
        private const float NmLineSpacing = 1.15f;     // metres between line neighbours
        private const float NmLineMaxWidth = 14f;      // line width cap (adaptive spacing below)
        private const float NmLineGain = 0.5f;         // lateral correction per metre of error
        private const float NmLinePushMax = 0.9f;      // lateral push cap (relative to unit dir)
        private const float NmChaseFar = 0.35f;        // chase weight far away (rest = group forward)
        private const float NmChaseMax = 0.85f;        // chase weight cap at the gate (formation weight floor)
        private const float NmBlendSpanR = 4.0f;       // x reach: blend span above closeGate
        // research 29 line band + dart (step 2)
        private const float NmBandBase = 1.75f;        // x reach: line staging band centre (1.5-2.0)
        private const float NmBandSwing = 0.25f;       // +x reach band widening when victim mid-swing
        private const float NmDartMax = 2.2f;          // max dart-in seconds
        private const float NmDartWaitMin = 0.8f, NmDartWaitMax = 2.0f;
        private const float NmWallPush = 0.6f;         // research 30: standoff goal push away from a wall (m)

        private Vec2 _nmOrbit;
        private float _nmRerollAt = -99f;
        private bool _nmArrived;
        private int _nmOrbitVictim = -1;
        private readonly System.Collections.Generic.List<int> _nmAtkList = new System.Collections.Generic.List<int>(8);
        private float _nmStandoffLast;   // diagnostics
        private float _nmNextDartAt = -99f;
        private bool _nmDarting;
        private float _nmDartAt;
        private int _nmDartVictim = -1;
        private bool _nmReturningToLine;
        private float _nmLogAt = -99f;
        private static int _nmLogCount;
        private const int MaxNmLogs = 1200;

        private Vec2 NativeMarchGoal(Vec2 toP, float pd, float reach, Agent victim)
        {
            _gpairWall = -1f; _gpairBody = -1f;
            _pairWantsMove = false;
            if (pd < 0.0001f || !CombatLive(victim)) { _gpairSide = 0; return Vec2.Zero; }
            Vec2 pos = Agent.Position.AsVec2;
            Vec2 vPos = victim.Position.AsVec2;
            Vec2 vVel = victim.GetCurrentVelocity();
            float closeGate = reach * NmCloseGate;
            bool inSwing = CommitmentActionInFlight;
            bool hasLine = ManagedChargeTargeting.TryGetGroupFrame(Agent, out ManagedGroupTactics.Frame line);
            bool immediate = ManagedChargeTargeting.IsImmediateThreat(Agent, victim, pd, reach);
            var contact = new ManagedGroupTactics.Point(vPos.x, vPos.y);

            _nmReturningToLine = hasLine && !inSwing && !immediate
                && (line.Rejoining || !line.AllowsTarget(contact, reach, false));
            if (_nmReturningToLine) return NmRejoinLine(line, pos);

            if (pd > closeGate)
            {
                // FAR (research 29 step 1): advance WITH the group. The
                // research-28 straight chase is blended toward the group
                // forward direction (line push) and returns to full chase as
                // the fighter closes to the gate.
                Vec2 aim = new Vec2(vPos.x + vVel.x * NmLeadFar - pos.x,
                                    vPos.y + vVel.y * NmLeadFar - pos.y);
                float ad = aim.Length;
                if (ad < 0.0001f) { _gpairSide = 0; return Vec2.Zero; }
                Vec2 chase = new Vec2(aim.x / ad, aim.y / ad);
                Vec2 dir = chase;
                float speed = 1f;
                float align = 0f;
                Vec2 fwd = hasLine ? new Vec2(line.Forward.X, line.Forward.Y) : NmGroupForward();
                if (fwd.LengthSquared > 0.25f)
                {
                    float t = MathF.Min(1f, MathF.Max(0f, (pd - closeGate) / (reach * NmBlendSpanR)));
                    float wChase = 1f - t * (1f - NmChaseFar);
                    // review 2: keep a little formation weight even at the gate
                    // -- the push must not become pure target-chasing right when
                    // the lines are about to meet.
                    if (wChase > NmChaseMax) wChase = NmChaseMax;
                    Vec2 blend = new Vec2(chase.x * wChase + fwd.x * (1f - wChase),
                                          chase.y * wChase + fwd.y * (1f - wChase));
                    float bl = blend.Length;
                    if (bl > 0.0001f) dir = new Vec2(blend.x / bl, blend.y / bl);
                    if (hasLine && line.Contact)
                    {
                        var ahead = new ManagedGroupTactics.Point(pos.x + dir.x * 2f, pos.y + dir.y * 2f);
                        var goal = line.Constrain(ahead, true, inSwing);
                        Vec2 step = new Vec2(goal.X - pos.x, goal.Y - pos.y);
                        _nmFacingDir = Vec2.Zero;
                        NmSetTact(TacticalState.FrontlineReady, "close-front");
                        if (step.Length > 0.2f)
                        {
                            _pairWantsMove = true;
                            NmNoteLog("front", pd, line.NearestAlly, 0f, 0.65f);
                            return MarchAvoid(FlatUnit(step), 0.65f, step.Length);
                        }
                        return Vec2.Zero;
                    }
                    NmCohesion(fwd, hasLine ? line.Group : -1, out float speedScale, out Vec2 lat, out align);
                    speed = speedScale;
                    if (lat.LengthSquared > 0.0001f)
                    {
                        Vec2 mixed = new Vec2(dir.x + lat.x, dir.y + lat.y);
                        float ml = mixed.Length;
                        if (ml > 0.0001f) dir = new Vec2(mixed.x / ml, mixed.y / ml);
                    }
                }
                _nmFacingDir = fwd.LengthSquared > 0.25f ? fwd : Vec2.Zero;
                NmSetTact(TacticalState.GroupAdvance, "advance");
                _nmArrived = false;
                _pairWantsMove = true;
                NmNoteLog("adv", pd, align, 0f, speed);
                return MarchAvoid(dir, speed, pd);
            }

            // CLOSE (research 28 sec.2b + research 29 step 2): standoff-orbit
            // around the victim, with the standoff driven by the band/dart
            // cycle below.
            if (_nmOrbitVictim != victim.Index || _nmOrbit.LengthSquared < 0.25f)
            {
                _nmOrbitVictim = victim.Index;
                _nmOrbit = new Vec2(toP.x / pd, toP.y / pd);   // hold my current side first
                _nmRerollAt = _brainClock + NmReroll * (0.75f + 0.5f * ((Agent.Index * 37 % 100) / 100f));
            }
            bool victimAttacking = false;
            try
            {
                Agent.ActionStage vst = victim.GetCurrentActionStage(1);
                victimAttacking = vst == Agent.ActionStage.AttackReady
                    || vst == Agent.ActionStage.AttackQuickReady
                    || vst == Agent.ActionStage.AttackRelease;
            }
            catch (System.Exception) { }
            _nmAtkList.Clear();
            int atkN = ManagedChargeTargeting.MatrixAttackersOn(victim.Index, _nmAtkList, 4);

            // Band/dart cycle: hold the 1.5-2x reach band, dart in to strike
            // range on a jittered rhythm (or immediately if the FSM is mid-
            // swing -- an in-flight attack is never abandoned), fight, then
            // back out to the band once the swing resolves to Approach.
            if (_nmDartVictim != victim.Index)
            {
                _nmDartVictim = victim.Index;
                _nmDarting = ManagedSuggestCommit.IsTemporaryTarget(Agent.Index, victim.Index);
                _nmDartAt = _brainClock;
                _nmNextDartAt = _brainClock + NmDartWait();
                _nmArrived = false;
            }
            bool temporaryAttack = ManagedSuggestCommit.IsTemporaryTarget(Agent.Index, victim.Index);
            if (!_nmDarting)
            {
                if (temporaryAttack || inSwing || _brainClock >= _nmNextDartAt)
                {
                    _nmDarting = true;
                    _nmDartAt = _brainClock;
                }
            }
            else if (!temporaryAttack && _brainClock - _nmDartAt >= NmDartMax && _duelState == DuelState.Approach)
            {
                _nmDarting = false;
                _nmNextDartAt = _brainClock + NmDartWait();
            }

            float standoff;
            string phase;
            _nmFacingDir = Vec2.Zero;
            if (_nmDarting)
            {
                // Strike standoff: the decoded native formula (research 28).
                standoff = reach * NmStandoffBase;
                if (victimAttacking) standoff += reach * NmStandoffAtk;
                if (atkN >= 2) standoff *= NmStandoffCrowd;
                float floor = reach * NmStandoffFloor;
                if (standoff < floor) standoff = floor;
                phase = "dart";
                NmSetTact(TacticalState.Engage, "dart");
            }
            else
            {
                // Line band: 1.5-2x reach; widen slightly when the victim swings.
                standoff = reach * NmBandBase;
                if (victimAttacking) standoff += reach * NmBandSwing;
                phase = "band";
                Vec2 forward = hasLine ? new Vec2(line.Forward.X, line.Forward.Y) : NmGroupForward();
                float depth = hasLine ? Vec2.DotProduct(pos, forward) - line.Depth : 0f;
                NmSetTact((hasLine ? depth < -1.8f : NmIsBackline(forward))
                    ? TacticalState.Support : TacticalState.FrontlineReady, "band");
            }

            Vec2 LineGoal(float x, float y)
            {
                if (!hasLine || inSwing || (line.Rejoining && immediate)) return new Vec2(x, y);
                var goal = line.Constrain(new ManagedGroupTactics.Point(x, y), _nmDarting);
                return new Vec2(goal.X, goal.Y);
            }

            // research 30 (review 2): the orbit re-roll is scored against local
            // friendly positioning + walls -- a candidate goal point on top of a
            // teammate (or behind a wall) is penalised, so fighters keep their
            // own lane instead of drifting into a teammate's fight.
            if (_brainClock >= _nmRerollAt)
            {
                float ang = (float)(DuelRng.NextDouble() * 2.0 - 1.0) * NmOrbitMaxRot;
                Vec2 bestOrbit = RotDir(_nmOrbit, ang);
                float bestScore = float.MinValue;
                // review 3b: collect the ally positions + fighting-pair corridor
                // midpoints ONCE per re-roll (was a nested Mission.Agents scan
                // per candidate -- 5x the work).
                NmCollectOrbitContext(pos, out List<Vec2> allyPos, out List<Vec2> corridors);
                for (int ci = -2; ci <= 2; ci++)
                {
                    float offset = ci * 0.392699f;   // +-22.5 deg steps
                    // review 3: keep the candidate rotation inside the native
                    // +-45 deg re-roll range and penalise deviation from the
                    // intended random angle -- unobstructed space picks the
                    // pure random angle (no systematic rotational bias).
                    float rotation = ang + offset;
                    if (rotation > NmOrbitMaxRot) rotation = NmOrbitMaxRot;
                    if (rotation < -NmOrbitMaxRot) rotation = -NmOrbitMaxRot;
                    Vec2 o = RotDir(_nmOrbit, rotation);
                    Vec2 g = LineGoal(vPos.x + vVel.x * NmLeadClose - o.x * standoff,
                                      vPos.y + vVel.y * NmLeadClose - o.y * standoff);
                    float sc = NmOrbitScore(g, pos, allyPos, corridors) - MathF.Abs(offset) * 0.1f;
                    if (sc > bestScore) { bestScore = sc; bestOrbit = o; }
                }
                _nmOrbit = bestOrbit;
                _nmRerollAt = _brainClock + NmReroll * (0.75f + 0.5f * ((Agent.Index * 37 % 100) / 100f));
            }
            _nmStandoffLast = standoff;

            float sx = vPos.x + vVel.x * NmLeadClose - _nmOrbit.x * standoff;
            float sy = vPos.y + vVel.y * NmLeadClose - _nmOrbit.y * standoff;
            Vec2 lineGoal = LineGoal(sx, sy);
            sx = lineGoal.x; sy = lineGoal.y;
            float vx = sx - pos.x, vy = sy - pos.y;
            float d = (float)System.Math.Sqrt(vx * vx + vy * vy);

            // research/30 spatial awareness: the orbit/standoff goal must not sit
            // behind a wall -- if the straight line to the goal is blocked before
            // it, rotate the orbit to the open side (unbounded fit probe).
            if (d > 0.35f)
            {
                float goalReach = _clear.StraightReach(Agent, new Vec2(sx, sy));
                if (goalReach < d - 0.25f)
                {
                    float[] rots = { 0.785398f, -0.785398f, 1.570796f, -1.570796f, 2.356194f, -2.356194f };
                    for (int ri = 0; ri < rots.Length; ri++)
                    {
                        Vec2 o = RotDir(_nmOrbit, rots[ri]);
                        Vec2 candidate = LineGoal(vPos.x + vVel.x * NmLeadClose - o.x * standoff,
                            vPos.y + vVel.y * NmLeadClose - o.y * standoff);
                        float gx = candidate.x, gy = candidate.y;
                        float gd = (float)System.Math.Sqrt((gx - pos.x) * (gx - pos.x) + (gy - pos.y) * (gy - pos.y));
                        if (gd < 0.35f) continue;
                        if (_clear.StraightReach(Agent, new Vec2(gx, gy)) < gd - 0.25f) continue;
                        _nmOrbit = o;
                        sx = gx; sy = gy; vx = sx - pos.x; vy = sy - pos.y; d = gd;
                        break;
                    }
                }
            }
            // research/30: keep the standoff point off the wall (ring + boundary
            // repulsion): a fighter does not hold its fight against a rock/fence.
            Vec2 away = NmWallAway(pos);
            if (away.LengthSquared > 0.0001f)
            {
                sx += away.x * NmWallPush;
                sy += away.y * NmWallPush;
                vx = sx - pos.x; vy = sy - pos.y;
                d = (float)System.Math.Sqrt(vx * vx + vy * vy);
            }

            if (_nmArrived) { if (d > NmArriveOut) _nmArrived = false; }
            else if (d < NmArriveIn) _nmArrived = true;
            if (_nmArrived || d < 0.001f)
            {
                _gpairSide = 0;
                NmNoteLog(phase, pd, 0f, standoff, 0f);
                return Vec2.Zero;
            }

            _pairWantsMove = true;
            float mag = d < 0.9f ? 0.6f : 1f;   // taper into the stand point
            NmNoteLog(phase, pd, 0f, standoff, mag);
            return MarchAvoid(new Vec2(vx / d, vy / d), mag, d + 0.35f);
        }

        private float NmDartWait()
            => NmDartWaitMin + (float)DuelRng.NextDouble() * (NmDartWaitMax - NmDartWaitMin);

        private Vec2 NmRejoinLine(ManagedGroupTactics.Frame line, Vec2 pos)
        {
            _nmFacingDir = Vec2.Zero;
            _nmDartVictim = -1;
            _nmDarting = _nmArrived = false;
            var goal = line.Forward * (line.Depth - 0.8f) + line.Lateral * line.Side;
            Vec2 to = new Vec2(goal.X - pos.x, goal.Y - pos.y);
            float d = to.Length;
            NmSetTact(line.Rejoining ? TacticalState.Regroup : TacticalState.Recover,
                line.Rejoining ? "separated-from-front" : "return-to-front");
            if (d < 0.6f) { _gpairSide = 0; return Vec2.Zero; }
            _pairWantsMove = true;
            float speed = d > 2.5f ? 0.9f : 0.6f;
            NmNoteLog(line.Rejoining ? "rejoin" : "recover", d, line.NearestAlly, 0f, speed);
            return MarchAvoid(to / d, speed, d);
        }

        // research 29: group forward = friendly centroid -> enemy centroid over
        // live human combatants (arena: roster members only -- the arena master
        // and spectators are human too and must not pull the line).
        private Vec2 NmGroupForward()
        {
            Mission m = Agent.Mission;
            if (m == null) return Vec2.Zero;
            bool arena = CombatAiState.ArenaFightActive;
            Vec2 allySum = Vec2.Zero, enemySum = Vec2.Zero;
            int nA = 0, nE = 0;
            foreach (Agent a in m.Agents)
            {
                if (!CombatLive(a) || !a.IsHuman) continue;
                if (arena && !CombatAiState.ArenaRoster.Contains(a.Index)) continue;
                Vec2 p = a.Position.AsVec2;
                if (a == Agent || !Agent.IsEnemyOf(a)) { allySum = new Vec2(allySum.x + p.x, allySum.y + p.y); nA++; }
                else { enemySum = new Vec2(enemySum.x + p.x, enemySum.y + p.y); nE++; }
            }
            if (nA == 0 || nE == 0) return Vec2.Zero;
            Vec2 f = new Vec2(enemySum.x / nE - allySum.x / nA, enemySum.y / nE - allySum.y / nA);
            float l = f.Length;
            return l > 0.001f ? new Vec2(f.x / l, f.y / l) : Vec2.Zero;
        }

        // research 29 step 1: local line alignment + lateral spacing. Position
        // is a preference: a leader is slowed (never pulled backward), a
        // trailer keeps full speed, and a crowding neighbour gets a soft
        // lateral push. Dead zones keep the corrections quiet.
        private void NmCohesion(Vec2 fwd, int group, out float speedScale, out Vec2 lateralPush, out float meanDepth)
        {
            speedScale = 1f; lateralPush = Vec2.Zero; meanDepth = 0f;
            Mission m = Agent.Mission;
            if (m == null) return;
            bool arena = CombatAiState.ArenaFightActive;
            Vec2 pos = Agent.Position.AsVec2;
            Vec2 lat = new Vec2(-fwd.y, fwd.x);

            // team centroid (all live same-team humans)
            Vec2 sum = Vec2.Zero;
            int teamN = 0;
            _nmLineBuf.Clear();
            bool InLocalGroup(Agent a) => a != null && CombatLive(a) && a.IsHuman && !a.HasMount && a.Team == Agent.Team
                && (!arena || CombatAiState.ArenaRoster.Contains(a.Index))
                && (group < 0 || (ManagedChargeTargeting.TryGetGroupFrame(a, out ManagedGroupTactics.Frame other) && other.Group == group));
            foreach (Agent a in m.Agents)
            {
                if (!InLocalGroup(a)) continue;
                sum = new Vec2(sum.x + a.Position.AsVec2.x, sum.y + a.Position.AsVec2.y);
                teamN++;
            }
            if (teamN == 0) return;
            Vec2 centre = new Vec2(sum.x / teamN, sum.y / teamN);
            // ai142 (bug 7): rank = position in ONE sorted list (s, index) -- the
            // old per-agent 0.05 m tolerance comparison was not transitive and
            // could give two agents the same rank.
            foreach (Agent a in m.Agents)
            {
                if (!InLocalGroup(a)) continue;
                float s = Vec2.DotProduct(new Vec2(a.Position.AsVec2.x - centre.x, a.Position.AsVec2.y - centre.y), lat);
                _nmLineBuf.Add((s, a.Index));
            }
            _nmLineBuf.Sort((x, y) => x.s != y.s ? x.s.CompareTo(y.s) : x.id.CompareTo(y.id));
            int rank = 0;
            float myS = 0f;
            for (int li = 0; li < _nmLineBuf.Count; li++)
                if (_nmLineBuf[li].id == Agent.Index) { rank = li; myS = _nmLineBuf[li].s; break; }

            float depthSum = 0f, latPush = 0f;
            int n = 0;
            foreach (Agent a in m.Agents)
            {
                if (a == Agent || !InLocalGroup(a)) continue;
                Vec2 d = new Vec2(a.Position.AsVec2.x - pos.x, a.Position.AsVec2.y - pos.y);
                float dist = d.Length;
                if (dist > NmCohesionRange || dist < 0.01f) continue;
                depthSum += Vec2.DotProduct(d, fwd);   // + = ally ahead of me
                n++;
                if (dist < NmSpacingDist)
                {
                    float latD = Vec2.DotProduct(d, lat);   // + = ally on my left
                    latPush -= (latD >= 0f ? 1f : -1f) * (1f - dist / NmSpacingDist);
                }
            }
            if (n > 0)
            {
                meanDepth = depthSum / n;
                if (meanDepth < -NmDepthDead) speedScale = 0.65f;   // ahead of my line: slow down
            }
            // ai141: LINE SPREAD -- desired lateral offset from the centroid for
            // my rank along the line; the push is bounded and fades as the line
            // fills (no fixed slots -- the rank is derived from current order).
            float spacing = arena ? MathF.Min(NmLineSpacing, NmLineMaxWidth / MathF.Max(1, teamN - 1)) : NmLineSpacing;
            float sDes = (rank - (teamN - 1) * 0.5f) * spacing;
            float lineErr = sDes - myS;
            float linePush = MathF.Max(-NmLinePushMax, MathF.Min(NmLinePushMax, lineErr * NmLineGain));
            if (MathF.Abs(latPush) > 0.001f)
                linePush += MathF.Max(-NmSpacingGain, MathF.Min(NmSpacingGain, latPush * NmSpacingGain));
            if (MathF.Abs(linePush) > 0.001f)
                lateralPush = new Vec2(lat.x * linePush, lat.y * linePush);
        }

        // research 29: no live target -> rejoin the group (nearest ally, else
        // the nearest enemy) instead of standing still.
        // research/30 §4: tactical state layer above the combat FSM (movement
        // intention). Derived from the movement phases; transitions logged.
        private enum TacticalState { None, Regroup, GroupAdvance, FrontlineReady, Engage, Support, Recover }
        private TacticalState _tactState;
        private static int _tactLogCount;
        private const int MaxTactLogs = 500;
        private Vec2 _nmFacingDir;   // advance-phase facing: the group forward

        private void NmSetTact(TacticalState next, string reason)
        {
            if (next == _tactState) return;
            TacticalState prev = _tactState;
            _tactState = next;
            if (_tactLogCount >= MaxTactLogs) return;
            _tactLogCount++;
            CombatAiLog.Log($"[TACT] Agent #{Agent.Index}: {prev} -> {next} reason={reason}");
        }

        // research/30 §13: a fighter behind the team centroid along the group
        // forward is in the back rank (Support / backline behaviour).
        private bool _nmBacklineLatched;
        private readonly System.Collections.Generic.List<(float s, int id)> _nmLineBuf =
            new System.Collections.Generic.List<(float, int)>(32);

        private bool NmIsBackline(Vec2 fwd)
        {
            Mission m = Agent.Mission;
            if (m == null || fwd.LengthSquared < 0.25f) return false;
            bool arena = CombatAiState.ArenaFightActive;
            Vec2 pos = Agent.Position.AsVec2;
            Vec2 sum = Vec2.Zero;
            int n = 0;
            foreach (Agent a in m.Agents)
            {
                if (a == null || !CombatLive(a) || !a.IsHuman || Agent.IsEnemyOf(a)) continue;
                if (arena && !CombatAiState.ArenaRoster.Contains(a.Index)) continue;
                sum = new Vec2(sum.x + a.Position.AsVec2.x, sum.y + a.Position.AsVec2.y);
                n++;
            }
            if (n == 0) return false;
            Vec2 c = new Vec2(sum.x / n, sum.y / n);
            float depth = Vec2.DotProduct(new Vec2(pos.x - c.x, pos.y - c.y), fwd);
            // ai141: hysteresis -- the old single threshold flipped Support <->
            // FrontlineReady every tick as the agent moved around the centroid.
            if (depth < -1.8f) _nmBacklineLatched = true;
            else if (depth > -1.2f) _nmBacklineLatched = false;
            return _nmBacklineLatched;
        }

        private Vec2 NativeRegroupGoal()
        {
            _gpairWall = -1f; _gpairBody = -1f;
            _pairWantsMove = false;
            Mission m = Agent.Mission;
            if (m == null) { _gpairSide = 0; return Vec2.Zero; }
            bool arena = CombatAiState.ArenaFightActive;
            Vec2 pos = Agent.Position.AsVec2;
            _nmFacingDir = Vec2.Zero;
            _nmReturningToLine = false;
            if (ManagedChargeTargeting.TryGetGroupFrame(Agent, out ManagedGroupTactics.Frame line)
                && line.HasAllies && line.Rejoining)
                return NmRejoinLine(line, pos);
            Agent bestAlly = null, bestEnemy = null;
            float bestAD = float.MaxValue, bestED = float.MaxValue;
            int nA = 0;
            foreach (Agent a in m.Agents)
            {
                if (!CombatLive(a) || !a.IsHuman || a == Agent) continue;
                if (arena && !CombatAiState.ArenaRoster.Contains(a.Index)) continue;
                float dist = new Vec2(a.Position.AsVec2.x - pos.x, a.Position.AsVec2.y - pos.y).Length;
                if (Agent.IsEnemyOf(a)) { if (dist < bestED) { bestED = dist; bestEnemy = a; } }
                else
                {
                    if (a.Team != Agent.Team || a.HasMount) continue;
                    if (dist < bestAD) { bestAD = dist; bestAlly = a; }
                    nA++;
                }
            }
            // Support behind a nearby teammate, not inside the team centroid.
            Vec2 goPos;
            float td;
            if (nA > 0)
            {
                Vec2 forward = NmGroupForward();
                if (ManagedChargeTargeting.TryGetMatrixTarget(bestAlly, out Agent opponent))
                    forward = FlatUnit(opponent.Position.AsVec2 - bestAlly.Position.AsVec2);
                if (forward.LengthSquared < 0.01f) forward = bestAlly.LookDirection.AsVec2;
                goPos = bestAlly.Position.AsVec2 - FlatUnit(forward) * 1.6f;
                td = (goPos - pos).Length;
                NmSetTact(td > NmCohesionRange ? TacticalState.Regroup : TacticalState.Support, "no-commitment");
            }
            else if (bestEnemy != null)
            {
                NmSetTact(TacticalState.Support, "no-allies");
                Vec2 away = pos - bestEnemy.Position.AsVec2;
                if (away.Length >= MeleeReach() * 1.75f) return Vec2.Zero;
                goPos = bestEnemy.Position.AsVec2 + FlatUnit(away) * (MeleeReach() * 1.75f);
                td = (goPos - pos).Length;
            }
            else { _gpairSide = 0; return Vec2.Zero; }
            if (td < 0.6f) { _gpairSide = 0; return Vec2.Zero; }
            Vec2 to = new Vec2(goPos.x - pos.x, goPos.y - pos.y);
            _pairWantsMove = true;
            float mag = td > 2.5f ? 1f : 0.6f;
            NmNoteLog("regroup", td, 0f, 0f, mag);
            return MarchAvoid(new Vec2(to.x / td, to.y / td), mag, td);
        }

        private void NmNoteLog(string phase, float pd, float align, float standoff, float speed)
        {
            if (_nmLogCount >= MaxNmLogs || _brainClock - _nmLogAt < 0.75f) return;
            _nmLogAt = _brainClock;
            _nmLogCount++;
            CombatAiLog.Log($"[NMOVE] Agent #{Agent.Index}: phase={phase} dart={(_nmDarting ? 1 : 0)} " +
                $"pd={pd:F2} align={align:F2} standoff={standoff:F2} speed={speed:F2}");
        }

        // research/30: freest rotated direction around a wall ahead (45/90/135/
        // 180 deg) using the clearance probe (walls + bodies + boundary).
        private Vec2 PickWallSide(Vec2 dir)
        {
            float bestFree = 0.6f;
            Vec2 best = Vec2.Zero;
            for (int k = 1; k <= 4; k++)
            {
                float a = k * 0.785398f;
                Vec2 p = RotDir(dir, a);
                float fp = _clear.Free(Agent, p, _brainClock);
                if (fp > bestFree) { bestFree = fp; best = p; }
                Vec2 n = RotDir(dir, -a);
                float fn = _clear.Free(Agent, n, _brainClock);
                if (fn > bestFree) { bestFree = fn; best = n; }
            }
            return best;
        }

        // Point-to-segment distance test (corridor penalty helper).
        private static bool NmSegmentNear(Vec2 a, Vec2 b, Vec2 p, float radius)
        {
            float abx = b.x - a.x, aby = b.y - a.y;
            float apx = p.x - a.x, apy = p.y - a.y;
            float len2 = abx * abx + aby * aby;
            float t = len2 > 0.0001f ? (apx * abx + apy * aby) / len2 : 0f;
            if (t < 0f) t = 0f; else if (t > 1f) t = 1f;
            float cx = a.x + abx * t - p.x, cy = a.y + aby * t - p.y;
            return cx * cx + cy * cy <= radius * radius;
        }

        private readonly List<Vec2> _nmAllyPosBuf = new List<Vec2>(16);
        private readonly List<Vec2> _nmCorridorBuf = new List<Vec2>(8);

        // review 3b: collect the orbit-scoring context once per re-roll: ally
        // positions (teammates) and fighting-pair corridor midpoints (an enemy
        // within 6 m + its nearest ally within 1.8 m).
        private void NmCollectOrbitContext(Vec2 pos, out List<Vec2> allyPos, out List<Vec2> corridors)
        {
            allyPos = _nmAllyPosBuf;
            corridors = _nmCorridorBuf;
            allyPos.Clear();
            corridors.Clear();
            Mission m = Agent.Mission;
            if (m == null) return;
            bool arena = CombatAiState.ArenaFightActive;
            foreach (Agent a in m.Agents)
            {
                if (a == null || a == Agent || !CombatLive(a) || !a.IsHuman || Agent.IsEnemyOf(a)) continue;
                if (arena && !CombatAiState.ArenaRoster.Contains(a.Index)) continue;
                allyPos.Add(a.Position.AsVec2);
            }
            foreach (Agent e in m.Agents)
            {
                if (e == null || !CombatLive(e) || !e.IsHuman || !Agent.IsEnemyOf(e)) continue;
                if (arena && !CombatAiState.ArenaRoster.Contains(e.Index)) continue;
                Vec2 ep = e.Position.AsVec2;
                float ex = ep.x - pos.x, ey = ep.y - pos.y;
                if (ex * ex + ey * ey > 36f) continue;   // only fights near me
                Vec2 bestA = Vec2.Zero;
                float bestD2 = 3.24f;   // 1.8 m
                bool found = false;
                for (int i = 0; i < allyPos.Count; i++)
                {
                    float dx = allyPos[i].x - ep.x, dy = allyPos[i].y - ep.y;
                    float d2 = dx * dx + dy * dy;
                    if (d2 < bestD2) { bestD2 = d2; bestA = allyPos[i]; found = true; }
                }
                if (!found) continue;
                corridors.Add(new Vec2((ep.x + bestA.x) * 0.5f, (ep.y + bestA.y) * 0.5f));
            }
        }

        // research 30 (review 2): score a candidate orbit goal point -- penalty
        // for a teammate standing on it (keep my own lane), for a wall blocking
        // the straight line to it, and for the path crossing a fighting-pair
        // corridor.
        private float NmOrbitScore(Vec2 goal, Vec2 pos, List<Vec2> allyPos, List<Vec2> corridors)
        {
            float score = 0f;
            float gx = goal.x - pos.x, gy = goal.y - pos.y;
            float gd = (float)System.Math.Sqrt(gx * gx + gy * gy);
            if (gd > 0.35f && _clear.StraightReach(Agent, goal) < gd - 0.25f) score -= 1.5f;
            for (int i = 0; i < allyPos.Count; i++)
            {
                float dx = allyPos[i].x - goal.x, dy = allyPos[i].y - goal.y;
                float d2 = dx * dx + dy * dy;
                if (d2 < 0.81f) score -= (0.81f - d2);   // teammate on the goal point
            }
            for (int i = 0; i < corridors.Count; i++)
                if (NmSegmentNear(pos, goal, corridors[i], 0.9f)) score -= 0.6f;
            return score;
        }

        // research/30 spatial awareness: "do not fight against a wall" -- a push
        // direction away from nearby walls (clearance ring) and the mission
        // boundary (BoundaryAwayDir). Zero when nothing is close.
        private Vec2 NmWallAway(Vec2 pos)
        {
            Vec2 push = Vec2.Zero;
            if (_clear.RingReady)
            {
                for (int i = 0; i < 8; i++)
                {
                    float r = _clear.Ring[i];
                    if (r >= 0.9f) continue;
                    Vec2 rd = ClearanceMath.RingDir(i);
                    float w = 0.9f - r;
                    push = new Vec2(push.x - rd.x * w, push.y - rd.y * w);
                }
            }
            if (_clear.BoundaryDist < 1.5f && _clear.BoundaryAwayDir.LengthSquared > 0.0001f)
            {
                float w = (1.5f - _clear.BoundaryDist) * 1.2f;
                push = new Vec2(push.x + _clear.BoundaryAwayDir.x * w, push.y + _clear.BoundaryAwayDir.y * w);
            }
            float l = push.Length;
            return l > 0.05f ? new Vec2(push.x / l, push.y / l) : Vec2.Zero;
        }

        private int PickMarchSide(Vec2 dir)
        {
            float fl = _clear.Free(Agent, RotDir(dir, MarchSideAngle), _brainClock);
            float fr = _clear.Free(Agent, RotDir(dir, -MarchSideAngle), _brainClock);
            return fl > fr + 0.05f ? 1 : fr > fl + 0.05f ? -1 : (Agent.Index & 1) == 0 ? 1 : -1;
        }

        private static Vec2 RotDir(Vec2 d, float ang)
        {
            float c = MathF.Cos(ang), s = MathF.Sin(ang);
            return new Vec2(d.x * c - d.y * s, d.x * s + d.y * c);
        }

        private int _gpairLogCount;
        private float _gpairLastAt = -99f;
        private void GPairLog()
        {
            if (_gpairLogCount >= 300 || _brainClock - _gpairLastAt < 1f) return;
            _gpairLastAt = _brainClock;
            _gpairLogCount++;
            Agent cur = Agent.GetTargetAgent();
            float d = CombatLive(_gfPair) ? (_gfPair.Position.AsVec2 - Agent.Position.AsVec2).Length : -1f;
            CombatAiLog.Log($"[GPAIR] Agent #{Agent.Index}: pair=#{(CombatLive(_gfPair) ? _gfPair.Index.ToString() : "-")} " +
                $"dist={d:F2} kind={_rigPlan.Kind} goal=({_rigGoal.x:F2},{_rigGoal.y:F2}) " +
                $"wall={_gpairWall:F2} body={_gpairBody:F2} side={_gpairSide} " +
                $"lock={(Live(cur) ? "#" + cur.Index : "-")} steer={(_steerRegistered ? 1 : 0)} " +
                $"state={_duelState} timer={_duelTimer:F2}");
        }

        private int _gtnLogCount;
        private float _gtnLastAt = -99f;
        // gtnative diagnostic: is NATIVE the one picking (vs our anchor
        // fallback), and how much the free-look bent the approach.
        private void GTnLog(bool nativePickSeen)
        {
            if (_gtnLogCount >= 400 || _brainClock - _gtnLastAt < 1f) return;
            _gtnLastAt = _brainClock;
            _gtnLogCount++;
            Agent nativePick = null;
            try { nativePick = Agent.GetTargetAgent(); }
            catch { }
            bool nativeLive = CombatLive(nativePick) && Agent.IsEnemyOf(nativePick);
            float d = CombatLive(_gfPair) ? (_gfPair.Position.AsVec2 - Agent.Position.AsVec2).Length : -1f;
            Mission mm = Agent.Mission;
            int n = mm != null && CombatLive(_gfPair) ? AlliesLockedOn(mm, _gfPair) : -1;
            CombatAiLog.Log($"[GTN] Agent #{Agent.Index}: native=#{(nativeLive ? nativePick.Index.ToString() : "-")} " +
                $"using={(nativeLive && _gfPair == nativePick ? "native" : "weight")} " +
                $"pair=#{(CombatLive(_gfPair) ? _gfPair.Index.ToString() : "-")}(d={d:F2}) " +
                $"lookValid={(_gfLookValid ? 1 : 0)} threats={_gfLook.Count} goal=({_rigGoal.x:F2},{_rigGoal.y:F2}) " +
                $"n={n} att={_gfAttOnMe} layer={(_gfLayerActive ? 1 : 0)} " +
                $"reason={_gfLayerReason} xl={(_gfTranslating ? 1 : 0)} state={_duelState}");
        }

        // Copy of the spar rig's surroundings block (SparRig.cs "(4)" section)
        // so the spar defender stays untouched: clearance ring + boundary,
        // wall/path veto over the planner's ranked moves, stuck watchdog,
        // escape burst. applyWallVeto=false for the pair path: PairMarchGoal
        // already owns _rigGoal -- the RigApplyWall candidate scan would
        // re-veto it on the bodies the march is allowed to sidestep around.
        private void GroupSurroundings(Agent primary, bool applyWallVeto = true)
        {
            _clear.Tick(Agent, _brainClock);
            if (!_rigBoundaryDone && _clear.BoundaryDist > 1e30f)
                RigSynthesizeBoundary();
            Vec2 topDir = _rigRankedCount > 0 ? _rigRanked[0].Dir : Vec2.Zero;
            if (applyWallVeto)
                _rigGoal = RigApplyWall();

            Agent.ActionStage os = Agent.GetCurrentActionStage(1);
            bool stuckExempt = os == Agent.ActionStage.AttackRelease
                || DodgeOwnsBody || os == Agent.ActionStage.DefendParry || _handOffToNative;
            if (_clear.Watch.Note(Agent.Position.AsVec2, FlatUnit(_rigGoal), _brainClock, stuckExempt, out Vec2 stuckDir))
            {
                _rigStuckCount++;
                // 4w: cap raised (40->300, the old one hid the real rate) +
                // a 2s per-agent rate limit + the actual blocker evidence:
                // body distances both ways, the clearance boundary, and the
                // raycast diag. Diagnostics only -- no escape changes.
                if (_rigStuckLogCount < 300 && _brainClock - _rigStuckLastAt >= 2f)
                {
                    _rigStuckLastAt = _brainClock;
                    _rigStuckLogCount++;
                    float fb = _clear.NearestAgentInDir(Agent, stuckDir, nonEnemiesOnly: true);
                    float eb = _clear.NearestAgentInDir(Agent, stuckDir, nonEnemiesOnly: false);
                    CombatAiLog.Log($"[STUCK] Agent #{Agent.Index}: (group) pos=({Agent.Position.x:F1},{Agent.Position.y:F1}) " +
                        $"cmd=({stuckDir.x:F2},{stuckDir.y:F2}) minRing={_clear.MinRing():F2} " +
                        $"friend={fb:F2} body={eb:F2} bnd={_clear.BoundaryDist:F1} blk={_clear.Blocker(Agent, stuckDir)}");
                }
            }

            if (_rigGoal.LengthSquared < 0.0001f && topDir.LengthSquared > 0.0001f
                && _rigRankedCount > 0 && _rigRanked[0].Kind != SparRigPlanner.RigMoveKind.None
                && (applyWallVeto || _pairWantsMove))
            {
                if (_rigWallZeroSince < 0f)
                    _rigWallZeroSince = _brainClock;
                else if (_brainClock - _rigWallZeroSince >= 1.0f && _brainClock >= _rigEscapeUntil)
                {
                    Vec2 esc = _clear.Escape(primary != null && CombatLive(primary)
                        ? FlatUnit(Agent.Position.AsVec2 - primary.Position.AsVec2) : topDir);
                    if (esc.LengthSquared > 0.0001f)
                    {
                        _rigEscapeUntil = _brainClock + 0.8f;
                        _rigEscapeDir = esc;
                        _rigEscapes++;
                    }
                    _rigWallZeroSince = _brainClock;
                }
            }
            else if (_rigGoal.LengthSquared > 0.0001f)
                _rigWallZeroSince = -99f;
            if (_brainClock < _rigEscapeUntil
                && _rigEscapeDir.LengthSquared > 0.0001f
                && !_clear.Watch.IsBlocked(_rigEscapeDir, _brainClock))
                _rigGoal = _rigEscapeDir;
        }

        // ---- group versions of the spar brain's two multi-attacker terms ----
        // CLUSTER: another attacker aimed at me is mid-release, or released
        // within SparClusterWindow -> this block is a little less likely.
        // DISTRACTION: another attacker aimed at me is HOLDING a ready attack
        // or feinting (cancel edges in the window) -> my attention is on it,
        // this release lands at lower block chance.
        private readonly Dictionary<int, float> _gfRelEdgeAt = new Dictionary<int, float>(4);
        private readonly HashSet<int> _gfWasRel = new HashSet<int>();

        private void GroupTrackReleaseEdges(Mission m)
        {
            foreach (GroupEngagement.Intent it in _gfIncoming)
            {
                Agent a = GroupEngagement.AgentOf(m, it.Attacker);
                bool rel = CombatLive(a) && a.GetCurrentActionStage(1) == Agent.ActionStage.AttackRelease;
                bool was = _gfWasRel.Contains(it.Attacker);
                if (rel && !was) _gfRelEdgeAt[it.Attacker] = m.CurrentTime;
                if (rel) _gfWasRel.Add(it.Attacker); else _gfWasRel.Remove(it.Attacker);
            }
        }

        private float GroupClusterLogit(Agent releaser)
        {
            if (!GroupUpDownOnly || releaser == null || Agent.Mission == null) return 0f;
            float now = Agent.Mission.CurrentTime;
            foreach (GroupEngagement.Intent it in _gfIncoming)
            {
                if (it.Attacker == releaser.Index) continue;
                Agent a = GroupEngagement.AgentOf(Agent.Mission, it.Attacker);
                if (!CombatLive(a)) continue;
                if (a.GetCurrentActionStage(1) == Agent.ActionStage.AttackRelease
                    || (_gfRelEdgeAt.TryGetValue(it.Attacker, out float at) && now - at <= SparClusterWindow))
                    return SparClusterLogitValue;
            }
            return 0f;
        }

        private float GroupDistractLogit(Agent releaser)
        {
            if (!GroupUpDownOnly || releaser == null || Agent.Mission == null) return 0f;
            foreach (GroupEngagement.Intent it in _gfIncoming)
            {
                if (it.Attacker == releaser.Index) continue;
                Agent a = GroupEngagement.AgentOf(Agent.Mission, it.Attacker);
                if (!CombatLive(a)) continue;
                Agent.ActionStage st = a.GetCurrentActionStage(1);
                if (st == Agent.ActionStage.AttackReady || st == Agent.ActionStage.AttackQuickReady
                    || GroupFeintCancels(a) > 0)
                    return SparDistractLogitValue;
            }
            return 0f;
        }
        private int _grigLogCount;
        private float _grigLastAt = -99f;
        private void GRigLog(float dHome)
        {
            if (_grigLogCount >= 200 || _gfThreats.Count == 0 || _brainClock - _grigLastAt < 1f) return;
            _grigLastAt = _brainClock;
            _grigLogCount++;
            CombatAiLog.Log($"[GRIG] Agent #{Agent.Index}: primary=#{_rigPlan.PrimaryKey} kind={_rigPlan.Kind} " +
                $"spread={_rigPlan.SpreadDeg:F0} goal=({_rigGoal.x:F2},{_rigGoal.y:F2}) homeDist={dHome:F2} " +
                $"ret={(_gfReturning ? 1 : 0)} incoming={_gfIncoming.Count} aim={(CombatLive(_forcedDuelTarget) ? "#" + _forcedDuelTarget.Index : "-")}");
        }
        // Threat set: candidates = live enemies within threat range (player
        // excluded). Score: +100 intent-on-me, +30 swinging, +range-dist,
        // +10 inside facing +/-60. Enemies intent on SOMEONE ELSE are
        // excluded while their intent is younger than GroupBusyIgnoreSeconds
        // (unless that leaves me with zero threats). Membership changes at
        // most every 0.25s, a new intent-on-me forces it now.
        private void UpdateThreats(Mission m)
        {
            Vec2 fw = Agent.GetMovementDirection();
            bool forced = false;
            foreach (GroupEngagement.Intent it in _gfIncoming)
                if (!_gfThreats.Exists(t => t.Index == it.Attacker))
                    forced = true;
            if (!forced && _brainClock - _gfMemberAt < 0.25f && _gfThreats.Count > 0)
            {
                _gfThreats.RemoveAll(t => !CombatLive(t));
                return;
            }
            _gfMemberAt = _brainClock;
            _gfThreats.Clear();
            _gfThreatW.Clear();
            var cand = new List<(Agent a, float s, float d)>(8);
            var busy = new List<(Agent a, float s, float d)>(8);
            foreach (Agent e in m.Agents)
            {
                if (!CombatLive(e) || e == Agent || e.IsMainAgent || !Agent.IsEnemyOf(e))
                    continue;
                float d = (e.Position.AsVec2 - Agent.Position.AsVec2).Length;
                if (d > CombatAiState.GroupThreatRangeMeters) continue;
                float s = CombatAiState.GroupThreatRangeMeters - d;
                bool onMe = _gfIncoming.Exists(it => it.Attacker == e.Index);
                if (onMe) s += 100f;
                Agent.ActionStage st = e.GetCurrentActionStage(1);
                if (st == Agent.ActionStage.AttackReady || st == Agent.ActionStage.AttackQuickReady
                    || st == Agent.ActionStage.AttackRelease)
                    s += 30f;
                if (fw.LengthSquared > 0.0001f)
                {
                    Vec2 to = e.Position.AsVec2 - Agent.Position.AsVec2;
                    float bear = MathF.Abs(MathF.Atan2(fw.x * to.y - fw.y * to.x,
                        fw.x * to.x + fw.y * to.y)) * 57.2958f;
                    if (bear <= 60f) s += 10f;
                }
                // Busy-elsewhere exclusion.
                bool busyElse = false;
                if (GroupEngagement.ClaimOf(m, e.Index, _brainClock, out GroupEngagement.Intent ec)
                    && ec.Victim != Agent.Index && m.CurrentTime - ec.Since < CombatAiState.GroupBusyIgnoreSeconds)
                    busyElse = true;
                if (busyElse) busy.Add((e, s, d)); else cand.Add((e, s, d));
            }
            if (cand.Count == 0) { cand.AddRange(busy); }
            cand.Sort((x, y) => y.s.CompareTo(x.s));
            for (int i = 0; i < cand.Count && i < CombatAiState.GroupMaxThreats; i++)
            {
                _gfThreats.Add(cand[i].a);
                _gfThreatW.Add(cand[i].s);
            }
        }

        // Attack target = any threat that is IN REACH, inside the +/-GroupAttackAimDeg
        // cone of my facing (90 deg default), able to see me, with a CLEAR lane
        // (no friendly or other enemy standing on the line to it). Intent-on-me
        // first, then nearest; a small stickiness stops flip-flopping.
        private Agent PickAttackTarget()
        {
            // A 2v1 defender must not open a swing while a second attacker is
            // already winding up at it: that swing eats the blow. Block instead.
            // Never open a swing into a MasterStrike/clinch window, and hold off
            // entirely while the player is spamming -- that is the window the
            // MasterStrikes module turns our block into a counter.
            if (_brainClock < _gfMsGuardUntil) return null;
            if (_gfDefenderActive && ThreatWindingUpAtMe())
            {
                if (_gfDefLogCount < MaxGfDefLogs)
                {
                    _gfDefLogCount++;
                    CombatAiLog.Log($"[GFDEF] Agent #{Agent.Index}: 2v1 defender holds the swing (attacker winding up)");
                }
                return null;
            }
            Vec2 fw = Agent.GetMovementDirection();
            float reach = MeleeReach();
            Agent best = null; float bs = float.NegativeInfinity;
            foreach (Agent t in _gfThreats)
            {
                if (!CombatLive(t) || IsInMasterStrikeOrClinch(t)) continue;
                Vec2 to = t.Position.AsVec2 - Agent.Position.AsVec2;
                float d = to.Length;
                if (d > reach) continue;
                float bear = fw.LengthSquared > 0.0001f
                    ? MathF.Abs(MathF.Atan2(fw.x * to.y - fw.y * to.x, fw.x * to.x + fw.y * to.y)) * 57.2958f
                    : 0f;
                if (bear > CombatAiState.GroupAttackAimDeg) continue;
                Vec2 tf = DefenderFacing(t);
                Vec2 back = Agent.Position.AsVec2 - t.Position.AsVec2;
                if (tf.LengthSquared > 0.0001f && back.LengthSquared > 0.0001f)
                {
                    float vb = MathF.Abs(MathF.Atan2(tf.x * back.y - tf.y * back.x,
                        tf.x * back.x + tf.y * back.y)) * 57.2958f;
                    if (vb > CombatAiState.GroupAttackViewDeg) continue;
                }
                if (!LaneClear(t)) continue;
                float s = -bear * 0.3f - d * 8f
                    + (_gfIncoming.Exists(it => it.Attacker == t.Index) ? 50f : 0f)
                    + (t == _forcedDuelTarget ? 10f : 0f);
                if (s > bs) { bs = s; best = t; }
            }
            return best;
        }

        // Is any attacker on me already in an attack stage inside striking range?
        private bool ThreatWindingUpAtMe()
        {
            float range = MeleeReach() * 1.6f;
            foreach (Agent a in _gfAtk)
            {
                if (!CombatLive(a) || a == Agent) continue;
                if ((a.Position.AsVec2 - Agent.Position.AsVec2).Length > range) continue;
                Agent.ActionStage st = a.GetCurrentActionStage(1);
                if (st == Agent.ActionStage.AttackReady || st == Agent.ActionStage.AttackQuickReady
                    || st == Agent.ActionStage.AttackRelease) return true;
            }
            return false;
        }

        // No other human (friend OR foe) on the straight line to the target.
        private bool LaneClear(Agent t)
        {
            Vec2 a = Agent.Position.AsVec2, ab = t.Position.AsVec2 - a;
            float len = ab.Length;
            if (len < 0.01f) return true;
            Vec2 u = new Vec2(ab.x / len, ab.y / len);
            foreach (Agent e in Agent.Mission.Agents)
            {
                if (e == Agent || e == t || !e.IsHuman || !CombatLive(e)) continue;
                Vec2 ae = e.Position.AsVec2 - a;
                float proj = ae.x * u.x + ae.y * u.y;
                if (proj < 0.2f || proj > len + 0.1f) continue;
                float perp = MathF.Abs(ae.x * u.y - ae.y * u.x);
                if (perp < (Agent.IsEnemyOf(e) ? 0.4f : 0.55f)) return false;
            }
            return true;
        }

        // Group fighters only swing overhead / thrust (left/right swings clip
        // the shoulder-to-shoulder neighbours).
        private bool GroupAimedAtMe(Agent t)
            => CombatLive(t) && GroupEngagement.ClaimOf(Agent.Mission, t.Index, 0f, out GroupEngagement.Intent ci) && ci.Victim == Agent.Index;

        private bool GroupUpDownOnly => CombatAiState.GroupFightMode && CombatAiState.GroupFree
            && GroupLineup.Phase == GroupLineup.Ph.Fight && _freeTargetActive;
        // Heading for the free driver: weighted bisector of threat dirs with
        // the spar spread rules; primary = highest weight, sticky via the
        // existing _ftPrimary/_ftPrimSwitchAt.
        private float GroupHeadingTarget(Mission m)
        {
            _gfThreats.RemoveAll(t => !CombatLive(t));
            if (_gfThreats.Count == 0)
            {
                Agent near = null; float nd = 64f;
                foreach (Agent e in m.Agents)
                {
                    if (!CombatLive(e) || e == Agent || e.IsMainAgent || !Agent.IsEnemyOf(e)) continue;
                    float d = (e.Position.AsVec2 - Agent.Position.AsVec2).LengthSquared;
                    if (d < nd) { nd = d; near = e; }
                }
                if (near != null)
                {
                    Vec2 to = near.Position.AsVec2 - Agent.Position.AsVec2;
                    return MathF.Atan2(to.y, to.x);
                }
                return _ftHeading.LengthSquared > 0.0001f ? MathF.Atan2(_ftHeading.y, _ftHeading.x) : -999f;
            }
            if (_gfThreats.Count == 1)
            {
                Vec2 to = _gfThreats[0].Position.AsVec2 - Agent.Position.AsVec2;
                return MathF.Atan2(to.y, to.x);
            }
            Vec2 bis = Vec2.Zero; float sw = 0f; Agent top = _gfThreats[0]; float topW = -1f;
            float maxA = -9f;
            var angs = new List<float>(_gfThreats.Count);
            for (int i = 0; i < _gfThreats.Count; i++)
            {
                Agent t = _gfThreats[i];
                Vec2 to = t.Position.AsVec2 - Agent.Position.AsVec2;
                float w = _gfThreatW[i] > 100f ? 2f : _gfThreatW[i] > 30f ? 1.5f : 1f;
                w *= 1f + MathF.Max(0f, 3.2f - to.Length) * 0.05f;
                Vec2 u = FlatUnit(to);
                bis += u * w;
                sw += w;
                angs.Add(MathF.Atan2(u.y, u.x));
                if (w > topW) { topW = w; top = t; }
            }
            for (int i = 0; i < angs.Count; i++)
                for (int j = i + 1; j < angs.Count; j++)
                {
                    float d = MathF.Abs(NormalizeAngle(angs[i] - angs[j])) * 57.2958f;
                    if (d > maxA) maxA = d;
                }
            float spread = maxA > -1f ? maxA : 0f;
            _ftSpread = spread;
            // Sticky primary: cooldown 1.2s between switches.
            if (top != _ftPrimary && _brainClock - _ftPrimSwitchAt >= 1.2f)
            {
                _ftPrimary = top;
                _ftPrimSwitchAt = _brainClock;
            }
            if (!CombatLive(_ftPrimary)) _ftPrimary = top;
            Vec2 pu = FlatUnit(_ftPrimary.Position.AsVec2 - Agent.Position.AsVec2);
            if (spread > 160f) return MathF.Atan2(pu.y, pu.x);
            if (bis.LengthSquared < 0.0001f) return MathF.Atan2(pu.y, pu.x);
            float aBis = MathF.Atan2(bis.y, bis.x);
            if (spread <= 90f) return aBis;
            float aPri = MathF.Atan2(pu.y, pu.x);
            return aBis + NormalizeAngle(aPri - aBis) * ((spread - 90f) / 70f);
        }

        private void GThreatLog(Mission m)
        {
            bool engaged = _gfThreats.Count > 0 || _gfIncoming.Count > 0;
            if (!engaged) return;
            if (_gthreatLogCount < MaxGthreatLogs && _brainClock - _gthreatLastAt >= 1.0f)
            {
                _gthreatLastAt = _brainClock;
                _gthreatLogCount++;
                var sb = new System.Text.StringBuilder(160);
                sb.Append($"[GTHREAT] Agent #{Agent.Index} threats=[");
                for (int i = 0; i < _gfThreats.Count; i++)
                {
                    Agent t = _gfThreats[i];
                    Vec2 to = t.Position.AsVec2 - Agent.Position.AsVec2;
                    bool onMe = _gfIncoming.Exists(it => it.Attacker == t.Index);
                    sb.Append($"{(i > 0 ? "," : "")}#{t.Index}(d={to.Length:F1},i={(onMe ? "Y" : "N")})");
                }
                sb.Append($"] primary=#{(Live(_ftPrimary) ? _ftPrimary.Index : -1)} " +
                    $"spread={_ftSpread:F0} intentOnMe={_gfIncoming.Count} " +
                    $"ret={(_gfReturning ? 1 : 0)} reach={MeleeReach():F2} aim={(CombatLive(_forcedDuelTarget) ? "#" + _forcedDuelTarget.Index : "-")} " +
                    $"state={_duelState} think={_thinkDelay:F2} timer={_duelTimer:F2} lock={Agent.GetTargetAgent()?.Index ?? -1}");
                CombatAiLog.Log(sb.ToString());
            }
        }

        private void GViewSample(Mission m)
        {
            Vec3 lk = Agent.LookDirection;
            if (lk.LengthSquared > 0.0001f)
            {
                float lkDeg = MathF.Atan2(lk.y, lk.x) * 57.2958f;
                foreach (Agent t in _gfThreats)
                {
                    Vec2 to = t.Position.AsVec2 - Agent.Position.AsVec2;
                    if (to.LengthSquared < 0.0001f) continue;
                    float b = MathF.Abs(NormalizeAngle(
                        (MathF.Atan2(to.y, to.x) * 57.2958f - lkDeg) * 0.0174533f)) * 57.2958f;
                    _gfInViewSum += b <= 45f ? 1f : 0f;
                    _gfInViewN++;
                }
            }
            if (_gviewLogCount < MaxGviewLogs && _brainClock - _gviewLastAt >= 2.0f)
            {
                _gviewLastAt = _brainClock;
                _gviewLogCount++;
                CombatAiLog.Log($"[GVIEW] Agent #{Agent.Index}: inView45={(_gfInViewN > 0 ? 100f * _gfInViewSum / _gfInViewN : -1f):F0}% " +
                    $"threats={_gfThreats.Count} claims={GroupEngagement.Count}");
                _gfInViewSum = 0f; _gfInViewN = 0;
            }
        }

        private void GFightLog(Mission m)
        {
            if (_gfightLogCount >= MaxGfightLogs || _brainClock - _gfightLastAt < 5f)
                return;
            _gfightLastAt = _brainClock;
            _gfightLogCount++;
            int liveA = 0, liveB = 0, cov0 = 0, cov1 = 0, cov2 = 0, cov3 = 0;
            foreach (Agent a in m.Agents)
            {
                if (!CombatLive(a) || a.IsMainAgent || !a.IsHuman) continue;
                if (Agent.IsEnemyOf(a)) liveB++; else liveA++;
                int c = GroupEngagement.LiveClaimersOn(m, a.Index, _brainClock);
                if (c == 0) cov0++; else if (c == 1) cov1++; else if (c == 2) cov2++; else cov3++;
            }
            CombatAiLog.Log($"[GFIGHT] t={_brainClock:F0} live={liveA}v{liveB} claims={GroupEngagement.Count} " +
                $"coverage 0/1/2/3={cov0}/{cov1}/{cov2}/{cov3}");
        }
    }
}
