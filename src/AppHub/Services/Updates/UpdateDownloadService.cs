using System;
using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AppHub.Models.Updates;

namespace AppHub.Services.Updates;

internal sealed class UpdateDownloadService(string cacheRoot)
{
	private const long MaxBytes = 8L * 1024 * 1024 * 1024;
	private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
	{
		Timeout = TimeSpan.FromSeconds(60)
	};
	private readonly SemaphoreSlim _slots = new(2);

	public async Task<string> DownloadAsync(UpdateProfile profile, UpdateAsset asset, IProgress<int> progress, CancellationToken token)
	{
		if (!GitHubUpdateProvider.IsTrustedReleaseAssetUrl(profile.Repository, asset.Url) ||
			!Uri.TryCreate(asset.Url, UriKind.Absolute, out var uri) ||
			asset.Name.Length == 0 || asset.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
			Path.GetFileName(asset.Name) != asset.Name || asset.Name.EndsWith('.') || asset.Name.EndsWith(' ') ||
			asset.Size is <= 0 or > MaxBytes)
		{
			throw new InvalidDataException("下载来源、文件名或大小无效，请访问发布页。");
		}
		PortablePaths.RelativePath(asset.Name);

		await _slots.WaitAsync(token);
		try
		{
			string folder = Path.Combine(cacheRoot, "downloads", Guid.NewGuid().ToString("N"));
			PortablePaths.RejectLinks(folder);
			Directory.CreateDirectory(folder);
			string file = Path.Combine(folder, asset.Name);
			using var response = await GetAsync(uri, token).ConfigureAwait(false);
			if (response.Content.Headers.ContentLength is long length && length != asset.Size)
			{
				throw new InvalidDataException("下载大小与发布记录不符。");
			}
			await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
			await SaveAsync(stream, file + ".partial", asset, progress, token).ConfigureAwait(false);
			token.ThrowIfCancellationRequested();
			File.Move(file + ".partial", file);
			// Preserve the Internet security zone when the file system supports alternate streams.
			if (new DriveInfo(Path.GetPathRoot(file)!).DriveFormat == "NTFS")
			{
				await File.WriteAllTextAsync(file + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", token).ConfigureAwait(false);
			}
			return file;
		}
		finally
		{
			_slots.Release();
		}
	}

	private static async Task<HttpResponseMessage> GetAsync(Uri uri, CancellationToken token)
	{
		for (int hop = 0; hop <= 5; hop++)
		{
			if (uri.Scheme != "https" || uri.UserInfo.Length != 0 || !uri.IsDefaultPort ||
				uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"
					or "github-releases.githubusercontent.com"))
			{
				throw new InvalidDataException("下载跳转到了未授权的网站。");
			}
			using var request = new HttpRequestMessage(HttpMethod.Get, uri);
			request.Headers.UserAgent.ParseAdd("AppHub/1.0");
			var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
			if (response.StatusCode == System.Net.HttpStatusCode.OK)
			{
				return response;
			}
			using (response)
			{
				if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location == null)
				{
					throw new HttpRequestException($"下载失败 (HTTP {(int)response.StatusCode})");
				}
				uri = new Uri(uri, response.Headers.Location);
			}
		}
		throw new InvalidDataException("下载跳转次数过多。");
	}

	private static async Task SaveAsync(Stream source, string path, UpdateAsset asset, IProgress<int> progress, CancellationToken token)
	{
		await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
		using var digest = string.IsNullOrWhiteSpace(asset.Digest) ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
		try
		{
			long total = 0;
			int last = -1;
			while (true)
			{
				timeout.CancelAfter(TimeSpan.FromSeconds(60));
				int n = await source.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
				if (n == 0)
				{
					break;
				}
				total += n;
				if (total > asset.Size)
				{
					throw new InvalidDataException("内容超过发布包大小。");
				}
				digest?.AppendData(buffer, 0, n);
				await file.WriteAsync(buffer.AsMemory(0, n), token).ConfigureAwait(false);
				int percent = (int)(total * 100 / asset.Size);
				if (percent != last)
				{
					progress.Report(percent);
					last = percent;
				}
			}
			if (total != asset.Size)
			{
				throw new InvalidDataException("下载不完整，请重试。");
			}
			if (digest != null && !string.Equals("sha256:" + Convert.ToHexString(digest.GetHashAndReset()),
				asset.Digest, StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidDataException("发布摘要不匹配或不支持，已阻止使用此文件。");
			}
		}
		catch (OperationCanceledException) when (!token.IsCancellationRequested)
		{
			throw new IOException("下载超时，请重试。");
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(buffer);
		}
	}
}
