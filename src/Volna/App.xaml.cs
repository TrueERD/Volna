using System;
using System.Threading;
using System.Windows;

namespace Volna;

public partial class App : Application
{
    private readonly EventWaitHandle show = new(false, EventResetMode.AutoReset, @"Local\Volna.Music.Show.1");
    private readonly Mutex single = new(false, @"Local\Volna.Music.Instance.1");
    private RegisteredWaitHandle? listener;
    private bool owner;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try { owner = single.WaitOne(0); }
        catch (AbandonedMutexException) { owner = true; }
        if (!owner)
        {
            show.Set();
            Shutdown();
            return;
        }
        var window = new MainWindow();
        MainWindow = window;
        listener = ThreadPool.RegisterWaitForSingleObject(show, (_, _) =>
            Dispatcher.InvokeAsync(window.Restore), null, Timeout.Infinite, false);
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        listener?.Unregister(null);
        show.Dispose();
        if (owner) single.ReleaseMutex();
        single.Dispose();
        base.OnExit(e);
    }
}
