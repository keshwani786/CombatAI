using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using EasyHook;

namespace CombatAI
{
    internal static unsafe partial class NativeTargetTrace
    {
        private const int BasicRva = 0x68fe70;
        private const int FaceRva = 0x544790;
        private const int FaceReturnRva = 0x68ff07;
        private const int BasicBudget = 16;
        private static readonly int[] BasicLines = new int[MaxAgents];
        private static LocalHook _basicHook, _faceHook;
        private static BasicFn _basicEntry, _basicOriginal;
        private static FaceFn _faceEntry, _faceOriginal;
        private static long _basicBase;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate float BasicFn(UIntPtr ai, IntPtr candidate, byte usePath, byte defend, IntPtr selfFace, IntPtr distance);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void FaceFn(IntPtr frame, int flags);

        private struct FaceScope
        {
            public bool Capture, Seen, HasFace;
            public int Key;
        }
        [ThreadStatic] private static FaceScope _faceScope;

        // Verify the basic scorer, its rejection branches, the nested face resolver
        // call site, and the resolver entry before enabling the zero-reject trace.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void EnsureBasicArmed()
        {
            try
            {
                NativeTargetGuard.EnsureTextBuffer();
                if (!Match(BasicRva, 0x44,0x88,0x4c,0x24,0x20,0x44,0x88,0x44,0x24,0x18,0x55,0x53,0x57,0x48,0x8d,0xac,0x24,0xf0,0xfe,0xff,0xff)
                    || !Match(0x68fe8c, 0x48,0x8b,0x42,0x20,0x48,0x8b,0xf9,0x48,0x8b,0xda,0x0f,0xb6,0x48,0x40,0x48,0x8b,0x07,0x80,0xe1,0x03,0x4c,0x8b,0x50,0x20,0x41,0x0f,0xb6,0x42,0x40,0x24,0x03,0x3c,0x01,0x75,0x0d,0x83,0xba,0x68,0x05,0,0,0x01,0x75,0x1f,0x3a,0xc8,0x74,0x20)
                    || !Match(0x68fed7, 0x80,0xf9,0x01,0x77,0xe0,0xf7,0x82,0x64,0x05,0,0,0,0,0,0x08,0x75,0xd4)
                    || !Match(0x68ff02, 0xe8,0x89,0x48,0xeb,0xff)
                    || !Match(FaceReturnRva, 0x48,0x8b,0x8d,0x50,0x01,0,0,0x48,0x85,0xc9,0x0f,0x84,0x73,0x1f,0,0,0x48,0x8b,0x46,0x10,0x48,0x85,0xc0,0x0f,0x84,0x66,0x1f,0,0,0x8b,0x80,0x28,0x01,0,0,0x39,0x81,0x28,0x01,0,0,0x0f,0x85,0x54,0x1f,0,0)
                    || !Match(0x691e8a, 0x48,0x8b,0x85,0x58,0x01,0,0,0x0f,0x57,0xc0,0xc7,0,0xca,0xf2,0x49,0x71)
                    || !Match(FaceRva, 0x89,0x54,0x24,0x10,0x53,0x48,0x83,0xec,0x50,0xf3,0x0f,0x10,0x41,0x18,0x48,0x8b,0xd9,0x48,0x8d,0x4c))
                {
                    CombatAiLog.Log("[THNATIVE] zero-score trace unavailable: 1.5.7 byte checks failed.");
                    return;
                }
                IntPtr image = NativeTargetGuard.NativeBase;
                _basicBase = image.ToInt64();
                _basicEntry = Basic;
                _faceEntry = ResolveFace;
                _faceHook = LocalHook.Create(image + FaceRva, _faceEntry, null);
                _basicHook = LocalHook.Create(image + BasicRva, _basicEntry, null);
                _faceOriginal = (FaceFn)Marshal.GetDelegateForFunctionPointer(_faceHook.HookBypassAddress, typeof(FaceFn));
                _basicOriginal = (BasicFn)Marshal.GetDelegateForFunctionPointer(_basicHook.HookBypassAddress, typeof(BasicFn));
                _faceHook.ThreadACL.SetExclusiveACL(Array.Empty<int>());
                _basicHook.ThreadACL.SetExclusiveACL(Array.Empty<int>());
                CombatAiLog.Log("[THNATIVE] armed read-only basic=0x68fe70 face=0x544790");
            }
            catch (Exception ex)
            {
                CombatAiLog.Log($"[THNATIVE] zero-score trace setup incomplete: {ex.Message}; score test unchanged.");
            }
        }

        private static void ResolveFace(IntPtr frame, int flags)
        {
            if (!_faceScope.Capture || frame == IntPtr.Zero)
            {
                _faceOriginal(frame, flags);
                return;
            }
            bool candidateCall = ReturnRva(_basicBase) == FaceReturnRva;
            _faceOriginal(frame, flags);
            if (!candidateCall) return;
            byte* face = *(byte**)((byte*)frame.ToPointer() + 0x10);
            _faceScope.Seen = true;
            _faceScope.HasFace = face != null;
            _faceScope.Key = face == null ? 0 : *(int*)(face + 0x128);
        }

        private static long ReturnRva(long nativeBase)
        {
            try
            {
                IntPtr ret = HookRuntimeInfo.ReturnAddress;
                return ret == IntPtr.Zero ? -1 : ret.ToInt64() - nativeBase;
            }
            catch (Exception) { return -1; }
        }

        private static int Terrain(byte* agent)
        {
            byte* movement = *(byte**)(agent + 0x20);
            return movement == null ? -1 : movement[0x40] & 3;
        }

        private static string Rejection(int selfTerrain, int candTerrain, int candType, uint flags,
            bool selfFace, int selfKey, FaceScope candidateFace, float distance)
        {
            if (distance != 1e30f) return "zero-without-sentinel";
            if (selfTerrain < 0 || candTerrain < 0) return "terrain-unobserved";
            if (selfTerrain != 1) return "scorer-terrain";
            if (candType == 1 ? candTerrain != 1 : candTerrain > 1) return "candidate-terrain";
            if ((flags & 0x8000000) != 0) return "candidate-unreachable-flag";
            if (!selfFace) return "scorer-face-missing";
            if (!candidateFace.Seen) return "candidate-face-unobserved";
            if (!candidateFace.HasFace) return "candidate-face-missing";
            return selfKey != candidateFace.Key ? "nav-keys-mismatch" : "unclassified";
        }

        private static float Basic(UIntPtr ai, IntPtr candidate, byte usePath, byte defend, IntPtr selfFace, IntPtr distance)
        {
            if (!CombatAiState.TargetHookTest || !CombatAiState.GfTargetHook || ai == UIntPtr.Zero || candidate == IntPtr.Zero)
                return _basicOriginal(ai, candidate, usePath, defend, selfFace, distance);
            byte* owner = *(byte**)ai.ToPointer();
            byte* c = (byte*)candidate.ToPointer();
            int idx = owner == null ? -1 : *(int*)(owner + 0x10);
            int want = NativeTargetScoring.ReadTestDemand(idx);
            if (want < 0 || want != *(int*)(c + 0x10) || Volatile.Read(ref BasicLines[idx]) >= BasicBudget)
                return _basicOriginal(ai, candidate, usePath, defend, selfFace, distance);

            int ownTerrain = Terrain(owner), candTerrain = Terrain(c), candType = *(int*)(c + 0x568);
            uint flags = *(uint*)(c + 0x564);
            int selfKey = selfFace == IntPtr.Zero ? 0 : *(int*)((byte*)selfFace.ToPointer() + 0x128);
            FaceScope previous = _faceScope;
            _faceScope = new FaceScope { Capture = true };
            float result;
            FaceScope face;
            try { result = _basicOriginal(ai, candidate, usePath, defend, selfFace, distance); }
            finally { face = _faceScope; _faceScope = previous; }
            if (result != 0f || NativeTargetScoring.ReadTestDemand(idx) != want
                || Interlocked.Increment(ref BasicLines[idx]) > BasicBudget) return result;
            try
            {
                float cost = distance == IntPtr.Zero ? float.NaN : *(float*)distance.ToPointer();
                long caller = ReturnRva(_basicBase);
                string source = caller switch
                {
                    0x68e8d0 => "fill",
                    0x6935bd => "rescore",
                    0x6937f2 => "path-rescore",
                    _ => "other"
                };
                long eval = _scope.Ai == ai && _scope.Want == want ? _scope.Id : 0;
                string why = Rejection(ownTerrain, candTerrain, candType, flags, selfFace != IntPtr.Zero, selfKey, face, cost);
                string resolvedKey = face.Seen ? (face.HasFace ? face.Key.ToString() : "missing") : "unobserved";
                string ownKey = selfFace == IntPtr.Zero ? "missing" : selfKey.ToString();
                CombatAiLog.Log($"[THZERO] agent=#{idx} want=#{want} why={why} distanceOut={cost:G9} " +
                    $"selfTerrain={ownTerrain} candTerrain={candTerrain} candType={candType} candFlags=0x{flags:x} " +
                    $"selfKey={ownKey} candKey={resolvedKey} source={source} ret=0x{caller:x} eval={eval}");
            }
            catch (Exception) { }
            return result;
        }
    }
}
