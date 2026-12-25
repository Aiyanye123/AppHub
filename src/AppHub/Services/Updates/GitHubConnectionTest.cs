using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AppHub.Services.Updates;

internal static class GitHubConnectionTest
{
	// Independent public endpoints let us test the download route even if metadata fails.
	private static readonly Uri Api = new("https://api.github.com/repos/cli/cli");
	private static readonly Uri Archive = new("https://github.com/cli/cli/releases/download/v2.65.0/gh_2.65.0_windows_amd64.zip");

	internal static async Task<string> CheckApiAsync(HttpClient client, CancellationToken token)
	{
		using var request = GitHubHttp.CreateApiRequest(Api, "application/vnd.github+json", null);
		using var response = await GitHubHttp.SendAsync(client, request, "访问 API", token).ConfigureAwait(false);
		if (!response.IsSuccessStatusCode)
		{
			throw new UpdateRequestException("访问 API", Api, response.StatusCode);
		}
		await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
		using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
		if (json.RootElement.ValueKind != JsonValueKind.Object ||
			!json.RootElement.TryGetProperty("full_name", out var name) || name.ValueKind != JsonValueKind.String ||
			!name.ValueEquals("cli/cli"))
		{
			throw new InvalidDataException("返回内容不是预期的仓库信息");
		}
		return Api.Host;
	}

	internal static async Task<string> CheckDownloadAsync(HttpClient client, CancellationToken token)
	{
		// Do not send stored credentials through an unconfirmed proxy or save the test archive.
		var result = await UpdateDownloadService.OpenAssetAsync(client, () => null, "cli/cli", 218451899, Archive, token)
			.ConfigureAwait(false);
		using var response = result.Response;
		await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
		var header = new byte[4];
		await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
		if (!header.AsSpan().SequenceEqual("PK\x03\x04"u8))
		{
			throw new InvalidDataException($"{result.Source.Host} 未返回 ZIP 数据，请检查代理拦截");
		}
		return result.Source.Host;
	}
}
