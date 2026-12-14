using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Taildrop.Core.Tests;

/// <summary>Files from the PC to the phone: offered, listed on the long poll, downloaded once, dismissed, cleaned up.</summary>
public sealed class OutboxTests : IAsyncLifetime
{
    readonly string _inbox = Path.Combine(Path.GetTempPath(), "Taildrop-outbox-" + Guid.NewGuid().ToString("N"));
    readonly string _desktop = Path.Combine(Path.GetTempPath(), "Taildrop-desktop-" + Guid.NewGuid().ToString("N"));
    TaildropServer _server = null!;
    HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_inbox);
        Directory.CreateDirectory(_desktop);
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
        foreach (var dir in new[] { _inbox, _desktop })
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    string DesktopFile(string name, string content)
    {
        var path = Path.Combine(_desktop, name);
        File.WriteAllText(path, content);
        return path;
    }

    async Task<JsonElement> List(long? after = null)
    {
        var text = await _http.GetStringAsync(after is null ? "/api/clips" : $"/api/clips?after={after}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>The server marks a download done just after the last byte leaves, so the client can be a moment ahead.</summary>
    static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }

    HttpRequestMessage Delete(string id, bool withHeader = true, string? how = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/outbox/{id}{(how is null ? "" : $"?how={how}")}");
        if (withHeader) request.Headers.Add("X-Taildrop", "1");
        return request;
    }

    [Fact]
    public async Task NothingOffered_ThePhoneSeesNoFiles()
    {
        var list = await List();
        Assert.Equal(0, list.GetProperty("files").GetArrayLength());
        Assert.Empty(_server.FilesForPhone);
    }

    [Fact]
    public async Task PcToPhone_OfferedFileIsListedThenDownloadedOnce()
    {
        var path = DesktopFile("notes from PC.txt", "hello phone");
        var before = (await List()).GetProperty("version").GetInt64();

        var file = _server.SendFileToPhone(path);
        Assert.Equal("notes from PC.txt", file.Name);
        Assert.Equal(11, file.Size);
        Assert.False(file.IsPicture);

        // A waiting phone hears about it, and sees the file in the same feed as clips.
        var list = await List(before);
        var listed = Assert.Single(list.GetProperty("files").EnumerateArray());
        Assert.Equal(file.Id, listed.GetProperty("id").GetString());
        Assert.Equal("notes from PC.txt", listed.GetProperty("name").GetString());
        Assert.Equal(11, listed.GetProperty("size").GetInt64());
        Assert.False(listed.GetProperty("isPicture").GetBoolean());

        var response = await _http.GetAsync($"/api/outbox/{file.Id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("hello phone", await response.Content.ReadAsStringAsync());
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("notes from PC.txt", response.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());

        // Downloading it uses it up: gone from both sides, and the PC learns the phone has it.
        await Eventually(() => _server.FilesForPhone.Count == 0);
        var done = Assert.Single(_server.RecentlyDoneClips);
        Assert.Equal((file.Id, "downloaded", "phone"), (done.Id, done.How, done.By));
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"/api/outbox/{file.Id}")).StatusCode);

        // The PC's own file is read in place and left alone.
        Assert.Equal("hello phone", File.ReadAllText(path));
    }

    [Fact]
    public async Task Pictures_HaveAPreviewThatDoesNotUseThemUp()
    {
        var path = Path.Combine(_desktop, "IMG_0001.JPG");
        File.WriteAllBytes(path, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 });
        var picture = _server.SendFileToPhone(path);
        Assert.True(picture.IsPicture);

        for (var i = 0; i < 2; i++)
        {
            var preview = await _http.GetAsync($"/api/outbox/{picture.Id}/preview");
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            Assert.Equal("image/jpeg", preview.Content.Headers.ContentType?.MediaType);
            Assert.Equal("inline", preview.Content.Headers.ContentDisposition?.DispositionType);
        }
        Assert.Single(_server.FilesForPhone);

        // Not every file gets a preview.
        var text = _server.SendFileToPhone(DesktopFile("a.txt", "x"));
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"/api/outbox/{text.Id}/preview")).StatusCode);
    }

    [Fact]
    public async Task PagesTheBrowserCouldRun_AreSentAsPlainBytes()
    {
        var page = _server.SendFileToPhone(DesktopFile("page.html", "<script>alert(1)</script>"));
        var svg = _server.SendFileToPhone(DesktopFile("logo.svg", "<svg xmlns='http://www.w3.org/2000/svg'/>"));
        foreach (var file in new[] { page, svg })
        {
            var response = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/api/outbox/{file.Id}"));
            Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        }
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"/api/outbox/{svg.Id}/preview")).StatusCode);
        Assert.Equal(2, _server.FilesForPhone.Count); // a HEAD is not a download
    }

    [Fact]
    public async Task PhoneDismisses_NeedsTheHeader()
    {
        var file = _server.SendFileToPhone(DesktopFile("b.txt", "x"));
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Delete(file.Id, withHeader: false))).StatusCode);
        Assert.Single(_server.FilesForPhone);

        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Delete(file.Id))).StatusCode);
        Assert.Empty(_server.FilesForPhone);
        var done = Assert.Single(_server.RecentlyDoneClips);
        Assert.Equal(("dismissed", "phone"), (done.How, done.By));
        Assert.Equal(HttpStatusCode.NotFound, (await _http.SendAsync(Delete(file.Id))).StatusCode);
    }

    [Fact]
    public async Task ShareAndCopy_FetchTheBytesWithoutUsingThemUp_ThenThePhoneSaysHowItWent()
    {
        var file = _server.SendFileToPhone(DesktopFile("Lease.pdf", "%PDF-1.4 lease"));

        // Only Taildrop's own page may fetch the bytes this way: a link or form elsewhere can't add the header.
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.GetAsync($"/api/outbox/{file.Id}/data")).StatusCode);

        for (var i = 0; i < 2; i++) // fetched for Share, then again (the share sheet was closed, say): still on offer
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"/api/outbox/{file.Id}/data");
            request.Headers.Add("X-Taildrop", "1");
            var response = await _http.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("%PDF-1.4 lease", await response.Content.ReadAsStringAsync());
        }
        await Task.Delay(100);
        Assert.Single(_server.FilesForPhone);
        Assert.Empty(_server.RecentlyDoneClips);

        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Delete(file.Id, how: "shared"))).StatusCode);
        Assert.Empty(_server.FilesForPhone);
        Assert.Equal(("shared", "phone"), (_server.RecentlyDoneClips.Single().How, _server.RecentlyDoneClips.Single().By));
    }

    [Fact]
    public async Task ShareFetch_OfAFileGoneFromThePc_TakesItOffThePhone()
    {
        var path = DesktopFile("gone.txt", "x");
        var file = _server.SendFileToPhone(path);
        File.Delete(path);
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/outbox/{file.Id}/data");
        request.Headers.Add("X-Taildrop", "1");
        Assert.Equal(HttpStatusCode.Gone, (await _http.SendAsync(request)).StatusCode);
        Assert.Empty(_server.FilesForPhone);
        Assert.Equal("missing", Assert.Single(_server.RecentlyDoneClips).How);
    }

    [Theory]
    [InlineData("shared", "shared")]       // handed to an app through the phone's share sheet
    [InlineData("copied", "copied")]       // put on the phone's clipboard with Copy
    [InlineData("done", "done")]           // copied the photo on the phone, then tapped Done
    [InlineData("dismissed", "dismissed")]
    [InlineData("downloaded", "dismissed")] // only the server decides a download finished
    [InlineData("missing", "dismissed")]
    public async Task PhoneFinishes_SaysHow(string asked, string recorded)
    {
        var file = _server.SendFileToPhone(DesktopFile("photo.jpg", "x"));
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Delete(file.Id, how: asked))).StatusCode);
        var done = Assert.Single(_server.RecentlyDoneClips);
        Assert.Equal((recorded, "phone"), (done.How, done.By));
    }

    [Fact]
    public async Task PcTakesItBack_ThePhoneLearnsAndCannotDownload()
    {
        var file = _server.SendFileToPhone(DesktopFile("c.txt", "x"));
        Assert.True(_server.FinishFile(file.Id));
        Assert.False(_server.FinishFile(file.Id));
        var list = await List();
        Assert.Equal(0, list.GetProperty("files").GetArrayLength());
        var done = Assert.Single(list.GetProperty("done").EnumerateArray());
        Assert.Equal("dismissed", done.GetProperty("how").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"/api/outbox/{file.Id}")).StatusCode);
    }

    [Fact]
    public async Task FileGoneFromThePc_IsTakenOffThePhone()
    {
        var path = DesktopFile("d.txt", "x");
        var file = _server.SendFileToPhone(path);
        File.Delete(path);

        Assert.Equal(HttpStatusCode.Gone, (await _http.GetAsync($"/api/outbox/{file.Id}")).StatusCode);
        Assert.Empty(_server.FilesForPhone);
        Assert.Equal("missing", Assert.Single(_server.RecentlyDoneClips).How);
    }

    [Fact]
    public async Task ClipboardPicture_IsKeptInTheInboxFolderOnlyUntilDownloaded()
    {
        var file = _server.SendDataToPhone("Image 2026-12-12 14.05.32.png", new byte[] { 0x89, 0x50, 0x4E, 0x47, 9, 9 });
        Assert.True(file.IsPicture);
        Assert.Equal(6, file.Size);
        var outbox = Path.Combine(_inbox, ".outbox");
        Assert.Single(Directory.GetFiles(outbox));
        Assert.Empty(Directory.GetFiles(_inbox)); // never shown as an inbox file

        var response = await _http.GetAsync($"/api/outbox/{file.Id}");
        Assert.Equal(6, (await response.Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal("Image 2026-12-12 14.05.32.png", response.Content.Headers.ContentDisposition?.FileNameStar);
        await Eventually(() => Directory.GetFiles(outbox).Length == 0);
    }

    [Fact]
    public async Task Stopping_ForgetsEverythingAndDeletesWhatTaildropWrote()
    {
        _server.SendFileToPhone(DesktopFile("e.txt", "x"));
        _server.SendDataToPhone("pic.png", new byte[] { 1 });
        await _server.StopAsync();
        Assert.Empty(_server.FilesForPhone);
        Assert.False(Directory.Exists(Path.Combine(_inbox, ".outbox")));
        Assert.True(File.Exists(Path.Combine(_desktop, "e.txt")));
    }

    [Fact]
    public void BadOffers_AreRefused()
    {
        Assert.Throws<ArgumentException>(() => _server.SendFileToPhone(Path.Combine(_desktop, "nope.txt")));
        Assert.Throws<ArgumentException>(() => _server.SendFileToPhone(_desktop));
        Assert.Throws<ArgumentException>(() => _server.SendDataToPhone("empty.png", ReadOnlySpan<byte>.Empty));

        var path = DesktopFile("f.txt", "x");
        for (var i = 0; i < 50; i++) _server.SendFileToPhone(path);
        Assert.Throws<InvalidOperationException>(() => _server.SendFileToPhone(path));
    }

    [Theory]
    [InlineData("evil.example.com")]
    [InlineData("attacker.test")]
    public async Task ForeignHostNames_AreRefused(string host)
    {
        var file = _server.SendFileToPhone(DesktopFile("g.txt", "secret"));
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/outbox/{file.Id}");
        request.Headers.Host = host;
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(request)).StatusCode);
        Assert.Single(_server.FilesForPhone);
    }

    [Theory]
    [InlineData("/api/outbox/not-an-id")]
    [InlineData("/api/outbox/0123456789abcdef0123456789abcdef/other")]
    [InlineData("/api/outbox/..%2f..%2fetc")]
    public async Task OddPaths_AreNotFound(string path)
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync(path)).StatusCode);
    }
}
