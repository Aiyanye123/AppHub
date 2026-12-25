using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AppHub.Models;
using AppHub.Models.Updates;

namespace AppHub.Services.Updates;

public sealed class GitHubUpdateProvider : IUpdateProvider
{
	private const int MaxRateLimitAttempts = 4;
	private static readonly HttpClient SharedClient = CreateHttpClient();
	private readonly HttpClient _client;
	private static readonly SemaphoreSlim GlobalRequestLock = new SemaphoreSlim(1, 1);
	private static readonly object RateLimitSync = new object();
	private static readonly Regex OwnerPattern = new Regex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
	private static readonly Regex RepositoryPattern = new Regex(@"^[A-Za-z0-9_.-]{1,100}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
	private static readonly Regex TokenPattern = new Regex(@"^[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
	private static readonly Regex TokenizeAssetName = new Regex(@"[A-Za-z][A-Za-z0-9+.-]*", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
	private static readonly string[] InstallerExtensions = { ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".appxbundle" };
	private static readonly string[] PortableExtensions = { ".zip", ".7z", ".rar", ".tar", ".tar.gz", ".tar.xz", ".tgz", ".txz" };
	private static readonly string[] KnownExtensions =
	{
		".msixbundle", ".appxbundle", ".tar.gz", ".tar.xz", ".msix", ".appx", ".msi", ".exe", ".zip", ".7z", ".rar", ".tgz", ".txz", ".tar", ".dmg", ".pkg", ".deb", ".rpm"
	};

	private static DateTimeOffset _rateLimitUntilUtc;
	private readonly string _cacheRoot;
	private readonly Func<string?> _getToken;
	private readonly ConcurrentDictionary<RoundRepositoryKey, Lazy<Task<IReadOnlyList<GitHubRelease>>>> _roundRequests = new ConcurrentDictionary<RoundRepositoryKey, Lazy<Task<IReadOnlyList<GitHubRelease>>>>();

	public GitHubUpdateProvider(string cacheRoot, Func<string?> getToken) : this(cacheRoot, getToken, SharedClient) { }

	internal GitHubUpdateProvider(string cacheRoot, Func<string?> getToken, HttpClient client)
	{
		_client = client;
		if (string.IsNullOrWhiteSpace(cacheRoot))
		{
			throw new ArgumentException("An update cache directory is required.", nameof(cacheRoot));
		}

		_cacheRoot = Path.GetFullPath(cacheRoot);
		_getToken = getToken ?? throw new ArgumentNullException(nameof(getToken));
	}

	public async Task<UpdateCheckResult> CheckAsync(ApplicationItem app, bool prerelease, string lastReleaseId, Guid round, CancellationToken token)
	{
		ArgumentNullException.ThrowIfNull(app);
		token.ThrowIfCancellationRequested();

		UpdateProfile? profile = app.Update;
		string localVersion = UpdateVersionService.ReadLocal(app);
		if (profile == null || profile.Source != UpdateSource.GitHub)
		{
			throw new InvalidOperationException("GitHub 更新设置不存在。");
		}

		if (!TryParseRepository(profile.Repository, out string owner, out string repository))
		{
			throw new ArgumentException("GitHub 仓库地址必须为 owner/repository 或 github.com 仓库 URL。", nameof(app));
		}

		IReadOnlyList<GitHubRelease> releases = await GetReleasesForRoundAsync(owner, repository, round, token).ConfigureAwait(false);
		bool allowPrerelease = profile.IncludePrerelease ?? prerelease;
		UpdateCandidate candidate = SelectCandidate(releases, owner, repository, profile, allowPrerelease)
			?? throw new InvalidDataException("GitHub 仓库没有符合预发布设置的 Release。");
		UpdateStatus status = GetCandidateStatus(localVersion, candidate.Version, candidate.ReleaseId, lastReleaseId);

		return new UpdateCheckResult(localVersion, candidate, status);
	}

	internal static UpdateCandidate? SelectCandidate(string releaseJson, string repository, bool allowPrerelease, UpdateProfile profile)
	{
		ArgumentNullException.ThrowIfNull(profile);
		if (!TryParseRepository(repository, out string owner, out string repositoryName))
		{
			throw new ArgumentException("GitHub 仓库地址格式无效。", nameof(repository));
		}

		return SelectCandidate(ParseReleases(releaseJson), owner, repositoryName, profile, allowPrerelease);
	}

	internal static UpdateStatus GetCandidateStatus(string? localVersion, string? candidateVersion, string candidateReleaseId, string? lastReleaseId)
	{
		UpdateStatus status = UpdateVersionService.GetStatus(localVersion, candidateVersion);
		if (status == UpdateStatus.Unknown && !string.IsNullOrWhiteSpace(lastReleaseId))
		{
			return string.Equals(lastReleaseId, candidateReleaseId, StringComparison.Ordinal) ? UpdateStatus.Current : UpdateStatus.Different;
		}

		return status;
	}

	private static UpdateCandidate? SelectCandidate(IReadOnlyList<GitHubRelease> releases, string owner, string repository, UpdateProfile profile, bool allowPrerelease)
	{
		GitHubRelease? release = releases.FirstOrDefault(item => !item.Draft && (allowPrerelease || !item.Prerelease));
		if (release == null)
		{
			return null;
		}

		List<UpdateAsset> assets = release.Assets
			.Where(asset => IsTrustedReleaseAssetUrl(owner, repository, asset.Url))
			.ToList();
		return new UpdateCandidate
		{
			Version = UpdateVersionService.CleanVersion(release.TagName),
			ReleaseId = string.IsNullOrWhiteSpace(release.Id) ? release.TagName : release.Id,
			HomeUrl = release.HomeUrl,
			Notes = release.Notes,
			Assets = assets,
			Recommended = SelectRecommendedAsset(assets, profile)
		};
	}

	public static bool TryParseRepository(string? input, out string owner, out string repository)
	{
		owner = string.Empty;
		repository = string.Empty;
		if (string.IsNullOrWhiteSpace(input))
		{
			return false;
		}

		string value = input.Trim();
		string path;
		if (Uri.TryCreate(value, UriKind.Absolute, out Uri? uri))
		{
			if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
				|| !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
				|| !uri.IsDefaultPort || uri.UserInfo.Length != 0)
			{
				return false;
			}

			path = uri.AbsolutePath;
		}
		else
		{
			path = value;
		}

		string[] segments = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
		if (segments.Length != 2)
		{
			return false;
		}

		string parsedOwner;
		string parsedRepository;
		try
		{
			parsedOwner = Uri.UnescapeDataString(segments[0]);
			parsedRepository = Uri.UnescapeDataString(segments[1]);
		}
		catch (UriFormatException)
		{
			return false;
		}

		if (parsedRepository.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
		{
			parsedRepository = parsedRepository.Substring(0, parsedRepository.Length - 4);
		}

		if (!OwnerPattern.IsMatch(parsedOwner) || !RepositoryPattern.IsMatch(parsedRepository)
			|| parsedRepository is "." or "..")
		{
			return false;
		}

		owner = parsedOwner;
		repository = parsedRepository;
		return true;
	}

	public static string NormalizeRepository(string input)
	{
		if (!TryParseRepository(input, out string owner, out string repository))
		{
			throw new ArgumentException("The GitHub repository must be owner/repository or a github.com repository URL.", nameof(input));
		}

		return owner + "/" + repository;
	}

	public static bool IsTrustedReleaseAssetUrl(string repository, string assetUrl)
	{
		if (!TryParseRepository(repository, out string owner, out string repositoryName)
			|| !Uri.TryCreate(assetUrl, UriKind.Absolute, out Uri? uri)
			|| !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
			|| !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
			|| !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
		{
			return false;
		}

		if (uri.AbsolutePath.IndexOf("%2f", StringComparison.OrdinalIgnoreCase) >= 0
			|| uri.AbsolutePath.IndexOf("%5c", StringComparison.OrdinalIgnoreCase) >= 0)
		{
			return false;
		}

		string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
		return segments.Length == 6
			&& string.Equals(Uri.UnescapeDataString(segments[0]), owner, StringComparison.OrdinalIgnoreCase)
			&& string.Equals(Uri.UnescapeDataString(segments[1]), repositoryName, StringComparison.OrdinalIgnoreCase)
			&& string.Equals(segments[2], "releases", StringComparison.OrdinalIgnoreCase)
			&& string.Equals(segments[3], "download", StringComparison.OrdinalIgnoreCase)
			&& segments[4].Length > 0
			&& segments[5].Length > 0;
	}

	public static AssetMatchRule Remember(UpdateAsset asset)
	{
		ArgumentNullException.ThrowIfNull(asset);
		string extension = GetAssetExtension(asset.Name);
		string architecture = DetectArchitecture(asset.Name) ?? string.Empty;
		string[] ignored = { "x64", "amd64", "x86_64", "x86", "x32", "arm64", "aarch64", "arm", "windows", "win", "linux", "macos", "darwin", "setup", "installer", "portable" };
		string stem = extension.Length > 0 && asset.Name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
			? asset.Name.Substring(0, asset.Name.Length - extension.Length)
			: Path.GetFileNameWithoutExtension(asset.Name);
		List<string> includeKeywords = TokenizeAssetName.Matches(stem)
			.Select(match => match.Value)
			.Where(word => word.Length >= 3 && !word.Any(char.IsDigit) && !ignored.Contains(word, StringComparer.OrdinalIgnoreCase))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.Take(3)
			.ToList();

		return new AssetMatchRule
		{
			Architecture = architecture,
			Extension = extension,
			IncludeKeywords = includeKeywords,
			Confirmed = true
		};
	}

	public static bool Matches(UpdateAsset asset, UpdateProfile profile)
	{
		ArgumentNullException.ThrowIfNull(asset);
		ArgumentNullException.ThrowIfNull(profile);
		if (string.IsNullOrWhiteSpace(asset.Name))
		{
			return false;
		}
		if (ContainsAny(asset.Name, "linux", "darwin", "macos", "macosx", "osx", "symbols", "debug", ".pdb"))
		{
			return false;
		}

		AssetMatchRule? rule = profile.AssetRule;
		if (!string.IsNullOrWhiteSpace(rule?.Pattern))
		{
			try
			{
				if (!Regex.IsMatch(asset.Name, rule.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)))
				{
					return false;
				}
			}
			catch (ArgumentException)
			{
				return false;
			}
			catch (RegexMatchTimeoutException)
			{
				return false;
			}
		}

		string? assetArchitecture = DetectArchitecture(asset.Name);
		string requestedArchitecture = NormalizeArchitecture(rule?.Architecture);
		if (requestedArchitecture.Length == 0)
		{
			requestedArchitecture = GetCurrentArchitecture();
		}
		if (assetArchitecture != null && requestedArchitecture.Length > 0 && requestedArchitecture is not ("any" or "universal")
			&& !string.Equals(assetArchitecture, requestedArchitecture, StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}
		if (assetArchitecture == null && !string.IsNullOrWhiteSpace(rule?.Architecture) && requestedArchitecture is not ("any" or "universal"))
		{
			return false;
		}

		string extension = GetAssetExtension(asset.Name);
		if (!string.IsNullOrWhiteSpace(rule?.Extension) && !ExtensionMatches(extension, rule.Extension))
		{
			return false;
		}

		if (rule?.IncludeKeywords != null && rule.IncludeKeywords.Any(keyword =>
			!string.IsNullOrWhiteSpace(keyword) && asset.Name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0))
		{
			return false;
		}
		if (rule?.ExcludeKeywords != null && rule.ExcludeKeywords.Any(keyword =>
			!string.IsNullOrWhiteSpace(keyword) && asset.Name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0))
		{
			return false;
		}

		return profile.Mode switch
		{
			UpdateMode.Installer => InstallerExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase),
			UpdateMode.Portable => PortableExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase),
			UpdateMode.PackageManager => false,
			_ => !ContainsAny(asset.Name, "source")
		};
	}

	private static UpdateAsset? SelectRecommendedAsset(IReadOnlyList<UpdateAsset> assets, UpdateProfile profile)
	{
		List<UpdateAsset> matches = assets.Where(asset => Matches(asset, profile)).ToList();
		return matches.Count == 1 ? matches[0] : null;
	}

	private async Task<IReadOnlyList<GitHubRelease>> GetReleasesForRoundAsync(string owner, string repository, Guid round, CancellationToken token)
	{
		RoundRepositoryKey key = new RoundRepositoryKey(round, (owner + "/" + repository).ToLowerInvariant());
		Lazy<Task<IReadOnlyList<GitHubRelease>>> request = _roundRequests.GetOrAdd(key, _ => new Lazy<Task<IReadOnlyList<GitHubRelease>>>(
			() => GetReleasesAsync(owner, repository, token), LazyThreadSafetyMode.ExecutionAndPublication));
		IReadOnlyList<GitHubRelease> releases = await request.Value.WaitAsync(token).ConfigureAwait(false);
		if (_roundRequests.Count > 64)
		{
			foreach (KeyValuePair<RoundRepositoryKey, Lazy<Task<IReadOnlyList<GitHubRelease>>>> entry in _roundRequests)
			{
				if (entry.Key.Round != round && entry.Value.IsValueCreated && entry.Value.Value.IsCompleted)
				{
					_roundRequests.TryRemove(entry.Key, out _);
					if (_roundRequests.Count <= 48)
					{
						break;
					}
				}
			}
		}

		return releases;
	}

	private async Task<IReadOnlyList<GitHubRelease>> GetReleasesAsync(string owner, string repository, CancellationToken token)
	{
		string repositoryKey = owner + "/" + repository;
		string cacheKey = owner + "__" + repository;
		string metadataPath = Path.Combine(_cacheRoot, "http", cacheKey + ".json");
		string releasesDirectory = Path.Combine(_cacheRoot, "releases");
		await GlobalRequestLock.WaitAsync(token).ConfigureAwait(false);
		try
		{
			ThrowIfRateLimited();
			CacheRecord? cached = await ReadCacheAsync(metadataPath, releasesDirectory, cacheKey, token).ConfigureAwait(false);
			string body = await FetchReleaseBodyAsync(repositoryKey, metadataPath, releasesDirectory, cacheKey, cached, token).ConfigureAwait(false);
			return ParseReleases(body);
		}
		finally
		{
			GlobalRequestLock.Release();
		}
	}

	private async Task<string> FetchReleaseBodyAsync(string repository, string metadataPath, string releasesDirectory, string cacheKey, CacheRecord? cached, CancellationToken token)
	{
		Uri requestUri = new Uri("https://api.github.com/repos/" + repository + "/releases?per_page=100", UriKind.Absolute);
		for (int attempt = 0; attempt < MaxRateLimitAttempts; attempt++)
		{
			using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, requestUri);
			request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
			request.Headers.UserAgent.ParseAdd("AppHub-UpdateChecker/1.0");
			request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
			string? tokenValue = _getToken()?.Trim();
			if (!string.IsNullOrEmpty(tokenValue) && TokenPattern.IsMatch(tokenValue))
			{
				request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenValue);
			}

			if (cached?.ETag is string etag && EntityTagHeaderValue.TryParse(etag, out EntityTagHeaderValue? entityTag))
			{
				request.Headers.IfNoneMatch.Add(entityTag);
			}
			if (cached?.LastModified is DateTimeOffset lastModified)
			{
				request.Headers.IfModifiedSince = lastModified;
			}

			using HttpResponseMessage response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
			if (response.StatusCode == HttpStatusCode.NotModified)
			{
				if (cached != null)
				{
					return cached.Body;
				}

				cached = null;
				continue;
			}

			if (ShouldRetryForRateLimit(response))
			{
				TimeSpan backoff = GetBackoff(response, attempt);
				DateTimeOffset retryAt = DateTimeOffset.UtcNow + backoff;
				RememberRateLimit(retryAt);
				if (backoff > TimeSpan.FromSeconds(30) || attempt + 1 >= MaxRateLimitAttempts)
				{
					throw CreateRateLimitException(retryAt);
				}

				await Task.Delay(backoff, token).ConfigureAwait(false);
				continue;
			}

			response.EnsureSuccessStatusCode();
			string body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
			var record = new CacheRecord(body, response.Headers.ETag?.ToString(), response.Content.Headers.LastModified);
			await WriteCacheAsync(metadataPath, releasesDirectory, cacheKey, record, token).ConfigureAwait(false);
			return body;
		}

		throw new InvalidOperationException("GitHub API 限流重试次数已用完，请稍后再试。");
	}

	private static bool ShouldRetryForRateLimit(HttpResponseMessage response)
	{
		if (response.StatusCode == (HttpStatusCode)429)
		{
			return true;
		}
		if (response.StatusCode != HttpStatusCode.Forbidden)
		{
			return false;
		}

		return response.Headers.RetryAfter != null
			|| response.Headers.TryGetValues("x-ratelimit-remaining", out IEnumerable<string>? remainingValues)
				&& remainingValues.Any(value => value == "0");
	}

	private static TimeSpan GetBackoff(HttpResponseMessage response, int attempt)
	{
		TimeSpan? delay = response.Headers.RetryAfter?.Delta;
		if (delay == null && response.Headers.RetryAfter?.Date is DateTimeOffset retryDate)
		{
			delay = retryDate - DateTimeOffset.UtcNow;
		}
		if (delay == null && response.Headers.TryGetValues("x-ratelimit-reset", out IEnumerable<string>? resetValues)
			&& long.TryParse(resetValues.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out long resetTimestamp))
		{
			try
			{
				delay = DateTimeOffset.FromUnixTimeSeconds(resetTimestamp) - DateTimeOffset.UtcNow;
			}
			catch (ArgumentOutOfRangeException)
			{
				delay = null;
			}
		}

		TimeSpan selected = delay ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
		if (selected < TimeSpan.FromSeconds(1))
		{
			return TimeSpan.FromSeconds(1);
		}

		return selected;
	}

	private static IReadOnlyList<GitHubRelease> ParseReleases(string json)
	{
		using JsonDocument document = JsonDocument.Parse(json);
		if (document.RootElement.ValueKind != JsonValueKind.Array)
		{
			throw new JsonException("GitHub releases response must be a JSON array.");
		}

		List<GitHubRelease> releases = new List<GitHubRelease>();
		int order = 0;
		foreach (JsonElement item in document.RootElement.EnumerateArray())
		{
			if (item.ValueKind != JsonValueKind.Object)
			{
				continue;
			}

			string tagName = GetString(item, "tag_name");
			if (tagName.Length == 0)
			{
				continue;
			}

			List<UpdateAsset> assets = new List<UpdateAsset>();
			if (item.TryGetProperty("assets", out JsonElement assetsElement) && assetsElement.ValueKind == JsonValueKind.Array)
			{
				foreach (JsonElement assetElement in assetsElement.EnumerateArray())
				{
					if (assetElement.ValueKind != JsonValueKind.Object)
					{
						continue;
					}

					string name = GetString(assetElement, "name");
					string url = GetString(assetElement, "browser_download_url");
					long size = assetElement.TryGetProperty("size", out JsonElement sizeElement) && sizeElement.TryGetInt64(out long parsedSize) ? parsedSize : 0L;
					string? digest = GetNullableString(assetElement, "digest");
					if (name.Length > 0 && url.Length > 0)
					{
						assets.Add(new UpdateAsset(name, url, size, digest));
					}
				}
			}

			DateTimeOffset? timestamp = GetDate(item, "published_at") ?? GetDate(item, "created_at");
			releases.Add(new GitHubRelease(
				GetString(item, "id"),
				tagName,
				GetString(item, "html_url"),
				GetString(item, "body"),
				GetBoolean(item, "draft"),
				GetBoolean(item, "prerelease"),
				timestamp,
				order++,
				assets));
		}

		return releases.OrderByDescending(release => release.Timestamp ?? DateTimeOffset.MinValue).ThenBy(release => release.Order).ToList();
	}

	private static HttpClient CreateHttpClient()
	{
		HttpClient client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
		client.Timeout = TimeSpan.FromSeconds(30);
		return client;
	}

	private static bool IsTrustedReleaseAssetUrl(string owner, string repository, string assetUrl)
	{
		return IsTrustedReleaseAssetUrl(owner + "/" + repository, assetUrl);
	}

	private static string GetString(JsonElement item, string propertyName)
	{
		if (!item.TryGetProperty(propertyName, out JsonElement value))
		{
			return string.Empty;
		}

		return value.ValueKind switch
		{
			JsonValueKind.String => value.GetString() ?? string.Empty,
			JsonValueKind.Number => value.GetRawText(),
			_ => string.Empty
		};
	}

	private static string? GetNullableString(JsonElement item, string propertyName)
	{
		return item.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
	}

	private static bool GetBoolean(JsonElement item, string propertyName)
	{
		return item.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.True;
	}

	private static DateTimeOffset? GetDate(JsonElement item, string propertyName)
	{
		return item.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String
			&& DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset timestamp)
			? timestamp
			: null;
	}

	private static string? DetectArchitecture(string assetName)
	{
		if (Regex.IsMatch(assetName, @"(?<![A-Za-z0-9])(?:arm64|aarch64)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)))
		{
			return "arm64";
		}
		if (Regex.IsMatch(assetName, @"(?<![A-Za-z0-9])(?:x64|amd64|x86_64|win64|64bit)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)))
		{
			return "x64";
		}
		if (Regex.IsMatch(assetName, @"(?<![A-Za-z0-9])(?:x86|i[3-6]86|ia32|win32|32bit)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)))
		{
			return "x86";
		}
		if (Regex.IsMatch(assetName, @"(?<![A-Za-z0-9])(?:armv7|armhf)(?![A-Za-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)))
		{
			return "arm";
		}

		return null;
	}

	private static string NormalizeArchitecture(string? architecture)
	{
		string value = architecture?.Trim().ToLowerInvariant() ?? string.Empty;
		return value switch
		{
			"x64" or "amd64" or "x86_64" or "win64" or "64bit" => "x64",
			"x86" or "i386" or "i486" or "i586" or "i686" or "ia32" or "win32" or "32bit" => "x86",
			"arm64" or "aarch64" => "arm64",
			"arm" or "armv7" or "armhf" => "arm",
			"any" or "universal" => value,
			_ => string.Empty
		};
	}

	private static string GetCurrentArchitecture()
	{
		return RuntimeInformation.ProcessArchitecture switch
		{
			Architecture.X64 => "x64",
			Architecture.X86 => "x86",
			Architecture.Arm64 => "arm64",
			Architecture.Arm => "arm",
			_ => string.Empty
		};
	}

	private static string GetAssetExtension(string name)
	{
		string fileName = Path.GetFileName(name).ToLowerInvariant();
		return KnownExtensions.FirstOrDefault(extension => fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
			?? Path.GetExtension(fileName);
	}

	private static bool ExtensionMatches(string assetExtension, string ruleExtension)
	{
		string normalized = ruleExtension.Trim().ToLowerInvariant();
		if (!normalized.StartsWith(".", StringComparison.Ordinal))
		{
			normalized = "." + normalized;
		}

		return string.Equals(assetExtension, normalized, StringComparison.OrdinalIgnoreCase);
	}

	private static bool ContainsAny(string value, params string[] terms)
	{
		return terms.Any(term => value.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0);
	}

	private static void ThrowIfRateLimited()
	{
		DateTimeOffset retryAt;
		lock (RateLimitSync)
		{
			retryAt = _rateLimitUntilUtc;
		}

		if (retryAt > DateTimeOffset.UtcNow)
		{
			throw CreateRateLimitException(retryAt);
		}
	}

	private static void RememberRateLimit(DateTimeOffset retryAt)
	{
		lock (RateLimitSync)
		{
			if (retryAt > _rateLimitUntilUtc)
			{
				_rateLimitUntilUtc = retryAt;
			}
		}
	}

	private static InvalidOperationException CreateRateLimitException(DateTimeOffset retryAt)
	{
		return new InvalidOperationException("GitHub API 请求被限流，请于 " + retryAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture) + " 后重试。");
	}

	private static async Task<CacheRecord?> ReadCacheAsync(string metadataPath, string releasesDirectory, string cacheKey, CancellationToken token)
	{
		string bodyPath = Path.Combine(releasesDirectory, cacheKey + ".json");
		if (!File.Exists(metadataPath) || !File.Exists(bodyPath))
		{
			return null;
		}
		try
		{
			var meta = JsonSerializer.Deserialize<HttpCacheMetadata>(await File.ReadAllTextAsync(metadataPath, token).ConfigureAwait(false));
			var cached = JsonSerializer.Deserialize<CachedReleaseBody>(await File.ReadAllTextAsync(bodyPath, token).ConfigureAwait(false));
			// Partial writes must result in a fresh fetch, never an ETag attached to the wrong content.
			return meta != null && meta.Generation != Guid.Empty && cached?.Generation == meta.Generation
				? new CacheRecord(cached.Body, meta.ETag, meta.LastModified) : null;
		}
		catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	private static async Task WriteCacheAsync(string metadataPath, string releasesDirectory, string cacheKey, CacheRecord record, CancellationToken token)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(metadataPath)!);
		Directory.CreateDirectory(releasesDirectory);
		Guid generation = Guid.NewGuid();
		string bodyPath = Path.Combine(releasesDirectory, cacheKey + ".json");
		var body = new CachedReleaseBody(generation, record.Body);
		var meta = new HttpCacheMetadata(generation, record.ETag, record.LastModified);
		await File.WriteAllTextAsync(bodyPath + ".tmp", JsonSerializer.Serialize(body), token).ConfigureAwait(false);
		File.Move(bodyPath + ".tmp", bodyPath, true);
		await File.WriteAllTextAsync(metadataPath + ".tmp", JsonSerializer.Serialize(meta), token).ConfigureAwait(false);
		File.Move(metadataPath + ".tmp", metadataPath, true);
	}

	private readonly record struct RoundRepositoryKey(Guid Round, string Repository);

	private sealed record GitHubRelease(string Id, string TagName, string HomeUrl, string Notes, bool Draft, bool Prerelease, DateTimeOffset? Timestamp, int Order, IReadOnlyList<UpdateAsset> Assets);

	private sealed record CacheRecord(string Body, string? ETag, DateTimeOffset? LastModified);
	private sealed record HttpCacheMetadata(Guid Generation, string? ETag, DateTimeOffset? LastModified);
	private sealed record CachedReleaseBody(Guid Generation, string Body);
}
