namespace VRCX.Mobile;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp() => MauiApp.CreateBuilder().UseMauiApp<App>().Build();
}

public sealed class App : Application
{
    protected override Window CreateWindow(IActivationState? activationState)
    {
        UserAppTheme = AppTheme.Dark;
        return new Window(new NavigationPage(new HomePage())
        {
            BarBackgroundColor = Theme.Base, BarTextColor = Theme.Ink
        });
    }
}
