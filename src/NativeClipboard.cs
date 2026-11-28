using System;
using System.Runtime.InteropServices;

namespace SE2CoopMod;

internal static class NativeClipboard
{
	private const uint CfUnicodeText = 13u;

	private const uint GmemMoveable = 2u;

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool OpenClipboard(nint hWndNewOwner);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool CloseClipboard();

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool EmptyClipboard();

	[DllImport("user32.dll", SetLastError = true)]
	private static extern nint SetClipboardData(uint uFormat, nint hMem);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint GlobalLock(nint hMem);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern bool GlobalUnlock(nint hMem);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint GlobalFree(nint hMem);

	public static bool TrySetText(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return false;
		}
		if (!OpenClipboard(IntPtr.Zero))
		{
			return false;
		}
		nint num = IntPtr.Zero;
		try
		{
			EmptyClipboard();
			int num2 = (text.Length + 1) * 2;
			num = GlobalAlloc(2u, (nuint)num2);
			if (num == IntPtr.Zero)
			{
				return false;
			}
			nint num3 = GlobalLock(num);
			if (num3 == IntPtr.Zero)
			{
				GlobalFree(num);
				num = IntPtr.Zero;
				return false;
			}
			try
			{
				Marshal.Copy(text.ToCharArray(), 0, num3, text.Length);
				Marshal.WriteInt16(num3, text.Length * 2, 0);
			}
			finally
			{
				GlobalUnlock(num);
			}
			if (SetClipboardData(13u, num) == IntPtr.Zero)
			{
				GlobalFree(num);
				num = IntPtr.Zero;
				return false;
			}
			num = IntPtr.Zero;
			return true;
		}
		catch
		{
			if (num != IntPtr.Zero)
			{
				GlobalFree(num);
			}
			return false;
		}
		finally
		{
			CloseClipboard();
		}
	}
}
