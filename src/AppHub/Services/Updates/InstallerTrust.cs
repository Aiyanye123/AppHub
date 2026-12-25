using System;
using System.Runtime.InteropServices;

namespace AppHub.Services.Updates;

internal static class InstallerTrust
{
	private const int NoSignature = unchecked((int)0x800B0100);

	internal static bool Check(string path, bool hasDigest)
	{
		Guid action = new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
		var file = new TrustFile { Size = Marshal.SizeOf<TrustFile>(), Path = Marshal.StringToCoTaskMemUni(path) };
		var data = new TrustData
		{
			Size = Marshal.SizeOf<TrustData>(),
			Ui = 2, // WTD_UI_NONE
			UnionChoice = 1, // WTD_CHOICE_FILE
			File = Marshal.AllocCoTaskMem(file.Size)
		};
		try
		{
			Marshal.StructureToPtr(file, data.File, false);
			int result = WinVerifyTrust(-1, in action, ref data);
			return result == 0 || (result == NoSignature && hasDigest);
		}
		finally
		{
			Marshal.FreeCoTaskMem(data.File);
			Marshal.FreeCoTaskMem(file.Path);
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct TrustFile
	{
		public int Size;
		public nint Path, Handle, Subject;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct TrustData
	{
		public int Size;
		public nint Policy, Callback;
		public uint Ui, Revocation, UnionChoice;
		public nint File;
		public uint StateAction;
		public nint State, Url;
		public uint Flags, Context;
		public nint SignatureSettings;
	}

	[DllImport("wintrust.dll", ExactSpelling = true)]
	private static extern int WinVerifyTrust(nint window, in Guid action, ref TrustData data);
}
