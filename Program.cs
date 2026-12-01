namespace MyAPRS;

internal static class Program
{
    [STAThread]
    private static async Task Main(string[] args)
    {
        if (args.Contains("--daemon") || args.Contains("--service"))
        {
            await new LoggerService().RunAsync();
            return;
        }

        using var instance = new Mutex(true, @"Local\MyAPRS.Tray", out bool first);
        if (!first) return;
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApplication(args.Contains("--tray")));
    }
}
