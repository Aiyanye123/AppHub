using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AppHub.Infrastructure;

public static class ThemeService
{
	private const int DwmwaUseImmersiveDarkMode = 20;

	private static readonly Uri LightThemeUri = new Uri("pack://application:,,,/Themes/Light.xaml", UriKind.Absolute);

	private static readonly Uri DarkThemeUri = new Uri("pack://application:,,,/Themes/Dark.xaml", UriKind.Absolute);

	private static ResourceDictionary? _inactiveTheme;

	public static void ApplyTheme(bool isDark)
	{
		ResourceDictionary? resources = Application.Current?.Resources;
		if (resources == null)
		{
			return;
		}

		Uri target = isDark ? DarkThemeUri : LightThemeUri;
		for (int i = 0; i < resources.MergedDictionaries.Count; i++)
		{
			ResourceDictionary current = resources.MergedDictionaries[i];
			string? source = current.Source?.OriginalString;
			if (source == null || (!source.EndsWith("Light.xaml", StringComparison.OrdinalIgnoreCase) &&
			                       !source.EndsWith("Dark.xaml", StringComparison.OrdinalIgnoreCase)))
			{
				continue;
			}
			if (!source.EndsWith(isDark ? "Dark.xaml" : "Light.xaml", StringComparison.OrdinalIgnoreCase))
			{
				// One dictionary swap updates all DynamicResource references in a single pass.
				resources.MergedDictionaries[i] = _inactiveTheme ?? new ResourceDictionary { Source = target };
				_inactiveTheme = current;
			}
			break;
		}

		if (Application.Current != null)
		{
			foreach (Window window in Application.Current.Windows)
			{
				if (window.WindowStyle != WindowStyle.None)
				{
					ApplyWindowChromeTheme(window, isDark);
				}
			}
			App.TrayIconService?.RefreshTheme();
		}
	}

	public static void ApplyWindowChromeTheme(Window? window, bool isDark)
	{
		if (window == null)
		{
			return;
		}
		try
		{
			IntPtr hwnd = new WindowInteropHelper(window).Handle;
			if (hwnd != IntPtr.Zero)
			{
				int useDark = isDark ? 1 : 0;
				DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int));
			}
		}
		catch
		{
			// Ignore on older Windows builds that do not support DWM dark attribute.
		}
	}

	[DllImport("dwmapi.dll", PreserveSig = true)]
	private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
