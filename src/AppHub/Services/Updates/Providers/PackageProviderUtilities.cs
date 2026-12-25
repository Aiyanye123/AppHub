using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AppHub.Models.Updates;

namespace AppHub.Services.Updates;

internal readonly record struct PackageCommandResult(int ExitCode, string StandardOutput, string StandardError)
{
	public string CombinedOutput => string.IsNullOrWhiteSpace(StandardError)
		? StandardOutput
		: StandardOutput + Environment.NewLine + StandardError;
}

internal readonly record struct ParsedPackageRow(string Name, string Id, string Version, string AvailableVersion, string Source);

internal static class PackageProviderUtilities
{
	private static readonly Regex Ansi = new(@"\x1B\[[0-9;?]*[A-Za-z]", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

	public static string? FindWinget()
	{
		return FindOnPath("winget.exe")
			?? ExistingPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe"));
	}

	public static string? FindScoopScript()
	{
		foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
		{
			if (!Path.IsPathFullyQualified(directory.Trim('"')))
			{
				continue;
			}
			string candidate = Path.Combine(directory.Trim('"'), "scoop.ps1");
			if (File.Exists(candidate))
			{
				return candidate;
			}
		}

		string[] roots =
		{
			Environment.GetEnvironmentVariable("SCOOP") ?? string.Empty,
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop")
		};
		foreach (string root in roots.Where(value => !string.IsNullOrWhiteSpace(value)))
		{
			string candidate = Path.Combine(root, "apps", "scoop", "current", "bin", "scoop.ps1");
			if (File.Exists(candidate))
			{
				return candidate;
			}
		}

		return null;
	}

	public static IReadOnlyList<ParsedPackageRow> ParseWingetRows(string output)
	{
		var rows = new List<ParsedPackageRow>();
		bool table = false, available = false, source = false, search = false;
		foreach (string line in Lines(output))
		{
			if (Regex.IsMatch(line, @"^(Name|名称|名稱)\s+(Id|标识符|識別碼|标识)\s+(Version|版本)\b", RegexOptions.IgnoreCase))
			{
				table = true;
				available = Regex.IsMatch(line, @"Available|可用|可取得", RegexOptions.IgnoreCase);
				source = Regex.IsMatch(line, @"Source|来源|來源|源", RegexOptions.IgnoreCase);
				search = Regex.IsMatch(line, @"Match|匹配|符合", RegexOptions.IgnoreCase);
				continue;
			}
			if (!table || line.All(c => c == '-' || char.IsWhiteSpace(c)))
			{
				continue;
			}

			// Prefer padded columns, then parse the stable right-hand fields for full-width names.
			string[] cells = Regex.Split(line, @"\s{2,}");
			if (cells.Length >= 3 && !cells[1].Contains(' ') && !cells[2].Contains(' ') &&
				(!available || cells.Length < 4 || !cells[3].Contains(' ')) &&
				(!source || cells.Length >= 4))
			{
				int last = cells.Length - (source && cells.Length >= 4 ? 1 : 0);
				string next = available && last > 3 ? cells[3] : "";
				rows.Add(new(cells[0], cells[1], cells[2], next, last < cells.Length ? cells[^1] : ""));
				continue;
			}
			string[] parts = Regex.Split(line, @"\s+");
			int end = parts.Length - (source ? 1 : 0);
			if (end < 3)
			{
				continue;
			}
			bool hasNext = available && end >= 4 && LooksLikeVersion(parts[end - 1]) && LooksLikeVersion(parts[end - 2]);
			int id = end - (hasNext ? 3 : 2);
			if (search)
			{
				int match = Array.FindIndex(parts, 1, p => p.Contains('.') && !LooksLikeVersion(p));
				if (match > 0 && match + 1 < end)
				{
					id = match;
				}
			}
			if (id > 0 && LooksLikeVersion(parts[id + 1]))
			{
				rows.Add(new(string.Join(" ", parts, 0, id), parts[id], parts[id + 1],
					hasNext ? parts[id + 2] : "", source ? parts[^1] : ""));
			}
		}
		return rows;
	}

	private static bool LooksLikeVersion(string value) => Regex.IsMatch(value, @"^(?:[vV]?\d|Unknown|未知)");

	private static IEnumerable<string> Lines(string output) =>
		Ansi.Replace(output, "").Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

	public static IReadOnlyList<ParsedPackageRow> ParseScoopRows(string output)
	{
		var rows = new List<ParsedPackageRow>();
		bool table = false, status = false, source = false;
		foreach (string line in Lines(output))
		{
			if (Regex.IsMatch(line, @"^Name\s+(Installed\s+)?Version\b", RegexOptions.IgnoreCase))
			{
				table = true;
				status = line.Contains("Latest", StringComparison.OrdinalIgnoreCase);
				source = line.Contains("Source", StringComparison.OrdinalIgnoreCase);
				continue;
			}
			string[] parts = Regex.Split(line, @"\s+");
			if (!table || parts.Length < 2 || !Regex.IsMatch(parts[0], @"^[\w.+][\w.+-]*$"))
			{
				continue;
			}
			string bucket = source && parts.Length > 2 ? parts[2] : "";
			string next = status && parts.Length > 2 ? parts[2] : "";
			string id = bucket.Length > 0 ? bucket + "/" + parts[0] : parts[0];
			rows.Add(new(parts[0], id, parts[1], next, bucket));
		}
		return rows;
	}

	public static IReadOnlyList<string> ParseScoopSearchResults(string output)
	{
		var results = ParseScoopRows(output).Select(row => row.Id).ToList();
		if (results.Count == 0)
		{
			results.AddRange(Lines(output).Where(line => Regex.IsMatch(line, @"^[\w.-]+/[\w.+-]+$")));
		}
		return results.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
	}

	public static async Task<PackageCommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken token, Action<string>? log = null, bool keepRunningOnCancel = false)
	{
		token.ThrowIfCancellationRequested();
		ProcessStartInfo startInfo = new ProcessStartInfo(fileName)
		{
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		};
		if (Path.GetFileName(fileName).Equals("winget.exe", StringComparison.OrdinalIgnoreCase))
		{
			startInfo.StandardOutputEncoding = Encoding.UTF8;
			startInfo.StandardErrorEncoding = Encoding.UTF8;
		}
		foreach (string argument in arguments)
		{
			startInfo.ArgumentList.Add(argument);
		}

		using Process process = new() { StartInfo = startInfo };
		if (!process.Start())
		{
			throw new InvalidOperationException("无法启动包管理器命令。");
		}

		StringBuilder standardOutput = new StringBuilder();
		StringBuilder standardError = new StringBuilder();
		object outputSync = new object();
		CancellationToken readToken = keepRunningOnCancel ? CancellationToken.None : token;
		Task stdoutTask = PumpLinesAsync(process.StandardOutput, standardOutput, outputSync, log, readToken);
		Task stderrTask = PumpLinesAsync(process.StandardError, standardError, outputSync, log, readToken);
		try
		{
			await process.WaitForExitAsync(token).ConfigureAwait(false);
			await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
			return new PackageCommandResult(process.ExitCode, standardOutput.ToString(), standardError.ToString());
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
			if (keepRunningOnCancel)
			{
				// Do not release the installation lock until the package manager has exited.
				await process.WaitForExitAsync().ConfigureAwait(false);
				await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
				throw;
			}

			try
			{
				if (!process.HasExited)
				{
					process.Kill(entireProcessTree: true);
				}
			}
			catch (InvalidOperationException)
			{
			}
			catch (System.ComponentModel.Win32Exception)
			{
			}

			await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
			await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
			throw;
		}
	}

	public static async Task<PackageCommandResult> RunScoopAsync(IReadOnlyList<string> arguments, CancellationToken token, Action<string>? log = null, bool keepRunningOnCancel = false)
	{
		string scriptPath = FindScoopScript() ?? throw new InvalidOperationException("未检测到 Scoop。");
		string powershell = ExistingPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"))
			?? throw new InvalidOperationException("未找到 Windows PowerShell，无法调用 Scoop。");

		List<string> commandArguments = new List<string>
		{
			"-NoLogo", "-NoProfile", "-NonInteractive", "-File", scriptPath
		};
		commandArguments.AddRange(arguments);
		return await RunAsync(powershell, commandArguments, token, log, keepRunningOnCancel).ConfigureAwait(false);
	}

	public static string? TryReadInstalledVersion(UpdateProfile profile)
	{
		if (profile.Source is not (UpdateSource.WinGet or UpdateSource.Scoop) || string.IsNullOrWhiteSpace(profile.PackageId))
		{
			return null;
		}

		using CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
		try
		{
			return ReadInstalledVersionAsync(profile, timeout.Token).GetAwaiter().GetResult();
		}
		catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
		{
			return null;
		}
	}

	public static async Task<string?> ReadInstalledVersionAsync(UpdateProfile profile, CancellationToken token)
	{
		if (profile.Source == UpdateSource.WinGet)
		{
			string winget = FindWinget() ?? throw new InvalidOperationException("未检测到 WinGet。");
			string source = string.IsNullOrWhiteSpace(profile.PackageSource) ? "winget" : profile.PackageSource.Trim();
			PackageCommandResult result = await RunAsync(winget, WinGetListByIdArguments(profile.PackageId, source), token).ConfigureAwait(false);
			if (result.ExitCode != 0)
			{
				return null;
			}

			ParsedPackageRow? row = ParseWingetRows(result.CombinedOutput)
				.FirstOrDefault(item => string.Equals(item.Id, profile.PackageId, StringComparison.OrdinalIgnoreCase)
					&& (item.Source.Length == 0 || string.Equals(item.Source, source, StringComparison.OrdinalIgnoreCase)));
			return row?.Version;
		}

		if (profile.Source == UpdateSource.Scoop)
		{
			PackageCommandResult result = await RunScoopAsync(new[] { "list" }, token).ConfigureAwait(false);
			if (result.ExitCode != 0)
			{
				return null;
			}

			string requestedName = GetScoopName(profile.PackageId);
			string requestedBucket = GetScoopBucket(profile.PackageId);
			ParsedPackageRow? row = ParseScoopRows(result.CombinedOutput)
				.FirstOrDefault(item => string.Equals(item.Name, requestedName, StringComparison.OrdinalIgnoreCase)
					&& (requestedBucket.Length == 0 || item.Source.Length == 0 || string.Equals(item.Source, requestedBucket, StringComparison.OrdinalIgnoreCase)));
			return row?.Version;
		}

		return null;
	}

	public static IReadOnlyList<string> WinGetListByIdArguments(string packageId, string source)
	{
		ValidateCliValue(packageId, nameof(packageId), allowSlash: true);
		ValidateCliValue(source, nameof(source), allowSlash: true);
		return new[]
		{
			"list", "--id", packageId, "--exact", "--source", source,
			"--disable-interactivity"
		};
	}

	public static IReadOnlyList<string> WinGetUpgradeArguments(UpdateProfile profile, string version)
	{
		string source = string.IsNullOrWhiteSpace(profile.PackageSource) ? "winget" : profile.PackageSource.Trim();
		ValidateCliValue(profile.PackageId, nameof(profile.PackageId), allowSlash: true);
		ValidateCliValue(source, nameof(profile.PackageSource), allowSlash: true);
		if (!string.IsNullOrWhiteSpace(version))
		{
			ValidateCliValue(version, nameof(version), allowSlash: true);
		}

		List<string> arguments = new List<string>
		{
			"upgrade", "--id", profile.PackageId, "--exact", "--source", source,
			"--disable-interactivity"
		};
		if (!string.IsNullOrWhiteSpace(version))
		{
			arguments.Add("--version");
			arguments.Add(version);
		}
		if (profile.Silent)
		{
			arguments.Add("--silent");
		}

		return arguments;
	}

	public static string GetScoopName(string packageId)
	{
		int slash = packageId.LastIndexOf('/');
		return slash >= 0 ? packageId.Substring(slash + 1) : packageId;
	}

	public static string GetScoopBucket(string packageId)
	{
		int slash = packageId.IndexOf('/');
		return slash > 0 ? packageId.Substring(0, slash) : string.Empty;
	}

	public static void ValidateCliValue(string value, string parameterName, bool allowSlash)
	{
		if (string.IsNullOrWhiteSpace(value) || value.Split('/').Any(part => part is "" or "." or ".." || part.StartsWith('-')))
		{
			throw new ArgumentException("包 ID、版本和源名必须是非空值且不能以连字符开头。", parameterName);
		}

		for (int index = 0; index < value.Length; index++)
		{
			char character = value[index];
			bool allowed = char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '+' or '-' or '@' || allowSlash && character == '/';
			if (!allowed)
			{
				throw new ArgumentException("包 ID、版本和源名只能包含字母、数字、点、下划线、加号、连字符、@ 和斜杠。", parameterName);
			}
		}
	}

	public static void ValidateSearchQuery(string query)
	{
		if (string.IsNullOrWhiteSpace(query) || query.TrimStart().StartsWith("-", StringComparison.Ordinal)
			|| query.Any(char.IsControl))
		{
			throw new ArgumentException("搜索词不能为空、不能以连字符开头，也不能包含控制字符。", nameof(query));
		}
	}

	private static async Task PumpLinesAsync(StreamReader reader, StringBuilder destination, object sync, Action<string>? log, CancellationToken token)
	{
		while (await reader.ReadLineAsync(token).ConfigureAwait(false) is string line)
		{
			lock (sync)
			{
				destination.AppendLine(line);
			}

			try
			{
				log?.Invoke(line);
			}
			catch (Exception)
			{
				// A log consumer must not stop draining process output.
			}
		}
	}

	private static string? FindOnPath(string executable)
	{
		foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
		{
			if (!Path.IsPathFullyQualified(directory.Trim('"')))
			{
				continue;
			}
			string candidate = Path.Combine(directory.Trim('"'), executable);
			if (File.Exists(candidate))
			{
				return candidate;
			}
		}

		return null;
	}

	private static string? ExistingPath(string path)
	{
		return File.Exists(path) ? path : null;
	}
}
