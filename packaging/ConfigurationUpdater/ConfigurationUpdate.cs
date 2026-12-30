using System;
using System.IO;

namespace Proxy.ConfigurationUpdater
{
    internal static class ConfigurationUpdate
    {
        internal static void RequireInstallation(string directory)
        {
            var root = string.IsNullOrWhiteSpace(directory) ? null : Path.GetPathRoot(directory);
            if (root == null || root.Length != 3 || root[1] != ':')
                throw new InvalidOperationException("Не найден локальный каталог установленного Proxy.");
            var fullPath = Path.GetFullPath(directory);
            for (var current = new DirectoryInfo(fullPath); current != null; current = current.Parent)
            {
                if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Каталог Proxy не должен содержать перенаправления файловой системы.");
            }
            if (!File.Exists(Path.Combine(fullPath, "Proxy.Tray.exe")))
                throw new InvalidOperationException("В каталоге установки не найден Proxy.Tray.exe.");
            var target = Path.Combine(fullPath, "connection.json");
            if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Файл конфигурации не должен быть ссылкой.");
        }

        internal static void Apply(string directory, Stream configuration)
        {
            RequireInstallation(directory);
            var target = Path.Combine(directory, "connection.json");
            var temporary = Path.Combine(directory, ".connection." + Guid.NewGuid().ToString("N") + ".tmp");
            var created = false;
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    configuration.CopyTo(output);
                    output.Flush(true);
                }
                // Replace in place: keep the installed file's ACL and never leave a partial configuration.
                File.Replace(temporary, target, null);
                created = false;
            }
            finally
            {
                if (created)
                    File.Delete(temporary);
            }
        }
    }
}
