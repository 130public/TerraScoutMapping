using Microsoft.UI.Xaml;

namespace TerraScout;

public partial class App : Application
{
    private Window? _window;

    public App() => InitializeComponent();

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        SetWindowIcon(_window);
        _window.Activate();
    }

    /// <summary>
    /// Gives the window the same icon the title bar draws, for the taskbar
    /// button, Alt+Tab and the window's own corner.
    /// </summary>
    /// <remarks>
    /// The csproj's &lt;ApplicationIcon&gt; is not enough on its own. It embeds the
    /// icon in the exe's Win32 resources, which is what Explorer shows for the
    /// file, but an unpackaged WinUI window is not created from a window class
    /// carrying that icon: WM_GETICON and GCLP_HICON both come back null, and
    /// the taskbar is left falling back to a generic icon. Setting it on the
    /// AppWindow is the explicit fix. Both are kept - ApplicationIcon for the
    /// binary, this for the live window.
    /// </remarks>
    private static void SetWindowIcon(Window window)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "TerraScout.ico");
        if (!File.Exists(path))
        {
            // A missing icon is a cosmetic problem, not a reason to fail
            // startup, so this stays best-effort.
            return;
        }

        try
        {
            window.AppWindow?.SetIcon(path);
        }
        catch (Exception)
        {
            // Same reasoning: never let icon decoding take the app down.
        }
    }
}
