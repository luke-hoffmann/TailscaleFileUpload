using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Taildrop.Core.Tests;

/// <summary>The one-time clipboard: phone to PC, PC to phone, long polling and the safety checks.</summary>
public sealed class ClipTests : IAsyncLifetime
{
    readonly string _inbox = Path.Combine(Path.GetTempPath(), "Taildrop-clips-" + Guid.NewGuid().ToString("N"));
    TaildropServer _server = null!;
    HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_inbox);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        _server = new TaildropServer(_inbox);
        await _server.StartAsync(IPAddress.Loopback, port);
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(40) };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _server.DisposeAsync();
        try { Directory.Delete(_inbox, recursive: true); } catch { /* best effort */ }
    }

    HttpRequestMessage Post(object body, bool withHeader = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/clips")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        if (withHeader) request.Headers.Add("X-Taildrop", "1");
        return request;
    }

    HttpRequestMessage Delete(string id, string how, bool withHeader = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/clips/{id}?how={how}");
        if (withHeader) request.Headers.Add("X-Taildrop", "1");
        return request;
    }

    async Task<JsonElement> List(long? after = null)
    {
        var text = await _http.GetStringAsync(after is null ? "/api/clips" : $"/api/clips?after={after}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [Fact]
    public async Task PhoneToPc_SendThenTheDesktopCopiesIt()
    {
        var changes = 0;
        _server.ClipsChanged += () => Interlocked.Increment(ref changes);

        var response = await _http.SendAsync(Post(new { text = "https://example.com/a?b=c" }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var id = created.GetProperty("id").GetString()!;
        Assert.Equal("phone", created.GetProperty("from").GetString());
        Assert.Equal("https://example.com/a?b=c", created.GetProperty("url").GetString());

        // The desktop sees it straight away, without touching the disk.
        var clip = Assert.Single(_server.Clips);
        Assert.Equal(id, clip.Id);
        Assert.Equal("https://example.com/a?b=c", clip.Text);
        Assert.Equal(1, changes);
        Assert.Empty(Directory.GetFileSystemEntries(_inbox));

        // Copying it on the PC uses it up everywhere, and the phone learns how it ended.
        Assert.True(_server.FinishClip(id, "copied"));
        Assert.False(_server.FinishClip(id, "copied"));
        Assert.Empty(_server.Clips);
        var list = await List();
        Assert.Equal(0, list.GetProperty("clips").GetArrayLength());
        var done = Assert.Single(list.GetProperty("done").EnumerateArray());
        Assert.Equal(id, done.GetProperty("id").GetString());
        Assert.Equal("copied", done.GetProperty("how").GetString());
        Assert.Equal("computer", done.GetProperty("by").GetString());
        Assert.Equal("phone", done.GetProperty("from").GetString());
    }

    [Fact]
    public async Task PcToPhone_ArrivesOnAWaitingRequestAndCanBeUsedOnce()
    {
        var version = (await List()).GetProperty("version").GetInt64();

        // The phone is already waiting when the desktop sends.
        var watch = Stopwatch.StartNew();
        var waiting = List(version);
        await Task.Delay(300);
        Assert.False(waiting.IsCompleted, "a current version waits for a change");
        var sent = _server.SendClipToPhone("line one\nline two");
        var list = await waiting;
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
        Assert.True(list.GetProperty("version").GetInt64() > version);
        var clip = Assert.Single(list.GetProperty("clips").EnumerateArray());
        Assert.Equal(sent.Id, clip.GetProperty("id").GetString());
        Assert.Equal("line one\nline two", clip.GetProperty("text").GetString());
        Assert.Equal("computer", clip.GetProperty("from").GetString());
        Assert.Equal(JsonValueKind.Null, clip.GetProperty("url").ValueKind);

        // An out-of-date version answers at once.
        watch.Restart();
        await List(version);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));

        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Delete(sent.Id, "copied", withHeader: false))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Delete(sent.Id, "opened"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(Delete(sent.Id, "opened"))).StatusCode);
        var done = Assert.Single(_server.RecentlyDoneClips);
        Assert.Equal(("opened", "phone", "computer"), (done.How, done.By, done.From));
    }

    [Fact]
    public async Task RejectsBadRequests()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Post(new { text = "hi" }, withHeader: false))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(Post(new { text = "   \n " }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(Post(new { }))).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await _http.SendAsync(Post(new { text = new string('x', TaildropServer.MaxClipLength + 1) }))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await _http.SendAsync(Post(new { text = new string('x', TaildropServer.MaxClipLength) }))).StatusCode);

        var garbage = new HttpRequestMessage(HttpMethod.Post, "/api/clips") { Content = new StringContent("{not json", Encoding.UTF8, "application/json") };
        garbage.Headers.Add("X-Taildrop", "1");
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(garbage)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(Delete("..%2f..%2fetc", "copied"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(Delete(new string('a', 32), "copied"))).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _http.PutAsync("/api/clips", new StringContent(""))).StatusCode);

        Assert.Throws<ArgumentException>(() => _server.SendClipToPhone(""));
        Assert.Throws<ArgumentException>(() => _server.SendClipToPhone(new string('x', TaildropServer.MaxClipLength + 1)));
    }

    [Fact]
    public async Task StopsAcceptingWhenTooManyAreWaiting()
    {
        for (var i = 0; i < 50; i++) _server.SendClipToPhone($"clip {i}");
        Assert.Throws<InvalidOperationException>(() => _server.SendClipToPhone("one more"));
        var response = await _http.SendAsync(Post(new { text = "one more" }));
        Assert.Equal((HttpStatusCode)429, response.StatusCode);
        Assert.Contains("Copy or dismiss", await response.Content.ReadAsStringAsync());
        Assert.Equal("clip 49", _server.Clips[0].Text); // newest first
    }

    [Theory]
    [InlineData("evil.example.com", HttpStatusCode.Forbidden)]
    [InlineData("100.101.102.103.nip.io", HttpStatusCode.Forbidden)]
    [InlineData("100.101.102.103", HttpStatusCode.OK)]
    [InlineData("my-pc", HttpStatusCode.OK)]
    [InlineData("my-pc.tail1234.ts.net", HttpStatusCode.OK)]
    [InlineData("[fd7a:115c:a1e0::1]", HttpStatusCode.OK)]
    public async Task OnlyAnswersToThisComputersOwnNames(string host, HttpStatusCode expected)
    {
        _server.SendClipToPhone("a secret");
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/clips");
        request.Headers.Host = host;
        var response = await _http.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
        if (expected != HttpStatusCode.OK) Assert.DoesNotContain("a secret", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task StoppingTheServerReleasesWaitingRequestsAtOnce()
    {
        var version = (await List()).GetProperty("version").GetInt64();
        var waiting = _http.GetAsync($"/api/clips?after={version}");
        await Task.Delay(300);
        var watch = Stopwatch.StartNew();
        await _server.StopAsync();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"stopped in {watch.Elapsed.TotalSeconds:F1}s");
        try { await waiting; } catch (HttpRequestException) { /* answered or cut off: either is fine */ }
    }

    [Theory]
    [InlineData("https://example.com/a?b=c#d", "https://example.com/a?b=c#d")]
    [InlineData("  http://example.com  \n", "http://example.com/")]
    [InlineData("see https://example.com", null)]
    [InlineData("https://example.com\nhttps://example.org", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("file:///C:/Windows/system32/calc.exe", null)]
    [InlineData("ftp://example.com/x", null)]
    [InlineData("example.com", null)]
    [InlineData("hello", null)]
    public void RecognisesASingleWebLink(string text, string? expected)
    {
        Assert.Equal(expected, TaildropServer.AsLink(text));
    }
}
