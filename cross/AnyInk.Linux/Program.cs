using Avalonia;
using AnyInk.Cross;

AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace()
    .StartWithClassicDesktopLifetime(args);
