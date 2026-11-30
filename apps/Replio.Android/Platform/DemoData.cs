#if REPLIO_DEMO
using ReplioDesktop.Models;
using ReplioDesktop.Services;

namespace Replio.Android.Platform;

/// <summary>
/// Only in the emulator build of CI (-p:ReplioDemo=true): a few groups and sessions on a fresh install, so the
/// screenshots of the screens show real-looking lists. The phone APK has none of this.
/// </summary>
public static class DemoData
{
    public static void Seed()
    {
        try
        {
            var sessions = new JsonSessionStore();
            if (sessions.LoadSessions().Count > 0)
            {
                return;
            }

            var sales = new SessionTopic { Name = "Продажи" };
            var project = new SessionTopic { Name = "Проект «Альфа» с подрядчиком" };
            new JsonTopicStore().Save([sales, project]);

            DateTime today = DateTime.Today;
            Add(sessions, "Звонок с клиентом о поставке оборудования", today.AddHours(10).AddMinutes(5), 24, sales.Id);
            Add(sessions, "Планёрка", today.AddHours(9).AddMinutes(30), 12, string.Empty);
            Add(sessions, "Обсуждение сроков и стоимости проекта на следующий квартал с подрядчиком и юристом", today.AddDays(-1).AddHours(16), 47, project.Id);
            Add(sessions, "Собеседование", today.AddDays(-1).AddHours(11), 35, string.Empty);
            Add(sessions, "Встреча с поставщиком", today.AddDays(-3).AddHours(15), 18, sales.Id);
            PhonePlatform.Log("[demo] Demo groups and sessions added.");
        }
        catch (Exception ex)
        {
            PhonePlatform.Log("[demo] Demo data failed: " + ex);
        }
    }

    /// <summary>
    /// The scroll test of CI: <paramref name="count"/> more meetings over the last months, each with a long transcript,
    /// so the list and the memory look like a phone that has used Replio for a while.
    /// </summary>
    public static void SeedMany(int count)
    {
        try
        {
            var sessions = new JsonSessionStore();
            if (sessions.LoadSessions().Count >= count)
            {
                return;
            }

            string[] titles =
            [
                "Планёрка отдела продаж", "Звонок с клиентом", "Собеседование на позицию менеджера", "Обсуждение бюджета",
                "Встреча с подрядчиком по ремонту офиса и срокам сдачи", "Разбор жалобы клиента", "Созвон с юристом",
                "Демо продукта для нового партнёра", "Еженедельный отчёт", "Переговоры о скидке на следующий квартал"
            ];
            var random = new Random(7);
            DateTime today = DateTime.Today;
            for (int i = 0; i < count; i++)
            {
                DateTime started = today.AddDays(-(4 + (i * 90 / count))).AddHours(9 + random.Next(9)).AddMinutes(random.Next(60));
                Add(sessions, titles[i % titles.Length] + " " + (i + 1), started, 5 + random.Next(80), string.Empty, lines: 150);
            }

            PhonePlatform.Log($"[demo] {count} more sessions added for the scroll test.");
        }
        catch (Exception ex)
        {
            PhonePlatform.Log("[demo] Many sessions failed: " + ex);
        }
    }

    private static void Add(JsonSessionStore store, string title, DateTime started, double minutes, string topicId, int lines = 4)
    {
        var session = new SessionSummary
        {
            Title = title,
            TopicId = topicId,
            StartedAt = started,
            EndedAt = started.AddMinutes(minutes),
            Status = SessionStatus.Completed,
            SummaryText = "## Итоги\n\n- Договорились о поставке до 15 декабря.\n- Стоимость: 1,2 млн ₽, оплата двумя частями.\n- Следующий шаг: прислать договор до пятницы.",
            Transcript = Enumerable.Range(0, lines).Select(n => Line(started.AddSeconds(n * 20), Phrases[n % Phrases.Length])).ToList(),
            Usage = new SessionUsage { SessionDurationMinutes = minutes }
        };
        store.WriteSession(session.Id, store.Serialize(session));
    }

    private static readonly string[] Phrases =
    [
        "Добрый день! Давайте обсудим сроки поставки оборудования.",
        "Мы готовы отгрузить до 15 декабря, если подпишем договор на этой неделе.",
        "А какая итоговая стоимость с доставкой и монтажом?",
        "Один миллион двести тысяч, оплата двумя частями."
    ];

    private static SessionTranscriptItem Line(DateTime at, string text) => new()
    {
        Timestamp = at,
        Source = SessionSource.Mic,
        RawText = text,
        Text = text,
        FormattedText = text
    };
}
#endif
