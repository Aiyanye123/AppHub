using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using AppHub.Models;
using AppHub.Models.Updates;

namespace AppHub.Services.Updates;

public static class UpdateVersionService
{
	private static readonly Regex VersionPattern = new Regex(
		@"^(?<numbers>\d+(?:\.\d+){0,3})(?:-(?<prerelease>[0-9A-Za-z.-]+))?$",
		RegexOptions.CultureInvariant,
		TimeSpan.FromMilliseconds(250));

	private static readonly Regex DatePattern = new Regex(
		@"^(?<year>\d{4})[./-](?<month>\d{1,2})[./-](?<day>\d{1,2})$",
		RegexOptions.CultureInvariant,
		TimeSpan.FromMilliseconds(250));

	public static string ReadLocal(ApplicationItem app)
	{
		ArgumentNullException.ThrowIfNull(app);
		UpdateProfile? profile = app.Update;
		if (!string.IsNullOrWhiteSpace(profile?.ManualVersion))
		{
			return CleanVersion(profile.ManualVersion);
		}

		if (profile != null && profile.Source is UpdateSource.WinGet or UpdateSource.Scoop)
		{
			string? packageVersion = PackageProviderUtilities.TryReadInstalledVersion(profile);
			if (!string.IsNullOrWhiteSpace(packageVersion))
			{
				return CleanVersion(packageVersion);
			}
		}

		if (profile != null && !string.IsNullOrWhiteSpace(profile.VersionProbePath))
		{
			string probePath = profile.VersionProbePath;
			if (!Path.IsPathRooted(probePath) && !string.IsNullOrWhiteSpace(profile.InstallRoot))
			{
				try
				{
					probePath = Path.Combine(profile.InstallRoot, probePath);
				}
				catch (ArgumentException)
				{
					probePath = string.Empty;
				}
			}

			string? probeVersion = ReadExecutableVersion(probePath);
			if (!string.IsNullOrWhiteSpace(probeVersion))
			{
				return CleanVersion(probeVersion);
			}
		}

		return CleanVersion(ReadExecutableVersion(app.TargetPath) ?? string.Empty);
	}

	public static string CleanVersion(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return string.Empty;
		}

		string cleaned = value.Trim().Trim('"', '\'');
		cleaned = Regex.Replace(cleaned, @"^(?:version|ver)\s*[:=]?\s*", string.Empty, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
		if (cleaned.Length > 1 && (cleaned[0] == 'v' || cleaned[0] == 'V') && char.IsDigit(cleaned[1]))
		{
			cleaned = cleaned.Substring(1);
		}

		int metadataIndex = cleaned.IndexOf('+');
		if (metadataIndex > 0)
		{
			cleaned = cleaned.Substring(0, metadataIndex);
		}

		return cleaned.Trim();
	}

	public static int CompareVersions(string? left, string? right)
	{
		if (TryCompareVersions(left, right, out int result))
		{
			return result;
		}

		return StringComparer.OrdinalIgnoreCase.Compare(CleanVersion(left), CleanVersion(right));
	}

	public static bool TryCompareVersions(string? left, string? right, out int result)
	{
		result = 0;
		if (!TryParse(CleanVersion(left), out ParsedVersion leftVersion) || !TryParse(CleanVersion(right), out ParsedVersion rightVersion))
		{
			return false;
		}

		int numericParts = Math.Max(leftVersion.Parts.Length, rightVersion.Parts.Length);
		for (int index = 0; index < numericParts; index++)
		{
			long leftPart = index < leftVersion.Parts.Length ? leftVersion.Parts[index] : 0L;
			long rightPart = index < rightVersion.Parts.Length ? rightVersion.Parts[index] : 0L;
			int partResult = leftPart.CompareTo(rightPart);
			if (partResult != 0)
			{
				result = partResult;
				return true;
			}
		}

		if (leftVersion.Prerelease.Length == 0 || rightVersion.Prerelease.Length == 0)
		{
			result = leftVersion.Prerelease.Length == rightVersion.Prerelease.Length
				? 0
				: leftVersion.Prerelease.Length == 0 ? 1 : -1;
			return true;
		}

		int identifierCount = Math.Max(leftVersion.Prerelease.Length, rightVersion.Prerelease.Length);
		for (int index = 0; index < identifierCount; index++)
		{
			if (index >= leftVersion.Prerelease.Length)
			{
				result = -1;
				return true;
			}
			if (index >= rightVersion.Prerelease.Length)
			{
				result = 1;
				return true;
			}

			string leftIdentifier = leftVersion.Prerelease[index];
			string rightIdentifier = rightVersion.Prerelease[index];
			bool leftNumeric = IsNumericIdentifier(leftIdentifier);
			bool rightNumeric = IsNumericIdentifier(rightIdentifier);
			if (leftNumeric && rightNumeric)
			{
				result = CompareNumericIdentifiers(leftIdentifier, rightIdentifier);
			}
			else if (leftNumeric != rightNumeric)
			{
				result = leftNumeric ? -1 : 1;
			}
			else
			{
				result = StringComparer.Ordinal.Compare(leftIdentifier, rightIdentifier);
			}

			if (result != 0)
			{
				return true;
			}
		}

		return true;
	}

	public static UpdateStatus GetStatus(string? localVersion, string? candidateVersion)
	{
		if (string.IsNullOrWhiteSpace(localVersion) || string.IsNullOrWhiteSpace(candidateVersion)
			|| !TryCompareVersions(localVersion, candidateVersion, out int comparison))
		{
			return UpdateStatus.Unknown;
		}

		return comparison < 0 ? UpdateStatus.Available : comparison == 0 ? UpdateStatus.Current : UpdateStatus.NewerLocal;
	}

	private static string? ReadExecutableVersion(string? path)
	{
		if (string.IsNullOrWhiteSpace(path) || !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
		{
			return null;
		}

		try
		{
			FileVersionInfo versionInfo = FileVersionInfo.GetVersionInfo(path);
			return !string.IsNullOrWhiteSpace(versionInfo.ProductVersion) ? versionInfo.ProductVersion : versionInfo.FileVersion;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
		{
			return null;
		}
	}

	private static bool TryParse(string value, out ParsedVersion parsed)
	{
		parsed = default;
		Match dateMatch = DatePattern.Match(value);
		if (dateMatch.Success
			&& int.TryParse(dateMatch.Groups["year"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int year)
			&& int.TryParse(dateMatch.Groups["month"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int month)
			&& int.TryParse(dateMatch.Groups["day"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int day)
			&& year is >= 1 and <= 9999 && month is >= 1 and <= 12 && day is >= 1 and <= 31)
		{
			try
			{
				DateTime date = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc);
				parsed = new ParsedVersion(new long[] { date.Year, date.Month, date.Day }, Array.Empty<string>());
				return true;
			}
			catch (ArgumentOutOfRangeException)
			{
				return false;
			}
		}

		Match match = VersionPattern.Match(value);
		if (!match.Success)
		{
			return false;
		}

		string[] numericParts = match.Groups["numbers"].Value.Split('.');
		long[] parts = new long[numericParts.Length];
		for (int index = 0; index < numericParts.Length; index++)
		{
			if (!long.TryParse(numericParts[index], NumberStyles.None, CultureInfo.InvariantCulture, out parts[index]))
			{
				return false;
			}
		}

		string prerelease = match.Groups["prerelease"].Value;
		parsed = new ParsedVersion(parts, prerelease.Length == 0 ? Array.Empty<string>() : prerelease.Split('.'));
		return true;
	}

	private static bool IsNumericIdentifier(string value)
	{
		for (int index = 0; index < value.Length; index++)
		{
			if (!char.IsAsciiDigit(value[index]))
			{
				return false;
			}
		}

		return value.Length > 0;
	}

	private static int CompareNumericIdentifiers(string left, string right)
	{
		string normalizedLeft = left.TrimStart('0');
		string normalizedRight = right.TrimStart('0');
		if (normalizedLeft.Length != normalizedRight.Length)
		{
			return normalizedLeft.Length.CompareTo(normalizedRight.Length);
		}

		return StringComparer.Ordinal.Compare(normalizedLeft, normalizedRight);
	}

	private readonly record struct ParsedVersion(long[] Parts, string[] Prerelease);
}
