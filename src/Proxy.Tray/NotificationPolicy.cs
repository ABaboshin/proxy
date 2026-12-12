using Proxy.Core;
using Proxy.Service;

namespace Proxy.Tray;

internal sealed record TrayNotification(string Title, string Message, ToolTipIcon Icon);

internal static class NotificationPolicy
{
    internal static IReadOnlyList<TrayNotification> ForStatus(ServiceStatus? previous, ServiceStatus current)
    {
        var notifications = new List<TrayNotification>();
        if (current.State != previous?.State)
        {
            switch (current.State)
            {
                case ConnectionState.Connected:
                    notifications.Add(new("Подключено", "SSH-соединение установлено.", ToolTipIcon.Info));
                    break;
                case ConnectionState.Blocked:
                case ConnectionState.Faulted:
                    notifications.Add(new("Проблема соединения", "Соединение прервано или защита требует проверки. Откройте журнал.", ToolTipIcon.Warning));
                    break;
                case ConnectionState.Disconnected when previous is not null:
                    notifications.Add(new("Отключено", "Соединение закрыто.", ToolTipIcon.Info));
                    break;
            }
        }
        if (current.State == ConnectionState.Connected && current.Throughput != previous?.Throughput)
        {
            if (current.Throughput == ThroughputState.PossiblySlow)
                notifications.Add(new("Возможно, соединение замедлено", "Скорость упала. Причиной может быть и изменение нагрузки приложений.", ToolTipIcon.Warning));
            else if (current.Throughput == ThroughputState.Normal && previous?.Throughput == ThroughputState.PossiblySlow)
                notifications.Add(new("Скорость восстановилась", "Обнаружена нормальная скорость передачи данных.", ToolTipIcon.Info));
            else if (current.Throughput == ThroughputState.Unavailable)
                notifications.Add(new("Скорость недоступна", "Не удалось прочитать счётчики туннеля. Проверьте журнал.", ToolTipIcon.Warning));
        }
        return notifications;
    }
}
