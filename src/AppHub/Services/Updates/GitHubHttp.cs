using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AppHub.Services.Updates;

internal static class GitHubHttp
{
	private static readonly Regex TokenPattern = new Regex(@"^[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

	internal static Uri? ParseProxy(string? address)
	{
		if (string.IsNullOrWhiteSpace(address))
		{
			return null;
		}
		if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out Uri? uri) ||
			uri.Scheme is not ("http" or "https" or "socks5") || uri.Host.Length == 0 ||
			uri.Port <= 0 || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" ||
			uri.Query.Length != 0 || uri.Fragment.Length != 0)
		{
			throw new ArgumentException("请输入 HTTP、HTTPS 或 SOCKS5 代理地址和端口，不含账号、密码或路径。");
		}
		return uri;
	}

	internal static HttpClient CreateClient(Uri? proxy)
	{
		var handler = new HttpClientHandler
		{
			AllowAutoRedirect = false,
			UseCookies = false,
			Proxy = proxy == null ? null : new WebProxy(proxy)
		};
		var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
		client.DefaultRequestHeaders.UserAgent.ParseAdd("AppHub-UpdateChecker/1.0");
		return client;
	}

	internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request,
		string stage, CancellationToken token)
	{
		try
		{
			return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
		}
		catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException)
		{
			throw new UpdateRequestException(stage, request.RequestUri!, ex);
		}
	}

	internal static HttpRequestMessage CreateApiRequest(Uri uri, string mediaType, string? token)
	{
		var request = new HttpRequestMessage(HttpMethod.Get, uri);
		request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
		request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
		string? value = token?.Trim();
		if (uri is { Scheme: "https", Host: "api.github.com", IsDefaultPort: true, UserInfo.Length: 0 } &&
			!string.IsNullOrEmpty(value) && TokenPattern.IsMatch(value))
		{
			request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", value);
		}
		return request;
	}
}
