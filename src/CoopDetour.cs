using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SE2CoopMod;

internal enum CoopPatchStatus
{
    Pending,
    Applied,
    Unsupported,
    Failed
}

internal readonly record struct CoopPatchRecord(string Label, CoopPatchStatus Status, string Detail, IntPtr CodeAddress, bool IsGenericCanon);

/// <summary>
/// Zero-dependency .NET 9 x64 runtime method detouring compatible with ReadyToRun,
/// FixupPrecodes, TieredCompilation, and shared __Canon generic methods.
/// Never overwrites FixupPrecode stubs in CoreCLR's precode slab (avoids 0xC0000005 / 0x80131506).
/// </summary>
internal static class CoopDetour
{
    private const uint PageExecuteReadWrite = 0x40;

    private static readonly HashSet<IntPtr> PatchedAddresses = new();
    private static readonly HashSet<long> KnownPrecodePages = new();
    private static readonly object PatchLock = new();
    private static readonly List<(MethodBase Target, MethodInfo Replacement, string Label, bool IsGenericCanon, IntPtr BodyAddr)> RegisteredPatches = new();
    private static readonly Dictionary<string, CoopPatchRecord> PatchStatuses = new(StringComparer.Ordinal);

    internal static IReadOnlyList<CoopPatchRecord> GetPatchStatuses()
    {
        lock (PatchLock)
        {
            return new List<CoopPatchRecord>(PatchStatuses.Values);
        }
    }

    internal static bool IsAddressPatched(IntPtr address)
    {
        lock (PatchLock)
        {
            return PatchedAddresses.Contains(address);
        }
    }

    private static void RecordStatus(string label, CoopPatchStatus status, string detail, IntPtr codeAddr, bool isGenericCanon)
    {
        lock (PatchLock)
        {
            PatchStatuses[label] = new CoopPatchRecord(label, status, detail, codeAddr, isGenericCanon);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushInstructionCache(IntPtr hProcess, IntPtr lpBaseAddress, UIntPtr dwSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    public static bool PatchMethod(MethodBase target, MethodInfo replacement, string label, Action<string> log)
    {
        RecordStatus(label, CoopPatchStatus.Pending, "initializing", IntPtr.Zero, false);
        try
        {
            RuntimeHelpers.PrepareMethod(target.MethodHandle);
            RuntimeHelpers.PrepareMethod(replacement.MethodHandle);

            IntPtr fp = target.MethodHandle.GetFunctionPointer();
            IntPtr dst = replacement.MethodHandle.GetFunctionPointer();
            if (fp == IntPtr.Zero || dst == IntPtr.Zero)
            {
                RecordStatus(label, CoopPatchStatus.Unsupported, "null function pointer", IntPtr.Zero, false);
                log($"[DETOUR-SKIP] {label}: null function pointer.");
                return false;
            }

            IntPtr codeTarget = ResolvePatchableCodeBody(fp, dst, out string rejectReason);
            if (codeTarget == IntPtr.Zero)
            {
                RecordStatus(label, CoopPatchStatus.Unsupported, rejectReason, IntPtr.Zero, false);
                log($"[DETOUR-SKIP] {label}: {rejectReason}.");
                return false;
            }

            if (fp != codeTarget)
            {
                lock (PatchLock) { KnownPrecodePages.Add(fp.ToInt64() >> 16); }
            }

            WriteAbsoluteJump(codeTarget, dst);
            lock (PatchLock)
            {
                RegisteredPatches.Add((target, replacement, label, false, codeTarget));
                PatchStatuses[label] = new CoopPatchRecord(label, CoopPatchStatus.Applied, $"code=0x{codeTarget.ToInt64():X} -> 0x{dst.ToInt64():X}", codeTarget, false);
            }
            log($"[DETOUR-OK] {label}: code=0x{codeTarget.ToInt64():X} (fp=0x{fp.ToInt64():X}) -> 0x{dst.ToInt64():X}");
            return true;
        }
        catch (Exception ex)
        {
            RecordStatus(label, CoopPatchStatus.Failed, $"{ex.GetType().Name}: {ex.Message}", IntPtr.Zero, false);
            log($"[DETOUR-FAIL] {label}: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Patches the shared __Canon implementation of a generic method instantiated for reference types.
    /// Note: the replacement receives a hidden IntPtr typeContext argument right after 'this' (instance) or as arg0 (static).
    /// </summary>
    public static bool PatchGenericCanon(MethodInfo closedGenericSample, MethodInfo canonReplacement, string label, Action<string> log)
    {
        RecordStatus(label, CoopPatchStatus.Pending, "initializing __Canon", IntPtr.Zero, true);
        try
        {
            RuntimeHelpers.PrepareMethod(closedGenericSample.MethodHandle);
            RuntimeHelpers.PrepareMethod(canonReplacement.MethodHandle);

            IntPtr fp = closedGenericSample.MethodHandle.GetFunctionPointer();
            IntPtr dst = canonReplacement.MethodHandle.GetFunctionPointer();
            if (fp == IntPtr.Zero || dst == IntPtr.Zero)
            {
                RecordStatus(label, CoopPatchStatus.Unsupported, "null function pointer", IntPtr.Zero, true);
                log($"[DETOUR-SKIP] {label}: null function pointer.");
                return false;
            }

            IntPtr canonFp = FindCanonStubTarget(fp);
            if (canonFp == IntPtr.Zero)
            {
                RecordStatus(label, CoopPatchStatus.Unsupported, $"could not resolve __Canon target from 0x{fp.ToInt64():X}", IntPtr.Zero, true);
                log($"[DETOUR-FAIL] {label}: could not resolve __Canon target from 0x{fp.ToInt64():X}.");
                return false;
            }

            IntPtr canonBody = ResolvePatchableCodeBody(canonFp, dst, out string rejectReason);
            if (canonBody == IntPtr.Zero)
            {
                RecordStatus(label, CoopPatchStatus.Unsupported, rejectReason, IntPtr.Zero, true);
                log($"[DETOUR-FAIL] {label}: __Canon {rejectReason}.");
                return false;
            }

            lock (PatchLock)
            {
                KnownPrecodePages.Add(fp.ToInt64() >> 16);
                if (canonFp != canonBody)
                    KnownPrecodePages.Add(canonFp.ToInt64() >> 16);
            }

            WriteAbsoluteJump(canonBody, dst);
            lock (PatchLock)
            {
                RegisteredPatches.Add((closedGenericSample, canonReplacement, label, true, canonBody));
                PatchStatuses[label] = new CoopPatchRecord(label, CoopPatchStatus.Applied, $"code=0x{canonBody.ToInt64():X} -> 0x{dst.ToInt64():X}", canonBody, true);
            }
            log($"[DETOUR-OK] {label} (__Canon): code=0x{canonBody.ToInt64():X} (canonFp=0x{canonFp.ToInt64():X}) -> 0x{dst.ToInt64():X}");
            return true;
        }
        catch (Exception ex)
        {
            RecordStatus(label, CoopPatchStatus.Failed, $"{ex.GetType().Name}: {ex.Message}", IntPtr.Zero, true);
            log($"[DETOUR-FAIL] {label}: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static unsafe IntPtr FindCanonStubTarget(IntPtr precodeOrStub)
    {
        IntPtr stub = FollowRedirect(precodeOrStub);
        if (stub == IntPtr.Zero) stub = precodeOrStub;

        byte* t = (byte*)stub;
        for (int off = 0; off <= 32; off++)
        {
            if (t[off] == 0x48 && t[off + 1] == 0xB8 && t[off + 10] == 0xFF && t[off + 11] == 0xE0)
            {
                return (IntPtr)(*(long*)(t + off + 2));
            }
        }
        return IntPtr.Zero;
    }

    private static unsafe IntPtr ResolvePatchableCodeBody(IntPtr fp) => ResolvePatchableCodeBody(fp, IntPtr.Zero, out _);

    private static unsafe IntPtr ResolvePatchableCodeBody(IntPtr fp, IntPtr expectedDst, out string rejectReason)
    {
        rejectReason = string.Empty;
        IntPtr cur = fp;
        for (int depth = 0; depth < 4; depth++)
        {
            if (expectedDst != IntPtr.Zero && IsAbsoluteJumpTo(cur, expectedDst))
                break;

            IntPtr next = FollowRedirect(cur);
            if (next == IntPtr.Zero || next == cur)
                break;

            // Never follow into a cold FixupPrecode self-tail (+6 bytes)
            if (Math.Abs(next.ToInt64() - cur.ToInt64()) < 64)
            {
                rejectReason = $"cold stub self-tail 0x{cur.ToInt64():X} -> 0x{next.ToInt64():X}";
                return IntPtr.Zero;
            }

            lock (PatchLock)
            {
                KnownPrecodePages.Add(cur.ToInt64() >> 16);
            }
            cur = next;
        }

        bool isPrecodePage;
        lock (PatchLock)
        {
            isPrecodePage = KnownPrecodePages.Contains(cur.ToInt64() >> 16);
        }
        if (isPrecodePage)
        {
            rejectReason = $"address 0x{cur.ToInt64():X} resides on a CoreCLR Precode stub page";
            return IntPtr.Zero;
        }

        // Safety: never overwrite memory inside coreclr.dll itself
        IntPtr clrBase = GetModuleHandle("coreclr.dll");
        if (clrBase != IntPtr.Zero)
        {
            long diff = cur.ToInt64() - clrBase.ToInt64();
            if (diff >= 0 && diff < 16L * 1024L * 1024L)
            {
                rejectReason = $"target 0x{cur.ToInt64():X} falls inside coreclr.dll (base=0x{clrBase.ToInt64():X})";
                return IntPtr.Zero;
            }
        }

        return cur;
    }

    private static unsafe bool IsAbsoluteJumpTo(IntPtr addr, IntPtr target)
    {
        byte* p = (byte*)addr;
        return p[0] == 0x48 && p[1] == 0xB8 && p[10] == 0xFF && p[11] == 0xE0 &&
               (IntPtr)(*(long*)(p + 2)) == target;
    }

    private static unsafe IntPtr FollowRedirect(IntPtr addr)
    {
        byte* p = (byte*)addr;
        // FF 25 <disp32> (FixupPrecode indirect jmp)
        if (p[0] == 0xFF && p[1] == 0x25)
        {
            int disp = *(int*)(p + 2);
            return *(IntPtr*)(p + 6 + disp);
        }
        // E9 <disp32> (jmp rel32)
        if (p[0] == 0xE9)
        {
            int disp = *(int*)(p + 1);
            return (IntPtr)(p + 5 + disp);
        }
        // 48 B8 <imm64> FF E0 (mov rax, imm64; jmp rax stub)
        if (p[0] == 0x48 && p[1] == 0xB8 && p[10] == 0xFF && p[11] == 0xE0)
        {
            return (IntPtr)(*(long*)(p + 2));
        }
        return IntPtr.Zero;
    }

    internal static unsafe void WriteAbsoluteJump(IntPtr src, IntPtr dst)
    {
        if (src == IntPtr.Zero || dst == IntPtr.Zero)
            throw new ArgumentException("Detour addresses must be non-zero.");

        lock (PatchLock)
        {
            if (PatchedAddresses.Contains(src))
                return;

            if (!VirtualProtect(src, (UIntPtr)16, PageExecuteReadWrite, out uint oldProtect))
            {
                throw new InvalidOperationException($"VirtualProtect(0x{src.ToInt64():X}) failed: {Marshal.GetLastWin32Error()}");
            }

            try
            {
                byte* p = (byte*)src;
                p[0] = 0x48;
                p[1] = 0xB8;
                *(long*)(p + 2) = dst.ToInt64();
                p[10] = 0xFF;
                p[11] = 0xE0;
            }
            finally
            {
                VirtualProtect(src, (UIntPtr)16, oldProtect, out _);
                FlushInstructionCache(GetCurrentProcess(), src, (UIntPtr)16);
            }

            // Record ONLY after protection change and write succeed so failed detours do not poison future attempts.
            PatchedAddresses.Add(src);
        }
    }

    /// <summary>
    /// Re-checks patched methods in case .NET 9 TieredCompilation promoted a ReadyToRun/Tier0 method
    /// to a new Tier-1 JIT body and updated the method's Precode slot.
    /// </summary>
    public static int ReapplyIfTierPromoted(Action<string> log)
    {
        (MethodBase Target, MethodInfo Replacement, string Label, bool IsGenericCanon, IntPtr BodyAddr)[] snapshot;
        lock (PatchLock)
        {
            if (RegisteredPatches.Count == 0)
                return 0;
            snapshot = RegisteredPatches.ToArray();
        }

        int repatched = 0;
        for (int i = 0; i < snapshot.Length; i++)
        {
            var entry = snapshot[i];
            try
            {
                IntPtr dst = entry.Replacement.MethodHandle.GetFunctionPointer();
                if (dst == IntPtr.Zero)
                    continue;

                IntPtr fp = entry.Target.MethodHandle.GetFunctionPointer();
                if (fp == IntPtr.Zero)
                    continue;

                IntPtr body = entry.IsGenericCanon ? FindCanonStubTarget(fp) : fp;
                if (body == IntPtr.Zero)
                    continue;

                IntPtr resolved = ResolvePatchableCodeBody(body, dst, out _);
                if (resolved == IntPtr.Zero || IsAbsoluteJumpTo(resolved, dst))
                    continue;

                if (!IsAddressPatched(resolved))
                {
                    WriteAbsoluteJump(resolved, dst);
                    lock (PatchLock)
                    {
                        if (i < RegisteredPatches.Count && RegisteredPatches[i].Label == entry.Label)
                        {
                            RegisteredPatches[i] = (entry.Target, entry.Replacement, entry.Label, entry.IsGenericCanon, resolved);
                        }
                    }
                    RecordStatus(entry.Label, CoopPatchStatus.Applied, $"tier1-repatched code=0x{resolved.ToInt64():X} -> 0x{dst.ToInt64():X}", resolved, entry.IsGenericCanon);
                    repatched++;
                    log($"[DETOUR-TIER1-REPATCH] {entry.Label}: newBody=0x{resolved.ToInt64():X} -> 0x{dst.ToInt64():X}");
                }
            }
            catch (Exception ex)
            {
                RecordStatus(entry.Label, CoopPatchStatus.Failed, $"tier1-repatch {ex.GetType().Name}: {ex.Message}", IntPtr.Zero, entry.IsGenericCanon);
                log($"[DETOUR-TIER1-FAIL] {entry.Label}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        return repatched;
    }
}
