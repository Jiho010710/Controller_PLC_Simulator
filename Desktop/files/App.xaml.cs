using System;
using System.Windows;

namespace ImageSimulator
{
    public partial class App : System.Windows.Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            AppDomain.CurrentDomain.UnhandledException += (s, ex) =>
                System.Windows.MessageBox.Show(ex.ExceptionObject?.ToString(), "치명적 오류",
                    MessageBoxButton.OK, MessageBoxImage.Error);

            DispatcherUnhandledException += (s, ex) =>
            {
                System.Windows.MessageBox.Show(ex.Exception?.ToString(), "UI 오류",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                ex.Handled = true;
            };

            base.OnStartup(e);
        }
    }
}
