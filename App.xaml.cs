using System.Windows;

namespace WinPub;

public partial class App : Application
{
    // The overrides let the app run against a test server without touching the real login.
    static readonly string Data = Environment.GetEnvironmentVariable("WINPUB_DATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPub");

    static Mutex? single;

    public static Version Version { get; } = typeof(App).Assembly.GetName().Version!;

    /// <summary>Starts the updated program and closes this one.</summary>
    public static void Restart()
    {
        single!.Dispose(); // else the new copy would see this one and quit
        using var next = System.Diagnostics.Process.Start(Path.Combine(AppContext.BaseDirectory, "WinPub.exe"));
        // Only the active window hears the gamepad, so this one stays until it can hand the focus over.
        AllowSetForegroundWindow(next.Id);
        next.WaitForInputIdle(10000);
        Current.Shutdown();
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    private static partial int AllowSetForegroundWindow(int process);

    public static string DataFile(string name) => Path.Combine(Data, name);

    public static void Log(object message)
    {
        try
        {
            Directory.CreateDirectory(Data);
            File.AppendAllText(DataFile("app.log"), $"{DateTime.Now:s} {message}\n");
        }
        catch (IOException)
        {
            // a full disk must not stop the film
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Two copies would void each other's login on refresh.
        single = new Mutex(true, "WinPub", out var first);
        if (!first)
        {
            MessageBox.Show("WinPub уже запущен.");
            Shutdown();
            return;
        }
        var log = new FileInfo(DataFile("app.log"));
        if (log.Exists && log.Length > 1_000_000) log.Delete();
        AppDomain.CurrentDomain.UnhandledException += (_, x) => Log(x.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, x) => { Log(x.Exception); x.SetObserved(); };

        var state = State.Load(DataFile("state.json"));
        state.SaveFailed += e => Log(e.Message);
        var api = Environment.GetEnvironmentVariable("WINPUB_HOST") is { } host ? new Api(state, host) : new Api(state);
        var window = new MainWindow(state, api);
        DispatcherUnhandledException += (_, x) =>
        {
            Log(x.Exception);
            window.Toast("Что-то сломалось, но работаем дальше. Подробности в app.log.");
            x.Handled = true;
        };
        window.Show();
    }
}
