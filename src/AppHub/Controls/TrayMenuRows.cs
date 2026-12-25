using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using AppHub.Infrastructure;

namespace AppHub.Controls;

// Only create presenters for complete rows. There is no pixel scroll offset or inertia.
public sealed class TrayMenuRows : DockPanel
{
	public const double RowHeight = 32;
	private readonly ItemsControl _rows = new();
	private readonly ScrollBar _bar = new() { Width = 9, SmallChange = 1, LargeChange = 1, Focusable = false };
	private readonly TrayRowScroll _scroll = new();
	private IReadOnlyList<object> _source = Array.Empty<object>();
	private int _capacity;
	private bool _updating;

	public event EventHandler? Scrolled;

	public DataTemplate ItemTemplate
	{
		get => _rows.ItemTemplate;
		set => _rows.ItemTemplate = value;
	}

	public TrayMenuRows()
	{
		SetDock(_bar, Dock.Right);
		Children.Add(_bar);
		Children.Add(_rows);
		_bar.ValueChanged += OnBarChanged;
	}

	public void SetItems(IReadOnlyList<object> source, int capacity, bool reset)
	{
		_source = source;
		_capacity = capacity;
		_scroll.SetRange(source.Count, capacity, reset);
		_updating = true;
		_bar.Maximum = _scroll.Maximum;
		_bar.ViewportSize = capacity;
		_bar.Value = _scroll.Index;
		_bar.Visibility = _scroll.Maximum > 0 ? Visibility.Visible : Visibility.Collapsed;
		_updating = false;
		Height = Math.Min(capacity, source.Count) * RowHeight;
		RenderRows();
	}

	public FrameworkElement? FindRow(object item) =>
		_rows.ItemContainerGenerator.ContainerFromItem(item) as FrameworkElement;

	protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
	{
		e.Handled = true;
		if (_scroll.Maximum == 0)
		{
			return;
		}
		int previous = _scroll.Index;
		_scroll.Scroll(e.Delta);
		if (_scroll.Index != previous)
		{
			Scrolled?.Invoke(this, EventArgs.Empty);
			_updating = true;
			_bar.Value = _scroll.Index;
			_updating = false;
			RenderRows();
		}
	}

	private void OnBarChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
	{
		int index = (int)Math.Round(e.NewValue);
		if (_updating || index == _scroll.Index)
		{
			return;
		}
		Scrolled?.Invoke(this, EventArgs.Empty);
		_scroll.Seek(index);
		RenderRows();
	}

	private void RenderRows()
	{
		_rows.ItemsSource = _source.Skip(_scroll.Index).Take(_capacity).ToArray();
	}
}
