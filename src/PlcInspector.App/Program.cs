using System;
using Avalonia;

namespace PlcInspector.App;

internal static class Program
{
    public static string? DemoScreenshotPath { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--demo-screenshot", StringComparison.OrdinalIgnoreCase))
                DemoScreenshotPath = args[i + 1];
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
