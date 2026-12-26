using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AppHub.Models;
using AppHub.Models.Updates;
using Microsoft.VisualBasic.FileIO;

namespace AppHub.Services.Updates;

internal sealed class UpdateDownloadService(Func<string?> getToken, HttpClient client)
{
	private const long MaxBytes = 8L * 1024 * 1024 * 1024;
	private readonly SemaphoreSlim _slots = new(2);

	public async Task<string> DownloadAsync(ApplicationItem app, UpdateAsset asset, IProgress<int> progress,
		CancellationToken token, IProgress<string>? diagnostics = null)
	{
		if (app.SourceType == SourceType.Folder || app.Update is not { } profile ||
			!GitHubUpdateProvider.IsTrustedReleaseAssetUrl(profile.Repository, asset.Url) ||
			!Uri.TryCreate(asset.Url, UriKind.Absolute, out var uri) ||
			asset.Name.Length == 0 || asset.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
			Path.GetFileName(asset.Name) != asset.Name || asset.Name.EndsWith('.') || asset.Name.EndsWith(' ') ||
			asset.Size is <= 0 or > MaxBytes)
		{
			throw new InvalidDataException("下载来源、文件名或大小无效，请访问发布页。");
		}
		PortablePaths.RelativePath(asset.Name);
		string target = PortablePaths.LocalPath(app.TargetPath);
		string folder = Path.GetDirectoryName(target) ?? throw new IOException("请检查应用的目标路径。");
		PortablePaths.RequireDirectory(folder);
		string partial = Path.Combine(folder, $".apphub-{Guid.NewGuid():N}.partial");

		await _slots.WaitAsync(token);
		try
		{
			var result = await OpenAssetAsync(client, getToken, profile.Repository, asset.Id, uri, token, diagnostics).ConfigureAwait(false);
			using var response = result.Response;
			Uri source = result.Source;
			if (response.Content.Headers.ContentLength is long length && length != asset.Size)
			{
				throw new UpdateRequestException("下载校验", source, $"文件大小与发布记录不符（{length} / {asset.Size} 字节）");
			}
			await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
			var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
			try
			{
				await using (output)
				{
					await SaveAsync(stream, source, output, asset, progress, token).ConfigureAwait(false);
				}
				// Mark the download before exposing it under an executable name.
				if (new DriveInfo(Path.GetPathRoot(target)!).DriveFormat == "NTFS")
				{
					await File.WriteAllTextAsync(partial + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", token).ConfigureAwait(false);
				}
				token.ThrowIfCancellationRequested();
				return PublishFile(partial, target, asset.Name);
			}
			catch
			{
				if (File.Exists(partial))
				{
					FileSystem.DeleteFile(partial, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
				}
				throw;
			}
		}
		catch (UnauthorizedAccessException ex)
		{
			throw new IOException($"无法写入启动程序所在目录，请检查权限：{folder}", ex);
		}
		finally
		{
			_slots.Release();
		}
	}

	private static string PublishFile(string partial, string target, string name)
	{
		string folder = Path.GetDirectoryName(target)!;
		string stem = Path.GetFileNameWithoutExtension(name);
		string extension = Path.GetExtension(name);
		for (int i = 0; i < 10000; i++)
		{
			string file = Path.Combine(folder, i == 0 ? name : $"{stem} ({i}){extension}");
			if (PortablePaths.Comparer.Equals(file, target) || PortablePaths.Attributes(file) != null)
			{
				continue;
			}
			try
			{
				File.Move(partial, file);
				return file;
			}
			catch (IOException) when (PortablePaths.Attributes(file) != null)
			{
				// Another download claimed this name first.
			}
		}
		throw new IOException($"同名文件过多，请整理目录：{folder}");
	}

	internal static async Task<(HttpResponseMessage Response, Uri Source)> OpenAssetAsync(HttpClient client,
		Func<string?> getToken, string repository, long assetId, Uri browserUrl,
		CancellationToken token, IProgress<string>? diagnostics = null)
	{
		// Build the authenticated endpoint from the validated repository, never from a redirect.
		Uri uri = browserUrl;
		if (assetId > 0)
		{
			string repo = GitHubUpdateProvider.NormalizeRepository(repository);
			uri = new Uri($"https://api.github.com/repos/{repo}/releases/assets/{assetId}");
		}
		for (int hop = 0; hop <= 5; hop++)
		{
			bool api = hop == 0 && assetId > 0;
			if (!api && (uri.Scheme != "https" || uri.UserInfo.Length != 0 || !uri.IsDefaultPort ||
				uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"
					or "github-releases.githubusercontent.com")))
			{
				throw new UpdateRequestException("下载跳转", uri, "已拦截非 HTTPS 或未授权地址");
			}
			using var request = api
				? GitHubHttp.CreateApiRequest(uri, "application/octet-stream", getToken())
				: new HttpRequestMessage(HttpMethod.Get, uri);
			string stage = hop == 0 ? "请求发布资源" : $"下载跳转 {hop}";
			var response = await GitHubHttp.SendAsync(client, request, stage, token).ConfigureAwait(false);
			if (response.StatusCode == HttpStatusCode.OK)
			{
				return (response, uri);
			}
			using (response)
			{
				if (api && response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.TooManyRequests)
				{
					diagnostics?.Report($"资源 API 返回 HTTP {(int)response.StatusCode}，改用公开发布链接。");
					uri = browserUrl;
					continue;
				}
				if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
					response.Headers.Location == null || !Uri.TryCreate(uri, response.Headers.Location, out var next))
				{
					throw new UpdateRequestException(stage, uri, response.StatusCode);
				}
				uri = next;
			}
		}
		throw new UpdateRequestException("下载跳转", uri, "重定向次数过多");
	}

	private static async Task SaveAsync(Stream source, Uri uri, FileStream file, UpdateAsset asset, IProgress<int> progress, CancellationToken token)
	{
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
				int n;
				try
				{
					n = await source.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
				}
				catch (Exception ex) when (!token.IsCancellationRequested && ex is IOException or HttpRequestException or OperationCanceledException)
				{
					throw new UpdateRequestException("读取下载数据", uri, ex);
				}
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
				throw new UpdateRequestException("读取下载数据", uri, $"下载不完整（{total} / {asset.Size} 字节）");
			}
			if (digest != null && !string.Equals("sha256:" + Convert.ToHexString(digest.GetHashAndReset()),
				asset.Digest, StringComparison.OrdinalIgnoreCase))
			{
				throw new InvalidDataException("发布摘要不匹配或不支持，已阻止使用此文件。");
			}
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(buffer);
		}
	}
}
