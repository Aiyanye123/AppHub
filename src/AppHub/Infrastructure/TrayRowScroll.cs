using System;

namespace AppHub.Infrastructure;

public sealed class TrayRowScroll
{
	private const int WheelDelta = 120;
	private int _remainder;

	public int Index { get; private set; }
	public int Maximum { get; private set; }

	public void SetRange(int count, int visibleRows, bool reset)
	{
		Maximum = Math.Max(0, count - visibleRows);
		Index = reset ? 0 : Math.Min(Index, Maximum);
		if (reset || Maximum == 0)
		{
			_remainder = 0;
		}
	}

	public void Scroll(int delta)
	{
		_remainder += delta;
		int steps = _remainder / WheelDelta;
		_remainder %= WheelDelta;
		Index = Math.Clamp(Index - steps, 0, Maximum);
	}

	public void Seek(int index)
	{
		_remainder = 0;
		Index = Math.Clamp(index, 0, Maximum);
	}
}
