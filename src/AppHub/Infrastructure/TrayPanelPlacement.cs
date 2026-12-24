using System;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Interop;
using Window = System.Windows.Window;

namespace AppHub.Infrastructure;

internal sealed class TrayPanelPlacement
{
	private const uint MoveOnly = 0x0001 | 0x0004 | 0x0010; // NOSIZE | NOZORDER | NOACTIVATE
	private Rectangle _work;
	private Point _anchor;
	private int _gap;
	private nint _handle;

	public void Prepare(Window window)
	{
		_anchor = Cursor.Position;
		_work = Screen.FromPoint(_anchor).WorkingArea;
		_handle = new WindowInteropHelper(window).EnsureHandle();
		// Move the hidden HWND first so WM_DPICHANGED selects the target monitor's scale.
		Move(_work.Left, _work.Top);
		double scale = GetDpiForWindow(_handle) / 96.0;
		_gap = (int)Math.Ceiling(8 * scale);
		window.Width = Math.Min(376, (_work.Width - 2 * _gap) / scale);
		window.MaxHeight = (_work.Height - 2 * _gap) / scale;
	}

	public void Align()
	{
		if (_handle == 0 || !GetWindowRect(_handle, out NativeRect rect))
		{
			return;
		}
		int left = _work.Left + _gap;
		int top = _work.Top + _gap;
		int right = Math.Max(left, _work.Right - _gap - (rect.Right - rect.Left));
		int bottom = Math.Max(top, _work.Bottom - _gap - (rect.Bottom - rect.Top));
		int x = Math.Clamp(_anchor.X - (rect.Right - rect.Left) / 2, left, right);
		int y = Math.Clamp(_anchor.Y - (rect.Bottom - rect.Top) / 2, top, bottom);
		int dx = Math.Min(_anchor.X - _work.Left, _work.Right - _anchor.X);
		int dy = Math.Min(_anchor.Y - _work.Top, _work.Bottom - _anchor.Y);
		if (dx < dy)
		{
			x = _anchor.X < _work.Left + _work.Width / 2 ? left : right;
		}
		else
		{
			y = _anchor.Y < _work.Top + _work.Height / 2 ? top : bottom;
		}
		if (rect.Left != x || rect.Top != y)
		{
			Move(x, y);
		}
	}

	private void Move(int x, int y)
	{
		if (!SetWindowPos(_handle, 0, x, y, 0, 0, MoveOnly))
		{
			throw new Win32Exception(Marshal.GetLastWin32Error());
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct NativeRect
	{
		public int Left, Top, Right, Bottom;
	}

	[DllImport("user32.dll")]
	private static extern uint GetDpiForWindow(nint hwnd);

	[DllImport("user32.dll")]
	private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);
}
