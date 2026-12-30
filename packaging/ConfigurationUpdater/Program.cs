using System;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Proxy.ConfigurationUpdater
{
    internal static class Program
    {
        [STAThread]
        private static int Main()
        {
            Application.EnableVisualStyles();
            try
            {
                string directory;
                using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var key = machine.OpenSubKey(@"Software\Proxy"))
                {
                    directory = key == null ? null : key.GetValue("TrayDirectory") as string;
                }
                ConfigurationUpdate.RequireInstallation(directory);
                if (MessageBox.Show("Заменить connection.json в каталоге:\r\n" + directory +
                    "\r\n\r\nПрограмма и служба не изменятся. Для загрузки новых профилей нажмите «Обновить» в Proxy.",
                    "Обновление конфигурации Proxy", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return 2;
                using (var configuration = Assembly.GetExecutingAssembly().GetManifestResourceStream("connection.json"))
                {
                    if (configuration == null)
                        throw new InvalidOperationException("В программе отсутствует файл конфигурации.");
                    ConfigurationUpdate.Apply(directory, configuration);
                }
                MessageBox.Show("connection.json обновлён. Нажмите «Обновить» в окне Proxy.\r\n" +
                    "Сохранённые профили будут заменены; текущее подключение не изменится.",
                    "Конфигурация Proxy обновлена", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            catch (Exception error)
            {
                MessageBox.Show("Не удалось обновить connection.json. Проверьте установку Proxy и права доступа.\r\n" +
                    "Тип ошибки: " + error.GetType().Name + "; код: 0x" + error.HResult.ToString("X8") + ".",
                    "Ошибка обновления Proxy", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }
    }
}
