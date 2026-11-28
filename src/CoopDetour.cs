using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SE2CoopMod;

/// <summary>
/// Zero-dependency .NET 9 x64 runtime method detouring compatible with ReadyToRun,
/// FixupPrecodes, TieredCompilation, and shared __Canon generic methods.
/// Never overwrites FixupPrecode stubs in CoreCLR's precode slab (avoids 0xC0000005 / 0x80131506).
/// </summary>
internal static class CoopDetour
{
    private const uint PageExecuteReadWrite = 0x40;

    private static readonly HashSet<IntPtr> PatchedAddresses = new();
    private static readonly object PatchLock = new();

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
        try
        {
            RuntimeHelpers.PrepareMethod(target.MethodHandle);
            RuntimeHelpers.PrepareMethod(replacement.MethodHandle);

            IntPtr fp = target.MethodHandle.GetFunctionPointer();
            IntPtr dst = replacement.MethodHandle.GetFunctionPointer();
            if (fp == IntPtr.Zero || dst == IntPtr.Zero)
            {
                log($"[DETOUR-SKIP] {label}: null function pointer.");
                return false;
            }

            IntPtr codeTarget = ResolvePatchableCodeBody(fp);
            if (codeTarget == IntPtr.Zero)
            {
                log($"[DETOUR-SKIP] {label}: no patchable code body found from 0x{fp.ToInt64():X}.");
                return false;
            }

            WriteAbsoluteJump(codeTarget, dst);
            log($"[DETOUR-OK] {label}: code=0x{codeTarget.ToInt64():X} (fp=0x{fp.ToInt64():X}) -> 0x{dst.ToInt64():X}");
            return true;
        }
        catch (Exception ex)
        {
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
        try
        {
            RuntimeHelpers.PrepareMethod(closedGenericSample.MethodHandle);
            RuntimeHelpers.PrepareMethod(canonReplacement.MethodHandle);

            IntPtr fp = closedGenericSample.MethodHandle.GetFunctionPointer();
            IntPtr dst = canonReplacement.MethodHandle.GetFunctionPointer();
            if (fp == IntPtr.Zero || dst == IntPtr.Zero)
            {
                log($"[DETOUR-SKIP] {label}: null function pointer.");
                return false;
            }

            IntPtr canonFp = FindCanonStubTarget(fp);
            if (canonFp == IntPtr.Zero)
            {
                log($"[DETOUR-FAIL] {label}: could not resolve __Canon target from 0x{fp.ToInt64():X}.");
                return false;
            }

            IntPtr canonBody = ResolvePatchableCodeBody(canonFp);
            if (canonBody == IntPtr.Zero)
            {
                log($"[DETOUR-FAIL] {label}: __Canon code body not resolved from 0x{canonFp.ToInt64():X}.");
                return false;
            }

            WriteAbsoluteJump(canonBody, dst);
            log($"[DETOUR-OK] {label} (__Canon): code=0x{canonBody.ToInt64():X} (canonFp=0x{canonFp.ToInt64():X}) -> 0x{dst.ToInt64():X}");
            return true;
        }
        catch (Exception ex)
        {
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

    private static unsafe IntPtr ResolvePatchableCodeBody(IntPtr fp)
    {
        IntPtr cur = fp;
        for (int depth = 0; depth < 4; depth++)
        {
            IntPtr next = FollowRedirect(cur);
            if (next == IntPtr.Zero || next == cur)
                break;

            // Never follow into a cold FixupPrecode self-tail (+6 bytes)
            if (Math.Abs(next.ToInt64() - cur.ToInt64()) < 64)
                return IntPtr.Zero;

            cur = next;
        }

        // Safety: never overwrite memory inside coreclr.dll itself
        IntPtr clrBase = GetModuleHandle("coreclr.dll");
        if (clrBase != IntPtr.Zero)
        {
            long diff = cur.ToInt64() - clrBase.ToInt64();
            if (diff >= 0 && diff < 16L * 1024L * 1024L)
                return IntPtr.Zero;
        }

        return cur;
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
        return IntPtr.Zero;
    }

    private static unsafe void WriteAbsoluteJump(IntPtr src, IntPtr dst)
    {
        lock (PatchLock)
        {
            if (!PatchedAddresses.Add(src))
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
        }
    }
}
