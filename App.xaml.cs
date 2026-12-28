using System;
using System.Windows;
using UsbGuard.Services;

namespace UsbGuard
{
    public partial class App : Application
    {
        private void Application_Startup(object sender, StartupEventArgs e)
        {
            if (e.Args != null)
            {
                for (int i = 0; i < e.Args.Length; i++)
                {
                    if (string.Equals(e.Args[i], "--self-test", StringComparison.OrdinalIgnoreCase))
                    {
                        int exitCode = SelfTestRunner.Run();
                        Shutdown(exitCode);
                        return;
                    }
                }
            }

            MainWindow window = new MainWindow();
            this.MainWindow = window;
            window.Show();
        }
    }
}
