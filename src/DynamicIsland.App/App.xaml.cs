using System;
using System.Windows;

namespace DynamicIsland.App
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // Set up global exception handlers to prevent crashes
            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                var ex = args.ExceptionObject as Exception;
                System.Diagnostics.Debug.WriteLine($"[FATAL] Unhandled exception: {ex?.Message}");
                System.Diagnostics.Debug.WriteLine(ex?.StackTrace);
            };

            DispatcherUnhandledException += (s, args) =>
            {
                System.Diagnostics.Debug.WriteLine($"[ERROR] Dispatcher exception: {args.Exception.Message}");
                System.Diagnostics.Debug.WriteLine(args.Exception.StackTrace);
                args.Handled = true; // Prevent crash — graceful degradation
            };

            TaskScheduler.UnobservedTaskException += (s, args) =>
            {
                System.Diagnostics.Debug.WriteLine($"[ERROR] Unobserved task exception: {args.Exception.Message}");
                args.SetObserved();
            };
        }
    }
}
