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
	private Rectangle _bounds;
	private int _shadow;
	private nint _handle;

	public void Prepare(Window window, double width, double shadowMarginDip)
	{
		_anchor = Cursor.Position;
		_work = Screen.FromPoint(_anchor).WorkingArea;
		PrepareWindow(window, width, shadowMarginDip);
	}

	public void PrepareSubmenu(Window window, TrayPanelPlacement parent, double width, double shadowMarginDip)
	{
		_work = parent._work;
		PrepareWindow(window, width, shadowMarginDip);
	}

	internal static Rectangle WindowBounds(Rectangle work, double scale, double shadowMarginDip)
	{
		// Only the transparent part of the HWND may extend beyond the work area.
		int inset = (int)Math.Round(6 * scale) - (int)Math.Round(shadowMarginDip * scale);
		return Rectangle.Inflate(work, -inset, -inset);
	}

	private void PrepareWindow(Window window, double width, double shadowMarginDip)
	{
		_handle = new WindowInteropHelper(window).EnsureHandle();
		// Move the hidden HWND first so WM_DPICHANGED selects the target monitor's scale.
		Move(_work.Left, _work.Top);
		double scale = GetDpiForWindow(_handle) / 96.0;
		_shadow = (int)Math.Round(shadowMarginDip * scale);
		_bounds = WindowBounds(_work, scale, shadowMarginDip);
		window.Width = Math.Min(width, _bounds.Width / scale);
		window.MaxHeight = Math.Floor(_bounds.Height / scale);
	}

	public void AlignSubmenu(TrayPanelPlacement parent, System.Windows.FrameworkElement row)
	{
		if (!row.IsLoaded || !GetWindowRect(parent._handle, out NativeRect menu)
			|| !GetWindowRect(_handle, out NativeRect child))
		{
			return;
		}
		// Join the two visible surfaces, independent of their work-area inset.
		int width = child.Right - child.Left;
		int height = child.Bottom - child.Top;
		int overlap = parent._shadow + _shadow;
		int right = menu.Right - overlap;
		int left = menu.Left + overlap - width;
		int roomRight = _bounds.Right - right;
		int roomLeft = menu.Left + overlap - _bounds.Left;
		int x = roomRight >= width || roomRight >= roomLeft ? right : left;
		int y = (int)Math.Round(row.PointToScreen(new System.Windows.Point()).Y) - _shadow;
		x = Math.Clamp(x, _bounds.Left, Math.Max(_bounds.Left, _bounds.Right - width));
		y = Math.Clamp(y, _bounds.Top, Math.Max(_bounds.Top, _bounds.Bottom - height));
		if (child.Left != x || child.Top != y)
		{
			Move(x, y);
		}
	}

	public void Align()
	{
		if (_handle == 0 || !GetWindowRect(_handle, out NativeRect rect))
		{
			return;
		}
		int left = _bounds.Left;
		int top = _bounds.Top;
		int right = Math.Max(left, _bounds.Right - (rect.Right - rect.Left));
		int bottom = Math.Max(top, _bounds.Bottom - (rect.Bottom - rect.Top));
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
