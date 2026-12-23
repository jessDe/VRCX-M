using ZXing.Net.Maui.Controls;

namespace VRCX.Mobile;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp() => MauiApp.CreateBuilder().UseMauiApp<App>().UseBarcodeReader().Build();
}

public sealed class App : Application
{
    protected override Window CreateWindow(IActivationState? activationState)
    {
        UserAppTheme = AppTheme.Dark;
        var main = new MainPage();
        var window = new Window(new NavigationPage(main)
        {
            BarBackgroundColor = Theme.Base, BarTextColor = Theme.Ink
        });
        window.Stopped += (_, _) => main.Pause();
        window.Resumed += (_, _) => main.Resume();
        window.Destroying += (_, _) => main.Pause();
        return window;
    }
}
