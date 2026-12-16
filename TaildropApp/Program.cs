namespace TaildropApp;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "--cleanup-watcher")
        {
            return CleanupWatcher.Run(args[1], args[2]);
        }

        ApplicationConfiguration.Initialize();
        using var mutex = new Mutex(true, "Local\\TaildropDesktopReceiver", out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show("Taildrop is already open.", "Taildrop", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        // A mistake in one click shouldn't take the receiver down: say what happened and keep running.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
            MessageBox.Show($"Something went wrong, but Taildrop is still running.\n\n{e.Exception.Message}", "Taildrop",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        Application.Run(new MainForm());
        return 0;
    }
}
