using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace AppHub.Controls;

// The content panel owns layout. Only the single indicator on the canvas moves.
public sealed class SegmentTrack : ContentControl
{
	private static readonly Duration SlideTime = new(TimeSpan.FromMilliseconds(180));
	private static readonly CubicEase Ease = new() { EasingMode = EasingMode.EaseOut };
	private readonly TranslateTransform _offset = new();
	private readonly ScaleTransform _scale = new();
	private Border? _indicator;

	public static readonly DependencyProperty IsSelectedProperty = DependencyProperty.RegisterAttached(
		"IsSelected", typeof(bool), typeof(SegmentTrack), new PropertyMetadata(false, OnSelected));

	public static bool GetIsSelected(ButtonBase item) => (bool)item.GetValue(IsSelectedProperty);
	public static void SetIsSelected(ButtonBase item, bool value) => item.SetValue(IsSelectedProperty, value);

	public static readonly DependencyProperty InkProperty = DependencyProperty.RegisterAttached(
		"Ink", typeof(SolidColorBrush), typeof(SegmentTrack), new PropertyMetadata(null, OnInkChanged));

	public static SolidColorBrush? GetInk(ButtonBase item) => (SolidColorBrush?)item.GetValue(InkProperty);
	public static void SetInk(ButtonBase item, SolidColorBrush value) => item.SetValue(InkProperty, value);

	public SegmentTrack()
	{
		Loaded += OnLoaded;
		Unloaded += OnUnloaded;
		IsVisibleChanged += (_, _) => Align();
	}

	public override void OnApplyTemplate()
	{
		base.OnApplyTemplate();
		_indicator = (Border)GetTemplateChild("PART_Indicator");
		_indicator.RenderTransform = new TransformGroup { Children = { _scale, _offset } };
		Align();
	}

	private void OnLoaded(object sender, RoutedEventArgs e)
	{
		foreach (ButtonBase item in ((Panel)Content).Children)
		{
			item.SizeChanged += OnItemSizeChanged;
		}
		Align();
	}

	private void OnUnloaded(object sender, RoutedEventArgs e)
	{
		foreach (ButtonBase item in ((Panel)Content).Children)
		{
			item.SizeChanged -= OnItemSizeChanged;
		}
	}

	private void OnItemSizeChanged(object sender, SizeChangedEventArgs e) => Align();

	private void Align()
	{
		if (!IsLoaded || !IsVisible || Content is not Panel panel)
		{
			return;
		}
		foreach (ButtonBase item in panel.Children)
		{
			if (GetIsSelected(item) && item.Visibility == Visibility.Visible)
			{
				Place(item, animate: false);
				return;
			}
		}
	}

	private static void OnSelected(DependencyObject sender, DependencyPropertyChangedEventArgs e)
	{
		if (e.NewValue is true && sender is ButtonBase { IsLoaded: true, IsVisible: true, Parent: Panel { Parent: SegmentTrack track } } item)
		{
			track.Place(item, SystemParameters.ClientAreaAnimation);
		}
	}

	private void Place(ButtonBase item, bool animate)
	{
		if (_indicator == null || item.ActualWidth <= 0)
		{
			return;
		}
		double x = item.TranslatePoint(default, (Panel)Content).X;
		double width = item.ActualWidth;
		// Sample the live transforms so quick reversals continue from the current frame.
		double previousX = _offset.X;
		double previousWidth = _indicator.Width * _scale.ScaleX;
		_indicator.Width = width;
		_indicator.Height = item.ActualHeight;
		_offset.X = x;
		bool slide = animate && previousWidth > 0;
		_offset.BeginAnimation(TranslateTransform.XProperty, slide ? Slide(previousX, x) : null);
		_scale.BeginAnimation(ScaleTransform.ScaleXProperty, slide ? Slide(previousWidth / width, 1) : null);
	}

	private static DoubleAnimation Slide(double from, double to) =>
		new(from, to, SlideTime) { EasingFunction = Ease, FillBehavior = FillBehavior.Stop };

	private static void OnInkChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
	{
		var item = (ButtonBase)sender;
		if (e.NewValue is not SolidColorBrush target)
		{
			return;
		}
		// Theme brushes are shared. Animate a private copy, never the resource itself.
		var ink = new SolidColorBrush(target.Color);
		if (item.IsLoaded && item.IsVisible && SystemParameters.ClientAreaAnimation && item.Foreground is SolidColorBrush current)
		{
			ink.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(current.Color, target.Color, SlideTime)
			{
				EasingFunction = Ease,
				FillBehavior = FillBehavior.Stop
			});
		}
		item.Foreground = ink;
	}
}
