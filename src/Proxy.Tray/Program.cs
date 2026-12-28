namespace Proxy.Tray;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--validate-config")
        {
            try
            {
                ClientProfileStore.ReadAsync(args[1]).GetAwaiter().GetResult();
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Недопустимый файл конфигурации: {error.Message}");
                return 1;
            }
        }

        ApplicationConfiguration.Initialize();
        if (args.Length == 1 && args[0] == "--vnc-helper")
        {
            Application.Run(new VncViewerForm());
            return 0;
        }
        using var singleInstance = new Mutex(true, @"Local\Proxy.Tray", out var ownsMutex);
        if (!ownsMutex)
        {
            MessageBox.Show("Proxy уже запущен. Откройте его через значок в области уведомлений.", "Proxy",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        Application.Run(new TrayApplicationContext());
        return 0;
    }
}
