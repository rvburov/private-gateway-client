using System.Diagnostics;
using PrivateGateway.Client.Core;

namespace PrivateGateway.Client.Service;

/// <summary>Последняя диагностика перед остановкой CLR. Без текста исключения, аргументов, путей и данных из сети.</summary>
public static class ServiceCrash
{
    public static void Record(ServiceJournal journal, object? error)
    {
        ArgumentNullException.ThrowIfNull(journal);
        try
        {
            var parts = new List<string>();
            for (var current = error as Exception; current is not null && parts.Count < 3; current = current.InnerException)
            {
                var frames = new StackTrace(current, false).GetFrames()
                    .Select(frame => frame.GetMethod())
                    .Where(method => method?.DeclaringType?.Assembly == typeof(ServiceCrash).Assembly)
                    .Take(6)
                    .Select(method => $"{method!.DeclaringType!.Name}.{method.Name}");
                var location = string.Join(" ← ", frames);
                parts.Add(location.Length == 0 ? current.GetType().Name : $"{current.GetType().Name} ({location})");
            }

            var detail = parts.Count == 0 ? "тип неизвестен" : string.Join(" → ", parts);
            journal.Add(JournalLevel.Error, "service", $"Аварийное завершение службы {ServiceVersion.Current} — {detail}");
        }
        catch (Exception)
        {
            // Только последняя запись при необработанном исключении. Сбой записи не должен подменить причину аварии.
        }
    }
}
