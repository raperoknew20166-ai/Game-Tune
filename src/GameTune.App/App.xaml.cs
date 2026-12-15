using System.Diagnostics;
using System.Windows;
using GameTune.Storage;

namespace GameTune.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var auditDirectory = GameTune.App.MainWindow.GetAuditDirectory(Environment.GetEnvironmentVariable("GAMETUNE_AUDIT_DATA_DIR"));
        bool testing = e.Args.Any(x => x.StartsWith("--audit-", StringComparison.Ordinal) || x == "--capture-1080");
        if (testing && auditDirectory is null)
        {
            Shutdown(2);
            return;
        }
        try
        {
            var store = new LocalStore(auditDirectory);
            AppSettings? settings = null;
            try { settings = await Task.Run(store.LoadSettings); }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
            { Trace.TraceWarning("GameTune preferences on startup: {0}", error.GetType().Name); }

            var window = new MainWindow(store, auditDirectory, settings, e.Args);
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            window.Show();
        }
        catch (Exception error)
        {
            Trace.TraceError("GameTune startup: {0}", error.GetType().Name);
            if (auditDirectory is not null)
                GameTune.App.MainWindow.WriteAudit(auditDirectory, "startup-error-" + error.GetType().Name);
            else
                MessageBox.Show("GameTune could not start. / Не удалось запустить GameTune. / Не вдалося запустити GameTune.",
                    "GameTune", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
