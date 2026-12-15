using System.Net;
using Taildrop.Core;

// Usage: dotnet run --project tools/DevHost -- [--port 8787] [--inbox <folder>] [--serve]
//   --serve  also publish it at https://<this computer>.ts.net with `tailscale serve`, like the desktop app does, so a
//            phone on the tailnet gets the live camera, Share and Copy (which need HTTPS). In a desktop browser, http://127.0.0.1
//            already counts as secure.
// Stands in for the desktop window's clipboard while it runs; type a command and press Enter:
//   send <text>     send <text> to the phone, like "Send clipboard to phone" (\n in the text is a line break)
//   copy            copy (and so use up) the newest clip from the phone; prints it
//   dismiss         dismiss the newest clip from the phone
//   list            show what is waiting
//   file <path>     offer a file on this computer to the phone, like "Send files"
//   unfile          take back the newest file offered to the phone
//   files           show files waiting for the phone
var port = 8787;
var inbox = Path.Combine(Path.GetTempPath(), "Taildrop-dev-" + Guid.NewGuid().ToString("N"));
var serve = args.Contains("--serve");
for (var i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--port") port = int.Parse(args[i + 1]);
    if (args[i] == "--inbox") inbox = Path.GetFullPath(args[i + 1]);
}
Directory.CreateDirectory(inbox);

await using var server = new TaildropServer(inbox);
await server.StartAsync(IPAddress.Loopback, port);
Console.WriteLine($"Taildrop dev host: http://127.0.0.1:{server.Port}");
Console.WriteLine($"Inbox: {inbox}");

TailscaleServe? published = null;
if (serve)
{
    var tailscale = Tailscale.FindExecutable();
    var status = tailscale is null ? null : await Tailscale.GetStatusAsync(tailscale);
    if (tailscale is null || status is null) Console.WriteLine("--serve: Tailscale isn't running on this computer.");
    else if (!status.HttpsEnabled || status.DnsName is null) Console.WriteLine("--serve: turn on HTTPS certificates for the tailnet (Tailscale admin console, DNS page) first.");
    else if ((published = await TailscaleServe.StartAsync(tailscale, status.DnsName, server.Port)) is null) Console.WriteLine("--serve: `tailscale serve` didn't start (ports 443, 8443 and 10000 all busy?).");
    else
    {
        server.PublicUrl = published.Url;
        Console.WriteLine($"Secure link for phones: {published.Url}");
    }
}
Console.WriteLine("Press Ctrl+C to stop. Commands: send <text> | copy | dismiss | list | file <path> | unfile | files");

var stop = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.TrySetResult(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.TrySetResult();

_ = Task.Run(() =>
{
    string? line;
    while ((line = Console.ReadLine()) is not null)
    {
        var (command, rest) = line.IndexOf(' ') is var space and > 0 ? (line[..space], line[(space + 1)..]) : (line.Trim(), "");
        try
        {
            switch (command)
            {
                case "send":
                    var sent = server.SendClipToPhone(rest.Replace("\\n", "\n"));
                    Console.WriteLine($"clip sent {sent.Id}");
                    break;
                case "copy":
                case "dismiss":
                    var newest = server.Clips.FirstOrDefault(clip => clip.From == "phone");
                    if (newest is null) { Console.WriteLine("clip none"); break; }
                    server.FinishClip(newest.Id, command == "copy" ? "copied" : "dismissed");
                    Console.WriteLine($"clip {(command == "copy" ? "copied" : "dismissed")} {newest.Id} {newest.Text.Replace("\n", "\\n")}");
                    break;
                case "list":
                    foreach (var clip in server.Clips) Console.WriteLine($"clip {clip.From} {clip.Id} {clip.Text.Replace("\n", "\\n")}");
                    Console.WriteLine("clip end");
                    break;
                case "file":
                    var offered = server.SendFileToPhone(rest.Trim().Trim('"'));
                    Console.WriteLine($"clip offered {offered.Id} {offered.Name}");
                    break;
                case "unfile":
                    var latest = server.FilesForPhone.FirstOrDefault();
                    if (latest is null) { Console.WriteLine("clip none"); break; }
                    server.FinishFile(latest.Id);
                    Console.WriteLine($"clip unfiled {latest.Id} {latest.Name}");
                    break;
                case "files":
                    foreach (var file in server.FilesForPhone) Console.WriteLine($"clip waiting {file.Id} {file.Name}");
                    foreach (var done in server.RecentlyDoneClips) Console.WriteLine($"clip done {done.Id} {done.How} {done.By}");
                    Console.WriteLine("clip end");
                    break;
                case "":
                    break;
                default:
                    Console.WriteLine($"unknown command: {command}");
                    break;
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            Console.WriteLine($"clip error {error.Message}");
        }
    }
});

await stop.Task;
if (published is not null) await published.DisposeAsync();
await server.StopAsync();
