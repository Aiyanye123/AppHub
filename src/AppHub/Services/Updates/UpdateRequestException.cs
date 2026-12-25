using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.RegularExpressions;

namespace AppHub.Services.Updates;

// Only the sanitized message and diagnostic may enter the job history or log.
internal sealed class UpdateRequestException : IOException
{
	public string Diagnostic { get; }

	public UpdateRequestException(string stage, Uri uri, HttpStatusCode status)
		: this(stage, uri, $"HTTP {(int)status} ({status})") { }

	public UpdateRequestException(string stage, Uri uri, string reason)
		: base($"{stage}失败 · {uri.Host} · {reason}")
	{
		Diagnostic = $"{stage} · {uri.Scheme}://{uri.Authority}";
	}

	public UpdateRequestException(string stage, Uri uri, Exception cause)
		: base($"{stage}失败 · {uri.Host} · {Describe(cause)}", cause)
	{
		var chain = new List<string>();
		for (Exception? error = cause; error != null; error = error.InnerException)
		{
			chain.Add($"{error.GetType().Name}: {SafeMessage(error.Message)}");
		}
		Diagnostic = $"{stage} · {uri.Host} · {string.Join(" → ", chain)}";
	}

	internal static string Describe(Exception cause)
	{
		var root = cause.GetBaseException();
		return cause switch
		{
			OperationCanceledException or TimeoutException => "连接或读取超时，请重试",
			HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status} ({status})",
			HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "域名解析失败，请检查 DNS",
			HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError } => "代理隧道连接失败，请检查更新代理",
			HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } or AuthenticationException =>
				"TLS 连接失败，请检查代理或证书",
			_ when root is SocketException socket => $"网络连接失败 ({socket.SocketErrorCode})",
			_ when root.Message.Contains("unexpected EOF", StringComparison.OrdinalIgnoreCase) => "连接被提前断开，请检查代理或网络",
			HttpRequestException when root == cause => "网络请求失败，请检查更新代理或网络连接",
			_ => SafeMessage(root.Message)
		};
	}

	private static string SafeMessage(string message)
	{
		// Redirect URLs carry temporary signatures. Never log them or bearer credentials.
		string text = Regex.Replace(message, @"(?i)https?://\S+|bearer\s+\S+|\?\S+", "[已隐藏]");
		text = text.ReplaceLineEndings(" ");
		return text.Length <= 300 ? text : text[..300] + "…";
	}
}
