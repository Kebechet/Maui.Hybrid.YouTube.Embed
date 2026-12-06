using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shiny.Net.HttpServer;
using Shouldly;
using Xunit;

namespace Kebechet.Maui.Hybrid.YouTube.Embed.Tests;

/// <summary>
/// Runs the real loopback server: every request goes through a socket on 127.0.0.1.
/// </summary>
public sealed class LocalServerYouTubeEmbedUrlProviderTests : IAsyncDisposable
{
	private const string VideoId = "M7lc1UVf-VE";

	private readonly LocalServerYouTubeEmbedUrlProvider _localServerYouTubeEmbedUrlProvider = new();
	private readonly HttpClient _httpClient = new();

	private static CancellationToken _cancellationToken => TestContext.Current.CancellationToken;

	public async ValueTask DisposeAsync()
	{
		_httpClient.Dispose();
		await _localServerYouTubeEmbedUrlProvider.DisposeAsync();
	}

	[Fact]
	public async Task GetEmbedUrlAsync_WithRange_ReturnsLoopbackUrlCarryingVideoAndRange()
	{
		// Act
		var embedUrl = await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(45), _cancellationToken);

		// Assert
		var embedUri = new Uri(embedUrl);
		embedUri.Scheme.ShouldBe("http");
		embedUri.Host.ShouldBe("127.0.0.1");
		embedUri.Segments.Length.ShouldBe(3);
		embedUri.Segments.Last().ShouldBe(VideoId);
		embedUri.Query.ShouldBe("?start=30&end=45");
	}

	[Fact]
	public async Task GetEmbedUrlAsync_CalledConcurrently_ServesEveryUrlFromOnePort()
	{
		// Act
		var embedUrls = await Task.WhenAll(Enumerable.Range(0, 10)
			.Select(_ => _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken).AsTask()));

		// Assert
		embedUrls
			.Distinct()
			.Count()
			.ShouldBe(1);
	}

	[Fact]
	public async Task Get_HandedOutUrl_ServesPageEmbeddingYouTubeWithRange()
	{
		// Arrange
		var embedUrl = await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(45), _cancellationToken);

		// Act
		using var response = await _httpClient.GetAsync(embedUrl, _cancellationToken);

		// Assert
		response.StatusCode.ShouldBe(HttpStatusCode.OK);
		response.Content.Headers.ContentType!.MediaType.ShouldBe("text/html");
		var page = await response.Content.ReadAsStringAsync(_cancellationToken);
		page.ShouldContain($"src=\"https://www.youtube.com/embed/{VideoId}?start=30&amp;end=45\"");
		page.ShouldContain("allowfullscreen");
	}

	[Fact]
	public async Task Get_HandedOutUrl_SendsSecurityHeaders()
	{
		// Arrange
		var embedUrl = await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken);

		// Act
		using var response = await _httpClient.GetAsync(embedUrl, _cancellationToken);

		// Assert
		response.Headers.GetValues("Content-Security-Policy").Single().ShouldStartWith("default-src 'none'; frame-src https://*.youtube.com;");
		response.Headers.GetValues("Referrer-Policy").Single().ShouldBe("strict-origin-when-cross-origin");
		response.Headers.GetValues("X-Content-Type-Options").Single().ShouldBe("nosniff");
		response.Headers.GetValues("Cache-Control").Single().ShouldBe("no-store");
	}

	[Fact]
	public async Task Get_DifferentPathToken_ReturnsNotFound()
	{
		// Arrange
		var embedUri = new Uri(await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken));
		var foreignTokenUrl = $"http://127.0.0.1:{embedUri.Port}/{new string('0', 32)}/{VideoId}";

		// Act
		using var response = await _httpClient.GetAsync(foreignTokenUrl, _cancellationToken);

		// Assert
		response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
	}

	[Theory]
	[InlineData("M7lc1UVf-V")]
	[InlineData("M7lc1UVf-VEE")]
	[InlineData("M7lc1UVf%3CVE")]
	public async Task Get_InvalidVideoId_ReturnsNotFound(string invalidVideoId)
	{
		// Arrange
		var embedUrl = await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken);

		// Act
		using var response = await _httpClient.GetAsync(embedUrl.Replace(VideoId, invalidVideoId), _cancellationToken);

		// Assert
		response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
	}

	[Theory]
	[InlineData("?start=abc")]
	[InlineData("?start=-1")]
	[InlineData("?end=1.5")]
	[InlineData("?end=99999999999")]
	public async Task Get_MalformedRange_ReturnsBadRequest(string query)
	{
		// Arrange
		var embedUrl = await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken);

		// Act
		using var response = await _httpClient.GetAsync($"{embedUrl}{query}", _cancellationToken);

		// Assert
		response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
	}

	[Theory]
	[InlineData("attacker.example")]
	[InlineData("localhost")]
	[InlineData("192.168.1.20")]
	public async Task Get_ForeignHostHeader_ReturnsBadRequest(string host)
	{
		// Arrange
		var embedUrl = await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken);
		using var request = new HttpRequestMessage(HttpMethod.Get, embedUrl);
		request.Headers.Host = host;

		// Act
		using var response = await _httpClient.SendAsync(request, _cancellationToken);

		// Assert
		response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
	}

	[Fact]
	public async Task Get_ForeignHostHeaderOnUnknownPath_ReturnsBadRequestBeforeRouting()
	{
		// Arrange
		var embedUri = new Uri(await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken));
		using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{embedUri.Port}/no-such-path");
		request.Headers.Host = "attacker.example";

		// Act
		using var response = await _httpClient.SendAsync(request, _cancellationToken);

		// Assert
		response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
	}

	[Fact]
	public async Task Post_HandedOutUrl_ReturnsMethodNotAllowed()
	{
		// Arrange
		var embedUrl = await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken);

		// Act
		using var response = await _httpClient.PostAsync(embedUrl, new StringContent(string.Empty), _cancellationToken);

		// Assert
		response.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
	}

	[Fact]
	public async Task IsEmbedUrl_HandedOutUrlAndYouTubePlayer_ReturnsTrue()
	{
		// Arrange
		var embedUrl = await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, TimeSpan.FromSeconds(30), cancellationToken: _cancellationToken);

		// Act
		var isEmbedPageUrl = _localServerYouTubeEmbedUrlProvider.IsEmbedUrl(new Uri(embedUrl));
		var isYouTubePlayerUrl = _localServerYouTubeEmbedUrlProvider.IsEmbedUrl(new Uri($"https://www.youtube.com/embed/{VideoId}?start=30"));

		// Assert
		isEmbedPageUrl.ShouldBeTrue();
		isYouTubePlayerUrl.ShouldBeTrue();
	}

	[Fact]
	public async Task IsEmbedUrl_OtherLoopbackUrl_ReturnsFalse()
	{
		// Arrange
		var embedUri = new Uri(await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken));
		var otherPortUri = new UriBuilder(embedUri) { Port = embedUri.Port + 1 }.Uri;
		var otherTokenUri = new Uri($"http://127.0.0.1:{embedUri.Port}/{new string('0', 32)}/{VideoId}");

		// Act
		var isOtherPortEmbedUrl = _localServerYouTubeEmbedUrlProvider.IsEmbedUrl(otherPortUri);
		var isOtherTokenEmbedUrl = _localServerYouTubeEmbedUrlProvider.IsEmbedUrl(otherTokenUri);

		// Assert
		isOtherPortEmbedUrl.ShouldBeFalse();
		isOtherTokenEmbedUrl.ShouldBeFalse();
	}

	[Fact]
	public async Task GetEmbedUrlAsync_ListenerNoLongerAccepting_RestartsWithoutReportingListenerFault()
	{
		// Arrange
		var logger = Substitute.For<ILogger>();
		logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
		var loggerFactory = Substitute.For<ILoggerFactory>();
		loggerFactory.CreateLogger(Arg.Any<string>()).Returns(logger);
		await using var localServerYouTubeEmbedUrlProvider = new LocalServerYouTubeEmbedUrlProvider(loggerFactory);
		await localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken);

		var httpServer = GetHttpServer(localServerYouTubeEmbedUrlProvider);
		var firstAcceptLoops = GetShinyMember<FieldInfo>("acceptLoops").GetValue(httpServer);
		// The listener check probes the pinned port, so a port nothing listens on stands in for a socket iOS reclaimed.
		var pinnedPort = GetFreePort();
		httpServer.Options.Port = pinnedPort;

		// Act
		var embedUrl = await localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken);
		// Shiny's check for the accept loops of before the restart, run late, as it does when its continuation is queued
		// instead of inlined. Shiny before 3.2.1 reports them as a fault: https://github.com/shinyorg/httpserver/pull/1
		GetShinyMember<MethodInfo>("OnListeningEnded").Invoke(httpServer, [firstAcceptLoops]);

		// Assert
		logger.ReceivedCalls()
			.Where(x => x.GetMethodInfo().Name == nameof(ILogger.Log))
			.Select(x => (LogLevel) x.GetArguments().First()!)
			.ShouldNotContain(LogLevel.Error);
		new Uri(embedUrl).Port.ShouldBe(pinnedPort);
		using var response = await _httpClient.GetAsync(embedUrl, _cancellationToken);
		response.StatusCode.ShouldBe(HttpStatusCode.OK);
	}

	[Fact]
	public async Task GetEmbedUrlAsync_ListenerNoLongerAcceptingAndPortTaken_ServesFromAnotherPort()
	{
		// Linux lets a second socket bind a port whose holder is not listening (.NET sets SO_REUSEADDR there), so the
		// port is not taken at all.
		Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to bind a port another socket has bound.");

		// Arrange
		await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken);
		// Bound but not listening: the listener check finds nobody accepting, and the restart cannot bind the port.
		using var portHolder = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
		portHolder.Bind(new IPEndPoint(IPAddress.Loopback, 0));
		var takenPort = ((IPEndPoint) portHolder.LocalEndPoint!).Port;
		GetHttpServer(_localServerYouTubeEmbedUrlProvider).Options.Port = takenPort;

		// Act
		var embedUrl = await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken);

		// Assert
		new Uri(embedUrl).Port.ShouldNotBe(takenPort);
		using var response = await _httpClient.GetAsync(embedUrl, _cancellationToken);
		response.StatusCode.ShouldBe(HttpStatusCode.OK);
	}

	[Fact]
	public async Task DisposeAsync_AfterServing_StopsListening()
	{
		// Arrange
		var embedUrl = await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken);

		// Act
		await _localServerYouTubeEmbedUrlProvider.DisposeAsync();

		// Assert
		await Should.ThrowAsync<HttpRequestException>(() => _httpClient.GetAsync(embedUrl, _cancellationToken));
	}

	[Fact]
	public async Task DisposeAsync_WhileServerRestarts_StopsListening()
	{
		// Arrange
		await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken);
		GetHttpServer(_localServerYouTubeEmbedUrlProvider).Options.Port = GetFreePort();
		// Returns while its listener check still holds the start lock: Windows takes about a second to refuse a connect.
		var getEmbedUrlTask = _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken);

		// Act
		await _localServerYouTubeEmbedUrlProvider.DisposeAsync();

		// Assert
		var embedUrl = await getEmbedUrlTask;
		await Should.ThrowAsync<HttpRequestException>(() => _httpClient.GetAsync(embedUrl, _cancellationToken));
	}

	[Fact]
	public async Task GetEmbedUrlAsync_AfterDispose_ThrowsObjectDisposedException()
	{
		// Arrange
		await _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken);
		await _localServerYouTubeEmbedUrlProvider.DisposeAsync();

		// Act & Assert
		await Should.ThrowAsync<ObjectDisposedException>(() => _localServerYouTubeEmbedUrlProvider.GetEmbedUrlAsync(VideoId, cancellationToken: _cancellationToken).AsTask());
	}

	private static HttpServer GetHttpServer(LocalServerYouTubeEmbedUrlProvider localServerYouTubeEmbedUrlProvider)
	{
		var httpServerField = typeof(LocalServerYouTubeEmbedUrlProvider).GetField("_httpServer", BindingFlags.Instance | BindingFlags.NonPublic);
		httpServerField.ShouldNotBeNull();
		return (HttpServer) httpServerField.GetValue(localServerYouTubeEmbedUrlProvider)!;
	}

	/// <summary>
	/// A private member of Shiny's <see cref="HttpServer"/>. A Shiny upgrade that renames it fails here, by name.
	/// </summary>
	private static TMemberInfo GetShinyMember<TMemberInfo>(string name) where TMemberInfo : MemberInfo
	{
		var memberInfo = typeof(HttpServer)
			.GetMember(name, BindingFlags.Instance | BindingFlags.NonPublic)
			.OfType<TMemberInfo>()
			.SingleOrDefault();
		memberInfo.ShouldNotBeNull($"Shiny's {nameof(HttpServer)} has no private {name} any more");
		return memberInfo;
	}

	private static int GetFreePort()
	{
		using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
		socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
		return ((IPEndPoint) socket.LocalEndPoint!).Port;
	}
}
