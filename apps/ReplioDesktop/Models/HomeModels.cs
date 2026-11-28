namespace ReplioDesktop.Models;

/// <summary>
/// What the home screen keeps for «Все встречи» (home.json next to topics.json): the questions asked about all
/// meetings and the day summaries made.
/// </summary>
public class HomeData
{
    public List<TopicQuestionEntry> Questions { get; set; } = [];

    public List<DayDigest> Digests { get; set; } = [];
}

/// <summary>«Итоги дня»: one summary of a day's meetings.</summary>
public class DayDigest
{
    /// <summary>The day, as yyyy-MM-dd.</summary>
    public string Date { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;

    public DateTime MadeAt { get; set; } = DateTime.Now;

    /// <summary>The meetings and summaries it was made from: a different stamp now means the day changed since.</summary>
    public string Stamp { get; set; } = string.Empty;

    public double? CostRub { get; set; }
}
