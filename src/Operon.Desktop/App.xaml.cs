using System.Windows;
using System.Windows.Threading;
using Operon.Core.Diagnostics;

namespace Operon.Desktop;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                OperonLog.Error("[fatal] AppDomain unhandled exception", ex);
        };
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        OperonLog.Error("[fatal] UI unhandled exception", e.Exception);
    }
}
