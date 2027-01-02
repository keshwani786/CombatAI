"""Execute production exchange/counter branches with engine stand-ins.

This checks input/state handling, not Bannerlord animation or hit physics.
The working baseline attack states are also compared verbatim, so fixes to
cancellation/defense cannot silently replace the proven feint pipeline.
"""

from pathlib import Path
import subprocess


ROOT = Path(__file__).resolve().parents[1]
BASELINE = "c567da7"


def reference_revision(preferred, *, fallback=None, subject=None):
    result = subprocess.run(
        ["git", "rev-parse", "--verify", f"{preferred}^{{commit}}"],
        cwd=ROOT, text=True, capture_output=True,
    )
    if result.returncode == 0:
        return result.stdout.strip()
    if fallback is not None:
        return reference_revision(fallback)
    if subject is not None:
        result = subprocess.check_output(
            ["git", "log", "-1", "--format=%H", f"--grep=^{subject}$"], cwd=ROOT, text=True,
        ).strip()
        if result:
            return result
    raise RuntimeError(f"Missing reference history for {preferred}; use a full checkout.")


def method(source, signature):
    start = source.index(signature)
    opening = source.index("{", start)
    depth = 1
    end = opening + 1
    while depth:
        depth += (source[end] == "{") - (source[end] == "}")
        end += 1
    return source[start:end]


def main():
    component = (ROOT / "CombatAI/CombatAiOverrideComponent.cs").read_text()
    group = (ROOT / "CombatAI/CombatAiOverrideComponent.GroupFight.cs").read_text()
    brain = (ROOT / "CombatAI/CombatAiOverrideComponent.Brain.cs").read_text()
    baseline_revision = reference_revision(BASELINE, fallback="d24d022")
    baseline = subprocess.check_output(
        ["git", "show", f"{baseline_revision}:CombatAI/CombatAiOverrideComponent.cs"],
        cwd=ROOT, text=True,
    )
    start, end = "                case DuelState.Windup:", "        // Defense decision, made ONCE"
    assert component[component.index(start):component.index(end)] == baseline[baseline.index(start):baseline.index(end)]
    assert method(component, "private void EnterFeintCancel(") == method(baseline, "private void EnterFeintCancel(")
    assert "_managedReleasePending" not in component + group
    checkpoint = reference_revision("51a6102", subject="Checkpoint verified CombatAI feints, counters and 80 percent defense")
    checkpoint_group = subprocess.check_output(
        ["git", "show", f"{checkpoint}:CombatAI/CombatAiOverrideComponent.GroupFight.cs"], cwd=ROOT, text=True,
    )
    facing = method(group, "private Vec2 ManagedCombatFacing(")
    old_facing = method(checkpoint_group, "private Vec2 ManagedCombatFacing(")
    assert facing[facing.index("            Vec2 toTarget"): ] == old_facing[old_facing.index("            Vec2 toTarget"): ]
    for signature in ("private void FollowSwingTarget(", "private bool TryPressureFootwork(",
                      "private bool ApplySpatialFootwork(", "private bool KeepManagedReadyTarget(",
                      "private void ReadManagedAttention("):
        assert method(group, signature) == method(checkpoint_group, signature), signature
    print("Baseline windup, hold, feint, release, recovery and redirect method: identical.", flush=True)

    methods = "\n".join(method(group, signature) for signature in (
        "private Agent.MovementControlFlag ComputeManagedExchange(",
        "private void ManagedAttackReset(",
        "private bool CancelManagedReady(",
        "private bool KeepManagedReadyTarget(",
        "private void ResetManagedAttackAim(",
        "private Vec2 ManagedAttackWatch(",
        "private bool ManagedAttackLaneSafe(",
        "private bool ManagedAttackLineSafe(",
        "private Agent.MovementControlFlag PickManagedAttackDir(",
        "private bool PrepareManagedAttackRelease(",
        "private bool ManagedAttackReleaseAligned(",
    ))
    methods += "\n" + group[group.index("        private bool _managedLateralRelease;"):
                            group.index("        private void ResetManagedAttackAim(")]
    methods += "\n" + "\n".join(method(brain, signature) for signature in (
        "private void TrackSpamSide(",
        "public void NoteSpamSwingResult(",
        "public void TryFireSpamCounter(",
        "private void RefreshManagedReleaseRolls(",
    ))
    # Only the managed arms are under test; legacy duel/spar arms are unchanged.
    roll = method(brain, "private bool GroupReleaseBlockRoll(")
    methods += "\n" + roll[:roll.index("            float script =")] + "return false;\n}"
    latch = method(brain, "private bool SideReleaseRollOk(")
    methods += "\n" + latch[:latch.index("            int idx = sideThreat.Index;")] + "return false;\n}"
    harness = HARNESS.replace("// PRODUCTION METHODS", methods)
    folder = ROOT / "research/tmp/managed_combat_checks"
    folder.mkdir(parents=True, exist_ok=True)
    (folder / "Checks.csproj").write_text(
        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
        '<TargetFramework>net10.0</TargetFramework><NoWarn>CS0649;CS0414</NoWarn>'
        '</PropertyGroup><ItemGroup>'
        f'<Compile Include="{ROOT / "CombatAI/ManagedGroupTactics.cs"}" />'
        f'<Compile Include="{ROOT / "CombatAI/FootMovement.cs"}" />'
        '</ItemGroup></Project>'
    )
    (folder / "Program.cs").write_text(harness)
    subprocess.run(["dotnet", "run", "--project", str(folder / "Checks.csproj")], cwd=ROOT, check=True)


HARNESS = r"""
using System;
using System.Collections.Generic;
using CombatAI;
using Point = CombatAI.ManagedGroupTactics.Point;
using Flags = Agent.MovementControlFlag;

struct Vec2
{
    public float x, y;
    public Vec2(float x, float y) { this.x = x; this.y = y; }
    public float Length => MathF.Sqrt(x*x+y*y);
    public float LengthSquared => x*x+y*y;
    public static Vec2 Zero => default;
    public static Vec2 operator -(Vec2 a, Vec2 b) => new(a.x-b.x,a.y-b.y);
    public static Vec2 operator +(Vec2 a, Vec2 b) => new(a.x+b.x,a.y+b.y);
    public static float DotProduct(Vec2 a, Vec2 b) => a.x*b.x+a.y*b.y;
}
struct Vec3
{
    public float x,y,z;
    public Vec2 AsVec2 => new(x,y);
    public Vec3(float x,float y) { this.x=x;this.y=y;z=0; }
}
class Mission { public readonly List<Agent> Agents = new(); }
class Agent
{
    [Flags] public enum MovementControlFlag
    { None=0,AttackUp=1,AttackDown=2,AttackLeft=4,AttackRight=8,AttackMask=15,DefendUp=16,DefendMask=16,DefendBlock=32 }
    public enum ActionStage { None,AttackReady,AttackQuickReady,AttackRelease,Defend }
    public enum UsageDirection { None,AttackLeft,AttackRight,AttackUp }
    public int Index,Team;
    public bool Alive=true,IsHuman=true,HasMount,IsMainAgent;
    public ActionStage Stage=ActionStage.AttackReady;
    public UsageDirection Direction=UsageDirection.AttackLeft;
    public Vec3 Position;
    public Mission Mission=new();
    public ActionStage GetCurrentActionStage(int channel) => Stage;
    public UsageDirection GetCurrentActionDirection(int channel) => Direction;
    public bool IsEnemyOf(Agent other) => Team!=other.Team;
    public static MovementControlFlag GetDefendMovementFlag()=>MovementControlFlag.DefendUp;
}
enum CombatCollisionResult { StrikeAgent,Blocked,Parried }
static class ManagedChargeTargeting
{
    public static int Cancels;
    public static bool AgentInManagedScope(Agent a,Mission m) => true;
    public static bool TryCancelUnreleasedAttack(Agent a)
    { if(a.Stage==Agent.ActionStage.AttackRelease)return false;Cancels++;return true; }
}
class AgentGroundMap { public readonly LocalFootMap Local=new(); }
static class NativeSteerOverride { public static bool Armed=true; }
static class CombatAiState { public static bool BrainInitiative=true,NativeSteer=true; }
static class CombatAiTune { public static bool SpamEitherSide=true; }
static class FightScript { public static void NoteAiDefensiveEvent(){} }
static class CombatAiLog { public static void Log(string s){} }
static class MasterStrikesBridge
{
    public static int Calls;
    public static bool TryStart(Agent a,Agent p,bool ms,out string what)
    { Calls++;what="MasterStrike";return true; }
}
class Dice
{
    public int Calls;
    public double Next=.1;
    public double NextDouble(){Calls++;return Next;}
}
class Checks
{
    enum DuelState { Approach,Windup,FeintCancel,FeintReady,Release,Recover }
    Agent Agent=new(){Index=1,Team=1};
    Agent _forcedDuelTarget,_duelTarget,_gfPair,_managedReleaseTarget,_managedPressure,Incoming;
    DuelState _duelState=DuelState.Windup,NextState=DuelState.Windup;
    Flags _attackDir=Flags.AttackUp,NextFlags=Flags.AttackUp;
    float _brainClock=1f,_managedAttackAfter,_managedAimUntil,_duelTimer,_duelHoldSeconds;
    float _managedExchangeLogAt=-99f;
    int _managedExchangeLogs,_gblockLogCount;
    const int MaxGblockLogs=200;
    bool _feintPlanned,_releaseBaited,Aimed=true;
    bool _localGroundActive=true,GroupNoFeint;
    readonly AgentGroundMap _groundMap=new();
    GroupPressureContact _pressureContact;
    Vec2 Watch=new(1,0);
    Flags Supported=Flags.AttackMask;
    static readonly Flags[] AttackDirs={Flags.AttackLeft,Flags.AttackRight,Flags.AttackUp,Flags.AttackDown};
    bool ManagedSwingReleased=>Agent.Stage==Agent.ActionStage.AttackRelease;
    bool CommitmentActionInFlight=>_duelState!=DuelState.Approach&&_duelState!=DuelState.Recover;
    float ManagedTempo=>1f;
    string Veto;
    readonly Dice DuelRng=new();
    readonly Dictionary<Agent,bool> _managedReleaseRolls=new();
    readonly List<Agent> _endedManagedReleases=new();
    readonly HashSet<Agent> _managedGuardInputs=new();
    Agent.UsageDirection _spamSideDir;
    int _spamSideHits;
    float _spamSideAt=-99f,_spamCounterUntil;
    bool _spamPrevBlocked,_spamCounterArmed;
    int SpamCount=>3;
    float SpamWindowSeconds=>3f;
    float SpamCounterChance=>.85f;
    const float SpamCounterArmSeconds=1.5f;
    Checks()
    {
        _forcedDuelTarget=_duelTarget=_gfPair=new(){Index=2,Team=2,Position=new(1f,0)};
        Agent.Mission.Agents.AddRange(new[]{Agent,_gfPair});
        ManagedChargeTargeting.Cancels=0;
    }
    bool CombatLive(Agent a)=>a?.Alive==true;
    float MeleeReach()=>1f;
    Vec2 FlatUnit(Vec2 v)=>v.Length>.001f?new(v.x/v.Length,v.y/v.Length):default;
    Vec2 ViewFacingOf(Agent a)=>Aimed?new(1,0):new(0,1);
    Vec2 ManagedCombatFacing(bool useRelease=true)=>Watch;
    Vec2 ManagedPressureOffset()=>_managedPressure!=null?_managedPressure.Position.AsVec2-Agent.Position.AsVec2:default;
    Point ToPoint(Vec2 v)=>new(v.x,v.y);
    Vec2 FromPoint(Point v)=>new(v.X,v.Y);
    bool IsDirectionSupported(Flags f)=>f!=Flags.None&&(f&Supported)==f;
    void LogManagedAttackPolicy(string decision){}
    void EnterFeintCancel(bool first){_attackDir=_managedRedirectDir;_duelState=DuelState.FeintCancel;}
    void EnterApproach(bool reset)=>_duelState=DuelState.Approach;
    void LogManagedExchange(DuelState previous,Flags flags){}
    void NoteManagedGuardInput(Agent a,Flags f){}
    void DecLog(string text){}
    void _defCommittedReset(){}
    void BrainResetState(){}
    bool ManagedGuardThreat(Agent a,bool ready,bool releasing)=>ReferenceEquals(a,Incoming)&&releasing;
    Agent FindSparThreat(Agent excluded)=>ReferenceEquals(Incoming,excluded)?null:Incoming;
    Flags BlockFlagVs(Agent a,Agent.UsageDirection d)=>Flags.DefendUp;
    string ManagedAttackVeto(Agent a,bool starting,bool releasing)=>Veto;
    Flags ComputeDuelFlag(float dt,bool advanceClock)
    { _duelState=NextState;return NextFlags; }
    // PRODUCTION METHODS
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);}
    static void Main()
    {
        var c=new Checks();
        c.NextState=DuelState.FeintCancel;c.NextFlags=Flags.AttackDown|Flags.DefendUp;
        Check(c.ComputeManagedExchange(.016f)==(Flags.AttackDown|Flags.DefendUp)&&ManagedChargeTargeting.Cancels==0,
            "Wrapper cancelled an intentional attack+block feint");
        c.NextState=DuelState.FeintReady;c.NextFlags=Flags.AttackDown;
        Check(c.ComputeManagedExchange(.016f)==Flags.AttackDown&&c._duelState==DuelState.FeintReady,
            "Wrapper replaced the baseline feint re-ready state");
        c=new();c.NextState=DuelState.Approach;c.NextFlags=Flags.None;
        Check((c.ComputeManagedExchange(.016f)&Flags.AttackMask)!=0&&ManagedChargeTargeting.Cancels==0,
            "A missing input tick abandoned a loaded attack");
        c=new();c.NextState=DuelState.Approach;c.NextFlags=Flags.DefendUp;
        Check(c.ComputeManagedExchange(.016f)==Flags.DefendUp&&ManagedChargeTargeting.Cancels==1,
            "A real defensive interruption did not retain its guard");
        c=new();c._forcedDuelTarget.Position=new(10,0);c.NextState=DuelState.Approach;c.NextFlags=Flags.None;
        c.ComputeManagedExchange(.016f);
        Check(ManagedChargeTargeting.Cancels==1,"Lost all reachable opponents but did not cancel");
        c=new();c._forcedDuelTarget.Position=new(10,0);
        var nearby=new Agent{Index=3,Team=2,Position=new(.9f,0)};c.Agent.Mission.Agents.Add(nearby);
        c.ComputeManagedExchange(.016f);
        Check(c._forcedDuelTarget==nearby&&ManagedChargeTargeting.Cancels==0,
            "Discarded a loaded attack despite a reachable alternate");
        c._duelState=DuelState.Release;c._managedAimUntil=1;c._managedReleaseTarget=c._gfPair;
        Check(c.ComputeManagedExchange(.016f)==Flags.None&&c._managedReleaseTarget==nearby,
            "Alignment kept using the unreachable opponent after an allowed range redirect");
        c=new(){NextState=DuelState.Release,NextFlags=Flags.None,Veto="threat-view"};
        for(int i=0;i<300;i++){c._brainClock+=.1f;Check(c.ComputeManagedExchange(.1f)==Flags.AttackUp,"Unsafe release was forced");}
        Check(ManagedChargeTargeting.Cancels==0,"An elapsed ready timer cancelled the attack");
        c.Veto=null;c.Aimed=false;
        c.ComputeManagedExchange(.016f);
        Check(c._duelState==DuelState.Release&&c._managedAimUntil>0,"Baseline release-alignment phase was rewritten");
        c._brainClock+=10;
        Check(c.ComputeManagedExchange(.016f)==Flags.AttackUp&&ManagedChargeTargeting.Cancels==0,
            "Aim timeout cancelled the held swing");
        c.Aimed=true;Check(c.ComputeManagedExchange(.016f)==Flags.None,"Aligned swing did not release");
        c=new(){_duelState=DuelState.Release,_managedAimUntil=1};
        c.Incoming=c._duelTarget;c.Incoming.Stage=Agent.ActionStage.AttackRelease;
        Check(c.ComputeManagedExchange(.016f)==Flags.DefendUp&&ManagedChargeTargeting.Cancels==1,
            "Actual incoming defense failed during baseline alignment");
        c=new();var player=c._duelTarget;player.IsMainAgent=true;player.Stage=Agent.ActionStage.AttackRelease;
        for(int i=0;i<3;i++)
        {
            c._brainClock+=.5f;c.RefreshManagedReleaseRolls();
            Check(c.SideReleaseRollOk(player),"Counter setup block failed");
            int calls=c.DuelRng.Calls;int hits=c._spamSideHits;
            c._brainClock+=.3f;
            Check(c.SideReleaseRollOk(player)&&calls==c.DuelRng.Calls&&hits==c._spamSideHits,
                "Same release rerolled or counted twice toward a MasterStrike");
            c.NoteSpamSwingResult(CombatCollisionResult.Blocked);
            if(i==2)
            {
                Check(c._spamCounterArmed,"Managed defense bypassed MasterStrike tracking");
                c.TryFireSpamCounter(player,CombatCollisionResult.Blocked);
                Check(MasterStrikesBridge.Calls==1,"Confirmed spam block did not invoke the existing bridge");
            }
            player.Stage=Agent.ActionStage.None;c.RefreshManagedReleaseRolls();
            player.Stage=Agent.ActionStage.AttackRelease;
        }
        c=new();c.DuelRng.Next=.9;
        Check(!c.SideReleaseRollOk(c._duelTarget),"A non-release created a defense decision");
        c._duelTarget.Stage=Agent.ActionStage.AttackRelease;
        Check(!c.SideReleaseRollOk(c._duelTarget),"A failed 80% roll passed");
        c.DuelRng.Next=.1;c._brainClock+=1f;
        Check(!c.SideReleaseRollOk(c._duelTarget),"A missed release decision rerolled");
        AttackPolicyChecks();
        Console.WriteLine("Production exchange/counter checks passed: baseline feint forwarding, missing-input persistence, both cancellation exceptions, timeout persistence, real alignment defense, latched odds and MasterStrike bridge.");
    }

    void Ally(float x,float y,float height=0,bool hostile=false)
        =>_groundMap.Local.Observe(90+_groundMap.Local.Occupants.Count,new Point(x,y),height,hostile);
    static Checks OffsetFight()
    {
        var c=new Checks();
        c._duelTarget.Position=new(.643f,.766f);
        c._managedPressure=new Agent{Position=new(1,-1)};
        return c;
    }
    static void AttackPolicyChecks()
    {
        var c=new Checks();
        foreach(var f in AttackDirs)
            Check(c.PickManagedAttackDir(c._duelTarget,f)==f,"Square safe weapon variety was suppressed");
        c.Ally(0,.9f);
        Check(c.PickManagedAttackDir(c._duelTarget,Flags.AttackLeft)==Flags.AttackRight,"Swing selected through a left shoulder ally");
        c.Ally(0,-.9f);
        Check(c.PickManagedAttackDir(c._duelTarget,Flags.AttackLeft)==Flags.AttackUp,"Two occupied shoulders did not leave a vertical line");
        c.Supported=Flags.AttackLeft|Flags.AttackRight|Flags.AttackDown;
        Check(c.PickManagedAttackDir(c._duelTarget,Flags.AttackLeft)==Flags.AttackDown,"Weapon support ignored for a crowded vertical fallback");
        c.Supported=Flags.AttackLeft|Flags.AttackRight;
        Check(c.PickManagedAttackDir(c._duelTarget,Flags.AttackLeft)==Flags.None,"Unsupported Up/Down forced through blocked lateral lanes");
        c=new();c.Ally(.6f,0);
        Check(c.PickManagedAttackDir(c._duelTarget,Flags.AttackUp)==Flags.None,"Friendly directly in the strike corridor was ignored");
        c=new();c.Ally(0,.9f,3);
        Check(c.PickManagedAttackDir(c._duelTarget,Flags.AttackLeft)==Flags.AttackLeft,"Another floor obstructed the swing");
        c=OffsetFight();
        Check(c.PickManagedAttackDir(c._duelTarget,Flags.AttackUp)==Flags.AttackLeft,"Off-axis coverage did not choose the matching lateral attack");
        Check(c.ManagedAttackLineSafe(c._duelTarget,Flags.AttackLeft,c.Watch,out bool lateral)&&lateral,
            "Safe free-camera lateral line was not offered");
        Check(!c.ManagedAttackLineSafe(c._duelTarget,Flags.AttackRight,c.Watch,out _),"Wrong-side free attack was allowed");
        NativeSteerOverride.Armed=false;
        Check(c.PickManagedAttackDir(c._duelTarget,Flags.AttackLeft)==Flags.None,"Free release offered without the facing handoff available");
        NativeSteerOverride.Armed=true;
        CombatAiState.NativeSteer=false;
        Check(c.PickManagedAttackDir(c._duelTarget,Flags.AttackLeft)==Flags.None,"Free release offered while native steering was disabled");
        CombatAiState.NativeSteer=true;
        Check(!c.PrepareManagedAttackRelease(out var flags)&&c._duelState==DuelState.FeintCancel
            &&flags==(Flags.AttackLeft|Flags.DefendUp)&&ManagedChargeTargeting.Cancels==0,
            "Loaded Up did not use the existing attack|block redirect to the safe side");
        c=OffsetFight();c.GroupNoFeint=true;
        Check(!c.PrepareManagedAttackRelease(out flags)&&ManagedChargeTargeting.Cancels==1,"Redirect budget exhaustion forced an unsafe release");
        c=OffsetFight();c.Ally(0,.9f);c.Ally(0,-.9f);
        var original=c._duelTarget;
        Check(!c.PrepareManagedAttackRelease(out flags)&&flags==Flags.None&&c._duelTarget==original
            &&c._forcedDuelTarget==original,"Unsafe watch cancellation changed the target instead of deferring the attack");
        c=OffsetFight();c._attackDir=Flags.AttackLeft;c.NextState=DuelState.Release;c.NextFlags=Flags.None;
        Check(c.ComputeManagedExchange(.016f)==Flags.None&&c._managedLateralRelease
            &&c._managedReleaseLook.x>.99f&&MathF.Abs(c._managedReleaseLook.y)<.01f,
            "Lateral release recentered the watch or failed to keep its release heading");
        c.Agent.Stage=Agent.ActionStage.AttackRelease;c.Ally(0,.9f);
        c.ComputeManagedExchange(.016f);
        Check(ManagedChargeTargeting.Cancels==0&&c._attackDir==Flags.AttackLeft,"A swing already in release was cancelled or redirected");
        c=OffsetFight();c._duelState=DuelState.Release;c._managedAimUntil=1;c.Ally(0,.9f);
        c.Incoming=c._duelTarget;c.Incoming.Stage=Agent.ActionStage.AttackRelease;
        Check(c.ComputeManagedExchange(.016f)==Flags.DefendUp,"Attack safety decision ran ahead of an actual defensive answer");
        c=OffsetFight();c._localGroundActive=false;
        Check(c.PickManagedAttackDir(c._duelTarget,Flags.AttackLeft)==Flags.None,"Unknown friendly lanes were assumed clear");
        Console.WriteLine("Attack policy checks passed: shoulder/corridor allies, vertical weapon fallback, off-axis lateral geometry, real redirect input, unsafe deferral, release heading, defense priority and no in-flight cancellation.");
    }
}
"""


if __name__ == "__main__":
    main()
