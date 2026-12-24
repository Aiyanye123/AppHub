using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using AppHub.Models;

namespace AppHub.Infrastructure;

public static class BackgroundEffectService
{
	private const int DefaultStrength = 40;

	public const int MinReadablePanelOpacity = 78;

	private static readonly WallpaperCache LightWallpaper = new();
	private static readonly WallpaperCache DarkWallpaper = new();

	private static int _requestId;

	public static void Apply(Window? window, AppSettings? settings)
	{
		if (window == null || settings == null)
		{
			return;
		}
		if (!TryFindWindowElements(window, out Grid? imageLayer, out Border? overlayLayer) || imageLayer == null || overlayLayer == null)
		{
			return;
		}
		BackgroundConfig config = GetConfig(settings, settings.IsDarkMode);
		var wallpaper = settings.IsDarkMode ? DarkWallpaper : LightWallpaper;
		int requestId = ++_requestId;
		Task<ImageBrush?>? pending = wallpaper.GetImage(config);
		if (requestId == 1)
		{
			var alternate = settings.IsDarkMode ? LightWallpaper : DarkWallpaper;
			_ = alternate.GetImage(GetConfig(settings, !settings.IsDarkMode));
		}
		_ = ApplyWallpaperAsync(imageLayer, overlayLayer, settings, config, pending, requestId);
	}

	private static async Task ApplyWallpaperAsync(Grid imageLayer, Border overlayLayer, AppSettings settings,
		BackgroundConfig config, Task<ImageBrush?>? pending, int requestId)
	{
		if (pending is { IsCompleted: false })
		{
			ApplyColors(settings, hasImageBackground: false);
			ClearLayers(imageLayer, overlayLayer);
		}
		ImageBrush? image = pending == null ? null : await pending;
		if (requestId != _requestId || imageLayer.Dispatcher.HasShutdownStarted)
		{
			return;
		}
		ApplyColors(settings, image != null);
		if (image == null)
		{
			ClearLayers(imageLayer, overlayLayer);
			return;
		}
		int strength = NormalizeStrength(config.Strength);
		imageLayer.Visibility = Visibility.Visible;
		imageLayer.Opacity = 1.0;
		imageLayer.Background = image;
		if (config.Style != BackgroundStyle.FrostedGlass)
		{
			imageLayer.Effect = null;
		}
		overlayLayer.Visibility = Visibility.Visible;
		switch (config.Style)
		{
		case BackgroundStyle.ImageOnly:
			overlayLayer.Background = new SolidColorBrush(
				settings.IsDarkMode
					? Color.FromArgb(40, 6, 16, 29)
					: Color.FromArgb(28, 255, 255, 255));
			overlayLayer.Effect = null;
			break;
		case BackgroundStyle.FrostedGlass:
			double radius = 2.0 + strength / 100.0 * 18.0;
			if (imageLayer.Effect is not BlurEffect blur || blur.Radius != radius)
			{
				imageLayer.Effect = new BlurEffect { Radius = radius };
			}
			overlayLayer.Background = new SolidColorBrush(
				settings.IsDarkMode
					? Color.FromArgb((byte)Math.Clamp(36 + strength, 0, 220), 8, 18, 32)
					: Color.FromArgb((byte)Math.Clamp(36 + strength, 0, 220), 255, 255, 255));
			overlayLayer.Effect = null;
			break;
		case BackgroundStyle.Dimmed:
			overlayLayer.Background = new SolidColorBrush(
				Color.FromArgb((byte)Math.Clamp(28 + strength, 0, 230), 10, 18, 30));
			overlayLayer.Effect = null;
			break;
		default:
			overlayLayer.Background = Brushes.Transparent;
			overlayLayer.Effect = null;
			break;
		}
	}

	private static void ApplyColors(AppSettings settings, bool hasImageBackground)
	{
		ApplyPanelOpacity(settings, hasImageBackground);
		ApplyContrastSubtleText(settings.IsDarkMode, hasImageBackground);
		ApplyScrollBarStyle(settings.IsDarkMode, hasImageBackground);
		SetPageRootTransparent(hasImageBackground);
	}

	public static void Reset(Window? window, AppSettings settings, bool isDarkMode)
	{
		if (isDarkMode)
		{
			settings.DarkBackgroundImagePath = string.Empty;
			settings.DarkBackgroundStyle = BackgroundStyle.None;
			settings.DarkBackgroundEffectStrength = DefaultStrength;
		}
		else
		{
			settings.LightBackgroundImagePath = string.Empty;
			settings.LightBackgroundStyle = BackgroundStyle.None;
			settings.LightBackgroundEffectStrength = DefaultStrength;
		}
		Apply(window, settings);
	}

	private static BackgroundConfig GetConfig(AppSettings settings, bool isDark)
	{
		if (isDark)
		{
			return new BackgroundConfig(settings.DarkBackgroundImagePath ?? string.Empty, settings.DarkBackgroundStyle, settings.DarkBackgroundEffectStrength);
		}
		return new BackgroundConfig(settings.LightBackgroundImagePath ?? string.Empty, settings.LightBackgroundStyle, settings.LightBackgroundEffectStrength);
	}

	private sealed class WallpaperCache
	{
		private string? _path;
		private DateTime _modified;
		private Task<ImageBrush?>? _image;

		public Task<ImageBrush?>? GetImage(BackgroundConfig config)
		{
			if (config.Style == BackgroundStyle.None || !File.Exists(config.ImagePath))
			{
				_image = null;
				return null;
			}

			DateTime modified = File.GetLastWriteTimeUtc(config.ImagePath);
			if (_image == null || _modified != modified || !string.Equals(_path, config.ImagePath, StringComparison.OrdinalIgnoreCase))
			{
				_path = config.ImagePath;
				_modified = modified;
				_image = Task.Run(() => LoadImage(config.ImagePath));
			}
			return _image;
		}

		private static ImageBrush? LoadImage(string path)
		{
			try
			{
				return CreateImageBrush(path);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FormatException or ArgumentException)
			{
				AppServices.Logger.Error("Could not load wallpaper", ex);
				return null;
			}
		}
	}

	private static bool TryFindWindowElements(Window window, out Grid? imageLayer, out Border? overlayLayer)
	{
		imageLayer = window.FindName("BackgroundImageLayer") as Grid;
		overlayLayer = window.FindName("BackgroundOverlayLayer") as Border;
		return imageLayer != null && overlayLayer != null;
	}

	private static void ClearLayers(Grid imageLayer, Border overlayLayer)
	{
		imageLayer.Background = null;
		imageLayer.Effect = null;
		imageLayer.Visibility = Visibility.Collapsed;
		overlayLayer.Background = Brushes.Transparent;
		overlayLayer.Effect = null;
		overlayLayer.Visibility = Visibility.Collapsed;
	}

	private static void SetPageRootTransparent(bool isTransparent)
	{
		ResourceDictionary? resources = Application.Current?.Resources;
		if (resources == null)
		{
			return;
		}
		Color target = isTransparent ? Colors.Transparent : ResolveAppBgColor(resources);
		SetBrushColor(resources, "PageRootBgBrush", target);
	}

	private static Color ResolveAppBgColor(ResourceDictionary resources)
	{
		if (resources["AppBgBrush"] is SolidColorBrush appBg)
		{
			return appBg.Color;
		}
		return (Color)ColorConverter.ConvertFromString("#F4F7FB");
	}

	private static void ApplyPanelOpacity(AppSettings settings, bool hasImageBackground)
	{
		ResourceDictionary? resources = Application.Current?.Resources;
		if (resources == null)
		{
			return;
		}
		int sidebarOpacity = hasImageBackground
			? Math.Max(MinReadablePanelOpacity, settings.IsDarkMode ? NormalizeOpacity(settings.DarkSidebarOpacity, fallback: 88) : NormalizeOpacity(settings.LightSidebarOpacity, fallback: 92))
			: 100;
		int programOpacity = hasImageBackground
			? Math.Max(MinReadablePanelOpacity, settings.IsDarkMode ? NormalizeOpacity(settings.DarkProgramOpacity, fallback: 88) : NormalizeOpacity(settings.LightProgramOpacity, fallback: 92))
			: 100;
		Color baseColor = ResolveCardBgColor(resources, settings.IsDarkMode);
		SetBrushWithOpacity(resources, "SidebarBgBrush", baseColor, sidebarOpacity);
		SetBrushWithOpacity(resources, "ProgramCardBgBrush", baseColor, programOpacity);
	}

	private static void ApplyContrastSubtleText(bool isDarkMode, bool hasImageBackground)
	{
		ResourceDictionary? resources = Application.Current?.Resources;
		if (resources == null)
		{
			return;
		}
		string hex = isDarkMode
			? (hasImageBackground ? "#AFC2DE" : "#94A8C6")
			: (hasImageBackground ? "#334155" : "#475569");
		Color target = (Color)ColorConverter.ConvertFromString(hex);
		SetBrushColor(resources, "SubtleTextBrush", target);
	}

	private static void ApplyScrollBarStyle(bool isDarkMode, bool hasImageBackground)
	{
		ResourceDictionary? resources = Application.Current?.Resources;
		if (resources == null)
		{
			return;
		}
		UpdateAlphaBrush(resources, "ScrollBarTrackBrush", 255, 255, 255, 0);
		if (hasImageBackground || isDarkMode)
		{
			UpdateAlphaBrush(resources, "ScrollBarThumbBrush", 255, 255, 255, 72);
			UpdateAlphaBrush(resources, "ScrollBarThumbHoverBrush", 255, 255, 255, 128);
			UpdateAlphaBrush(resources, "ScrollBarThumbPressedBrush", 255, 255, 255, 158);
			return;
		}
		UpdateAlphaBrush(resources, "ScrollBarThumbBrush", 0, 0, 0, 51);
		UpdateAlphaBrush(resources, "ScrollBarThumbHoverBrush", 0, 0, 0, 102);
		UpdateAlphaBrush(resources, "ScrollBarThumbPressedBrush", 0, 0, 0, 140);
	}

	private static Color ResolveCardBgColor(ResourceDictionary resources, bool isDark)
	{
		if (resources["CardBgBrush"] is SolidColorBrush cardBrush)
		{
			return Color.FromRgb(cardBrush.Color.R, cardBrush.Color.G, cardBrush.Color.B);
		}
		return (Color)ColorConverter.ConvertFromString(isDark ? "#101A2B" : "#FFFFFF");
	}

	private static void SetBrushWithOpacity(ResourceDictionary resources, string key, Color baseColor, int opacityPercent)
	{
		byte alpha = (byte)Math.Clamp((int)Math.Round(opacityPercent * 2.55), 0, 255);
		SetBrushColor(resources, key, Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
	}

	private static void UpdateAlphaBrush(ResourceDictionary resources, string key, byte r, byte g, byte b, byte a)
	{
		SetBrushColor(resources, key, Color.FromArgb(a, r, g, b));
	}

	private static void SetBrushColor(ResourceDictionary resources, string key, Color color)
	{
		if (resources[key] is SolidColorBrush brush)
		{
			if (brush.Color == color)
			{
				return;
			}
			if (!brush.IsFrozen)
			{
				brush.Color = color;
				return;
			}
		}
		resources[key] = new SolidColorBrush(color);
	}

	private static ImageBrush CreateImageBrush(string imagePath)
	{
		BitmapImage image = new BitmapImage();
		image.BeginInit();
		image.UriSource = new Uri(imagePath, UriKind.Absolute);
		image.CacheOption = BitmapCacheOption.OnLoad;
		image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.IgnoreImageCache;
		image.EndInit();
		image.Freeze();
		var brush = new ImageBrush(image)
		{
			Stretch = Stretch.UniformToFill,
			AlignmentX = AlignmentX.Center,
			AlignmentY = AlignmentY.Center
		};
		brush.Freeze();
		return brush;
	}

	private static int NormalizeStrength(int strength)
	{
		if (strength < 0 || strength > 100)
		{
			return DefaultStrength;
		}
		return strength;
	}

	private static int NormalizeOpacity(int opacity, int fallback)
	{
		if (opacity < 0 || opacity > 100)
		{
			return fallback;
		}
		return opacity;
	}

	private readonly record struct BackgroundConfig(string ImagePath, BackgroundStyle Style, int Strength);
}
